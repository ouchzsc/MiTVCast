package main

import (
	"context"
	"errors"
	"net"
	"net/http"
	"net/http/httptest"
	"strings"
	"sync"
	"testing"
	"time"
)

func TestWebSeedDiagnostics(t *testing.T) {
	const token = "private-token"
	server := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.URL.Path {
		case "/files/private/movie.mkv":
			http.Redirect(w, r, "/"+token, http.StatusFound)
		case "/files/movie.mkv":
			w.WriteHeader(http.StatusPartialContent)
		case "/single":
			w.WriteHeader(http.StatusOK)
		default:
			t.Error("unexpected request to redirect destination")
		}
	}))
	defer server.Close()
	transport := newSeedTransport()
	defer transport.CloseIdleConnections()
	transport.DialContext = (&net.Dialer{}).DialContext
	var lines []string
	transport.configureDiagnostics(&diagnostics{write: func(line string) { lines = append(lines, line) }},
		[]string{server.URL + "/files/", server.URL + "/files/private/", server.URL + "/single?key=" + token})
	client := &http.Client{Transport: transport, Timeout: 2 * time.Second}
	for _, path := range []string{"/files/movie.mkv", "/files/movie.mkv", "/files/private/movie.mkv", "/single?key=" + token} {
		req, err := http.NewRequest(http.MethodGet, server.URL+path, nil)
		if err != nil {
			t.Fatal(err)
		}
		req.Header.Set("Range", "bytes=0-1023")
		resp, err := client.Do(req)
		if resp != nil {
			resp.Body.Close()
		}
		if (err != nil) != strings.Contains(path, "/private/") {
			t.Fatal("unexpected redirect handling")
		}
	}
	logs := strings.Join(lines, " ")
	for _, event := range []string{
		"source=1 range=true status=206 result=headers elapsed_ms=",
		"source=2 range=true status=302 result=redirect_blocked elapsed_ms=",
		"source=3 range=true status=200 result=range_ignored elapsed_ms=",
	} {
		if strings.Count(logs, event) != 1 {
			t.Errorf("expected one %q, got %s", event, logs)
		}
	}
	for _, secret := range []string{"127.0.0.1", "movie.mkv", "files", token, "http://", "bytes=0-1023"} {
		if strings.Contains(logs, secret) {
			t.Fatal("sensitive request data in diagnostics")
		}
	}
}

func TestWebSeedDiagnosticsBoundedAndRedactDialFailure(t *testing.T) {
	transport := newSeedTransport()
	defer transport.CloseIdleConnections()
	const raw = "http://hidden.invalid/movie?key=secret"
	transport.DialContext = func(context.Context, string, string) (net.Conn, error) {
		return nil, errors.New("failed dial: " + raw)
	}
	var mu sync.Mutex
	var lines []string
	transport.configureDiagnostics(&diagnostics{write: func(line string) {
		mu.Lock()
		defer mu.Unlock()
		lines = append(lines, line)
	}}, []string{raw})
	req, err := http.NewRequest(http.MethodGet, raw, nil)
	if err != nil {
		t.Fatal(err)
	}
	if _, err := transport.RoundTrip(req); err == nil {
		t.Fatal("expected dial failure")
	}
	if len(lines) != 1 || !strings.Contains(lines[0], "source=1 range=false status=0 result=") ||
		strings.Contains(lines[0], "secret") || strings.Contains(lines[0], "hidden.invalid") {
		t.Fatal("missing or unredacted dial event")
	}
	var wg sync.WaitGroup
	for status := 400; status < 500; status++ {
		wg.Go(func() { transport.report(req, status, "headers", time.Now()) })
	}
	wg.Wait()
	if len(lines) != 8 {
		t.Fatalf("got %d events", len(lines))
	}
}
