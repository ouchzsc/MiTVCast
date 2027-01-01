package main

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"slices"
	"sync/atomic"
	"testing"
	"time"

	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
)

func TestWebSeedPolicy(t *testing.T) {
	m := &metadata{}
	m.info.Files = []metainfo.FileInfo{{Path: []string{"test.mp4"}}}
	m.mi.UrlList = []string{
		"http://seed.example/", "https://seed.example/base/", "http://seed.example/",
		"http://127.0.0.1/", "http://169.254.169.254/", "http://[::1]/", "http://192.168.1.1/",
		"file:///x/", "ftp://seed.example/", "http://user@seed.example/", "http://seed.example:65536/",
		"http://seed.example/no-slash", "https://seed.example/?q=/", "https://seed.example/#x/",
	}
	if got := webSeeds(m); !slices.Equal(got, m.mi.UrlList[:2]) {
		t.Fatalf("unexpected Web Seeds: %v", got)
	}
	m.info.Files = nil
	m.mi.UrlList = []string{"https://seed.example/movie.mp4"}
	if len(webSeeds(m)) != 1 || clientConfig(m).DisableWebseeds {
		t.Fatal("single-file public source disabled")
	}
	for i := range 20 {
		m.mi.UrlList = append(m.mi.UrlList, fmt.Sprintf("http://seed.example:%d/", 8000+i))
	}
	if len(webSeeds(m)) != 8 {
		t.Fatal("Web Seed limit not applied")
	}
	private := true
	m.info.Private = &private
	if cfg := clientConfig(m); !cfg.DisableWebseeds || !cfg.NoDHT || !cfg.DisablePEX {
		t.Fatal("private torrent enabled public discovery or Web Seeds")
	}
}

func TestHTTPDialSkipsLocalResultsAndRetriesPublicAddresses(t *testing.T) {
	ips := []net.IP{net.IPv4(10, 0, 0, 1), net.IPv4(1, 1, 1, 1), net.IPv4(127, 0, 0, 1), net.IPv4(8, 8, 8, 8)}
	var called []string
	conn, other := net.Pipe()
	defer conn.Close()
	defer other.Close()
	got, err := dialPublicIPs(t.Context(), ips, "8000", func(_ context.Context, network, addr string) (net.Conn, error) {
		called = append(called, network+" "+addr)
		if len(called) == 1 {
			return nil, errors.New("unreachable")
		}
		return conn, nil
	})
	if err != nil || got != conn || !slices.Equal(called, []string{"tcp4 1.1.1.1:8000", "tcp4 8.8.8.8:8000"}) {
		t.Fatalf("unexpected dials %v: %v", called, err)
	}
}

func TestWebSeedBlocksRedirects(t *testing.T) {
	var hits atomic.Int32
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		hits.Add(1)
		http.Redirect(w, r, "/other", http.StatusFound)
	}))
	defer server.Close()
	transport := newSeedTransport()
	defer transport.CloseIdleConnections()
	if transport.Proxy != nil || transport.DialContext == nil {
		t.Fatal("missing direct, filtered dialer")
	}
	client := &http.Client{Transport: transport, Timeout: 2 * time.Second}
	if _, err := client.Get(server.URL); err == nil || hits.Load() != 0 {
		t.Fatal("allowed loopback source")
	}
	transport = newSeedTransport()
	transport.DialContext = (&net.Dialer{}).DialContext // permit this loopback fixture only
	defer transport.CloseIdleConnections()
	client.Transport = transport
	if _, err := client.Get(server.URL); err == nil || hits.Load() != 1 {
		t.Fatalf("unexpected redirect result: hits=%d err=%v", hits.Load(), err)
	}
}

// The video starts midway through a piece shared with three images. No BT
// peers, DHT or tracker are reachable. Only the fixture can supply any bytes.
func TestWebSeedStreamsWithoutPeers(t *testing.T) {
	if testing.Short() {
		t.Skip("streams an 80 MiB multi-file fixture over loopback")
	}
	root := t.TempDir()
	dir := filepath.Join(root, "测试 + #")
	if err := os.Mkdir(dir, 0700); err != nil {
		t.Fatal(err)
	}
	const pl = 8 << 20
	for i := range 3 {
		if err := os.WriteFile(filepath.Join(dir, fmt.Sprintf("%d.png", i)), bytes.Repeat([]byte{byte(i)}, 1300001), 0600); err != nil {
			t.Fatal(err)
		}
	}
	// Exercise HTTP Range requests beyond the engine's 64 MiB slice.
	const size = 10*pl + 333
	video, err := os.Create(filepath.Join(dir, "视频 #1.mkv"))
	if err != nil {
		t.Fatal(err)
	}
	if err := video.Truncate(size); err != nil {
		t.Fatal(err)
	}
	if _, err := video.WriteAt([]byte("begin"), 0); err != nil {
		t.Fatal(err)
	}
	if _, err := video.WriteAt([]byte("end"), size-3); err != nil {
		t.Fatal(err)
	}
	if err := video.Close(); err != nil {
		t.Fatal(err)
	}
	info := metainfo.Info{PieceLength: pl}
	if err := info.BuildFromFilePath(dir); err != nil {
		t.Fatal(err)
	}
	raw, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	mi := metainfo.MetaInfo{InfoBytes: raw, Announce: "http://tracker.invalid/announce",
		AnnounceList: [][]string{{"wss://unsupported.invalid/"}}}
	for port := range 8 {
		mi.UrlList = append(mi.UrlList, fmt.Sprintf("http://seed.invalid:%d/", 8000+port))
	}
	data, err := bencode.Marshal(mi)
	if err != nil {
		t.Fatal(err)
	}
	m, err := inspect(data)
	if err != nil {
		t.Fatal(err)
	}
	var ranges atomic.Int32
	files := http.FileServer(http.Dir(root))
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.Header.Get("Range") != "" {
			ranges.Add(1)
		}
		files.ServeHTTP(w, r)
	}))
	defer server.Close()
	cfg := localConfig(m)
	cfg.WebTransport.(*seedTransport).DialContext = func(ctx context.Context, network, _ string) (net.Conn, error) {
		return (&net.Dialer{}).DialContext(ctx, network, server.Listener.Addr().String())
	}
	s, err := start(m, 3, t.TempDir(), 4*pl, cfg)
	if err != nil {
		t.Fatal(err)
	}
	defer s.close()
	for _, tc := range []struct {
		pos  int64
		want string
	}{{0, "begin"}, {size - 3, "end"}} {
		buf := make([]byte, len(tc.want))
		n, err := s.read(tc.pos, buf, 10*time.Second)
		if n != len(buf) || (err != nil && err != io.EOF) || string(buf) != tc.want {
			t.Fatalf("at %d read %d: %v, stats %v", tc.pos, n, err, s.stats())
		}
		checkDiskUsage(t, s.cache)
	}
	stats := s.stats()
	if stats[0] != 0 || stats[1] < pl || stats[4] != 0 || stats[5] != -1 || stats[6] != 1 ||
		stats[7] != 0 || stats[8] != 8 || stats[9] != stats[1] || ranges.Load() == 0 {
		t.Fatalf("expected Web Seed range reads without peers: %v, ranges %d", stats, ranges.Load())
	}
}
