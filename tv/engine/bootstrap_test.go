package main

import (
	"context"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"sync/atomic"
	"testing"
	"testing/synctest"
	"time"

	"github.com/anacrolix/dht/v2"
	"github.com/anacrolix/torrent/metainfo"
)

func TestBootstrapUsesFastPublicAnswers(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		defer cancel()
		nodes := []metainfo.Node{
			"host.invalid:1234", "192.168.0.1:80", "100.64.1.2:6881", "[::1]:443",
			"8.8.8.8:0", "8.8.8.8:99999", "8.8.8.8:1234", "8.8.8.8:1234",
		}
		var calls atomic.Int32
		host, port, _ := net.SplitHostPort(dht.DefaultGlobalBootstrapHostPorts[0])
		get := newBootstrapGetter(ctx, nodes, func(ctx context.Context, network, name string) ([]netip.Addr, error) {
			calls.Add(1)
			if network != "ip4" || name == "host.invalid" {
				t.Errorf("unexpected DNS lookup: %s %s", network, name)
			}
			if name != host {
				<-ctx.Done()
				return nil, ctx.Err()
			}
			return []netip.Addr{
				netip.MustParseAddr("127.0.0.1"), netip.MustParseAddr("2001:db8::1"),
				netip.MustParseAddr("1.1.1.1"), netip.MustParseAddr("::ffff:1.1.1.1"),
			}, nil
		})
		start := time.Now()
		for range 2 {
			got, err := get()
			if err != nil || len(got) != 2 || got[0].String() != "1.1.1.1:"+port || got[1].String() != "8.8.8.8:1234" {
				t.Fatalf("bootstrap = %v, %v", got, err)
			}
		}
		if calls.Load() > 8 || time.Since(start) > time.Second {
			t.Fatalf("slow or repeated lookups: %d in %s", calls.Load(), time.Since(start))
		}
		cancel()
		if _, err := get(); !errors.Is(err, context.Canceled) {
			t.Fatalf("returned cached nodes after close: %v", err)
		}
	})
}

func TestBootstrapLimitsLiteralNodes(t *testing.T) {
	var nodes []metainfo.Node
	for port := 1; port <= 50; port++ {
		nodes = append(nodes, metainfo.Node(fmt.Sprintf("1.1.1.1:%d", port)))
	}
	get := newBootstrapGetter(t.Context(), nodes, func(context.Context, string, string) ([]netip.Addr, error) {
		return nil, errors.New("offline")
	})
	if got, err := get(); err != nil || len(got) != 8 {
		t.Fatalf("literal fallback = %v, %v", got, err)
	}
}

func TestBootstrapRetriesAfterTimeout(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		start := time.Now()
		get := newBootstrapGetter(t.Context(), nil, func(ctx context.Context, _, _ string) ([]netip.Addr, error) {
			if time.Since(start) > 0 {
				return []netip.Addr{netip.MustParseAddr("1.1.1.1")}, nil
			}
			<-ctx.Done()
			return nil, ctx.Err()
		})
		if got, err := get(); err != nil || len(got) == 0 || time.Since(start) > 10*time.Second {
			t.Fatalf("retry after %s = %v, %v", time.Since(start), got, err)
		}
	})
}

func TestBootstrapStopsDuringLookup(t *testing.T) {
	synctest.Test(t, func(t *testing.T) {
		ctx, cancel := context.WithCancel(t.Context())
		start := time.Now()
		time.AfterFunc(50*time.Millisecond, cancel)
		get := newBootstrapGetter(ctx, nil, func(ctx context.Context, _, _ string) ([]netip.Addr, error) {
			<-ctx.Done()
			return nil, ctx.Err()
		})
		if _, err := get(); !errors.Is(err, context.Canceled) || time.Since(start) > time.Second {
			t.Fatalf("cancel after %s = %v", time.Since(start), err)
		}
	})
}
