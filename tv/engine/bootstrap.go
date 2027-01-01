package main

import (
	"context"
	"errors"
	"net"
	"net/netip"
	"slices"
	"strconv"
	"sync"
	"time"

	"github.com/anacrolix/dht/v2"
	"github.com/anacrolix/torrent/metainfo"
)

type bootstrapLookup func(context.Context, string, string) ([]netip.Addr, error)

func bootstrapNodes(ctx context.Context, nodes []metainfo.Node) dht.StartingNodesGetter {
	return newBootstrapGetter(ctx, nodes, net.DefaultResolver.LookupNetIP)
}

func newBootstrapGetter(ctx context.Context, nodes []metainfo.Node, lookup bootstrapLookup) dht.StartingNodesGetter {
	// Never resolve hostnames supplied by the torrent.
	var seeds []netip.AddrPort
	for _, n := range nodes {
		a, err := netip.ParseAddrPort(string(n))
		if err != nil || a.Port() == 0 || !a.Addr().Is4() || !publicIP(a.Addr().AsSlice()) || slices.Contains(seeds, a) {
			continue
		}
		seeds = append(seeds, a)
		if len(seeds) == 8 {
			break
		}
	}

	// The routing table and the torrent can both bootstrap at startup.
	var mu sync.Mutex
	var cached []dht.Addr
	var expires time.Time
	return func() ([]dht.Addr, error) {
		mu.Lock()
		defer mu.Unlock()
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		if time.Now().After(expires) {
			addrs := lookupRouters(ctx, lookup)
			// The engine backs off for five minutes after a failed announce.
			if len(addrs) == 0 && len(seeds) == 0 {
				select {
				case <-ctx.Done():
					return nil, ctx.Err()
				case <-time.After(time.Second):
					addrs = lookupRouters(ctx, lookup)
				}
			}
			if ctx.Err() != nil {
				return nil, ctx.Err()
			}
			cached = nil
			seen := make(map[netip.AddrPort]bool)
			for _, a := range append(addrs, seeds...) {
				if !seen[a] {
					seen[a] = true
					cached = append(cached, dht.NewAddr(net.UDPAddrFromAddrPort(a)))
				}
			}
			expires = time.Now().Add(time.Minute)
		}
		if len(cached) == 0 {
			return nil, errors.New("no public IPv4 DHT routers resolved")
		}
		return cached, nil
	}
}

func lookupRouters(parent context.Context, lookup bootstrapLookup) (addrs []netip.AddrPort) {
	ctx, cancel := context.WithTimeout(parent, 4*time.Second)
	defer cancel()
	hosts := dht.DefaultGlobalBootstrapHostPorts
	hosts = hosts[:min(len(hosts), 8)]
	results := make(chan []netip.AddrPort, len(hosts))
	for _, addr := range hosts {
		host, port, _ := net.SplitHostPort(addr)
		p, err := strconv.ParseUint(port, 10, 16)
		if err != nil || p == 0 || host == "" {
			results <- nil
			continue
		}
		go func() {
			var found []netip.AddrPort
			ips, _ := lookup(ctx, "ip4", host)
			for _, ip := range ips {
				if publicIP(ip.AsSlice()) {
					found = append(found, netip.AddrPortFrom(ip.Unmap(), uint16(p)))
				}
			}
			results <- found
		}()
	}
	// Collect other fast answers without waiting for the slowest DNS lookup.
	var grace <-chan time.Time
	for range hosts {
		select {
		case found := <-results:
			addrs = append(addrs, found...)
			if len(addrs) > 0 && grace == nil {
				grace = time.After(350 * time.Millisecond)
			}
		case <-grace:
			return addrs
		case <-ctx.Done():
			return addrs
		}
	}
	return addrs
}
