package main

import (
	"context"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"sync/atomic"
	"testing"
	"time"

	"github.com/anacrolix/torrent/metainfo"
)

func TestPeerDiagnostics(t *testing.T) {
	path := filepath.Join(t.TempDir(), "sensitive.mp4")
	if err := os.WriteFile(path, make([]byte, pieceSize), 0600); err != nil {
		t.Fatal(err)
	}
	previous := diagnosticSink
	t.Cleanup(func() { diagnosticSink = previous })
	var mu sync.Mutex
	var lines []string
	diagnosticSink = func(line string) {
		mu.Lock()
		defer mu.Unlock()
		lines = append(lines, line)
	}
	s := seededSession(t, path, pieceSize, 0, cacheLimit)
	if n, err := s.read(0, make([]byte, 1), 5*time.Second); err != nil || n != 1 {
		t.Fatalf("local read returned %d bytes, err %v", n, err)
	}
	s.stats()
	mu.Lock()
	defer mu.Unlock()
	got := strings.Join(lines, " ")
	for _, field := range []string{"peer connected", "connected_total=1", "useful_bytes=32768", "verified=1"} {
		if !strings.Contains(got, field) {
			t.Errorf("missing diagnostic %q", field)
		}
	}
	if strings.Contains(got, "sensitive") || strings.Contains(got, "127.0.0.1") {
		t.Fatal("sensitive data in peer diagnostics")
	}
}

func TestTrackerDiagnostics(t *testing.T) {
	for _, result := range []string{"ok", "redirect_blocked", "http_403"} {
		t.Run(result, func(t *testing.T) { checkTrackerDiagnostics(t, result) })
	}
}

func checkTrackerDiagnostics(t *testing.T, want string) {
	const name, token = "private-video.mkv", "secret-passkey"
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		if r.URL.Query().Get("token") != token || r.URL.Query().Get("info_hash") == "" {
			t.Error("expected an announce with token and info hash")
		}
		switch want {
		case "redirect_blocked":
			http.Redirect(w, r, "http://private.invalid/"+token, http.StatusFound)
		case "http_403":
			http.Error(w, token, http.StatusForbidden)
		default:
			io.WriteString(w, "d8:intervali1800e5:peers0:e")
		}
	}))
	defer server.Close()

	info := metainfo.Info{Name: name, PieceLength: pieceSize, Length: pieceSize, Pieces: make([]byte, 20)}
	m, err := inspect(encodeTorrent(t, info))
	if err != nil {
		t.Fatal(err)
	}
	m.mi.Announce = server.URL + "/announce?token=" + token
	cfg := localConfig(m)
	cfg.DisableTrackers = false
	cfg.TrackerDialContext = func(ctx context.Context, network, _ string) (net.Conn, error) {
		return (&net.Dialer{}).DialContext(ctx, network, server.Listener.Addr().String())
	}

	announced := make(chan struct{})
	signal := sync.OnceFunc(func() { close(announced) })
	var leaked atomic.Bool
	previous := diagnosticSink
	defer func() { diagnosticSink = previous }()
	diagnosticSink = func(line string) {
		for _, secret := range []string{name, token, "127.0.0.1", "private.invalid", "http://", "info_hash="} {
			if strings.Contains(line, secret) {
				leaked.Store(true)
			}
		}
		if strings.Contains(line, "tracker source=1 result="+want+" peers=0") {
			signal()
		}
	}
	s, err := start(m, 0, t.TempDir(), cacheLimit, cfg)
	if err != nil {
		t.Fatal(err)
	}
	select {
	case <-announced:
	case <-time.After(5 * time.Second):
		t.Errorf("missing %s tracker diagnostic", want)
	}
	s.close()
	if leaked.Load() {
		t.Fatal("sensitive data in tracker diagnostics")
	}
}
