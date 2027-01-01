package main

import (
	"context"
	"errors"
	"net"
	"net/http"
	"net/url"
	"slices"
	"strconv"
	"strings"
	"sync"
	"time"
)

var errNoPublicIPv4 = errors.New("no public IPv4 address")

// Both HTTP trackers and BEP 19 sources come from untrusted metadata. Dial
// the exact public IP we checked, keeping the original HTTP host and TLS name.
func publicDial(ctx context.Context, _ string, addr string) (net.Conn, error) {
	host, port, err := net.SplitHostPort(addr)
	if err != nil {
		return nil, err
	}
	ctx, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	ips, err := net.DefaultResolver.LookupIP(ctx, "ip4", host)
	if err != nil {
		return nil, err
	}
	d := net.Dialer{Timeout: 4 * time.Second}
	return dialPublicIPs(ctx, ips, port, d.DialContext)
}

func dialPublicIPs(ctx context.Context, ips []net.IP, port string,
	dial func(context.Context, string, string) (net.Conn, error)) (net.Conn, error) {
	err := errNoPublicIPv4
	for _, ip := range ips {
		if !publicIP(ip) {
			continue
		}
		if ctx.Err() != nil {
			return nil, ctx.Err()
		}
		var conn net.Conn
		conn, err = dial(ctx, "tcp4", net.JoinHostPort(ip.String(), port))
		if err == nil {
			return conn, nil
		}
	}
	return nil, err
}

type seedTransport struct {
	*http.Transport
	diag    *diagnostics
	sources []string
	mu      sync.Mutex
	seen    []map[seedResult]bool
}

type seedResult struct {
	ranged bool
	status int
	result string
}

func newSeedTransport() *seedTransport {
	return &seedTransport{Transport: &http.Transport{
		DialContext:           publicDial,
		DisableCompression:    true,
		MaxConnsPerHost:       3,
		MaxIdleConns:          8,
		IdleConnTimeout:       15 * time.Second,
		TLSHandshakeTimeout:   10 * time.Second,
		ResponseHeaderTimeout: 12 * time.Second,
	}}
}

// Called once, before the client starts. Only numeric source IDs leave this
// transport. BEP 19 appends a file path to seeds ending in a slash.
func (t *seedTransport) configureDiagnostics(d *diagnostics, seeds []string) {
	t.diag = d
	t.sources = make([]string, len(seeds))
	t.seen = make([]map[seedResult]bool, len(seeds)+1)
	for i, raw := range seeds {
		if u, err := url.Parse(raw); err == nil {
			t.sources[i] = u.String()
		}
	}
}

func (t *seedTransport) sourceID(requestURL string) int {
	id, longest := 0, 0
	for i, base := range t.sources {
		if requestURL == base {
			return i + 1
		}
		if len(base) > longest && strings.HasSuffix(base, "/") && strings.HasPrefix(requestURL, base) {
			id, longest = i+1, len(base)
		}
	}
	return id
}

func (t *seedTransport) report(req *http.Request, status int, result string, start time.Time) {
	if t.diag == nil {
		return
	}
	id := t.sourceID(req.URL.String())
	key := seedResult{req.Header.Get("Range") != "", status, result}
	// Record changes (including a recovery) without logging every piece or retry.
	t.mu.Lock()
	if t.seen[id] == nil {
		t.seen[id] = make(map[seedResult]bool)
	}
	seen := t.seen[id]
	log := !seen[key] && len(seen) < 8
	if log {
		seen[key] = true
	}
	t.mu.Unlock()
	if log {
		t.diag.event("web source=%d range=%t status=%d result=%s elapsed_ms=%d",
			id, key.ranged, status, result, time.Since(start).Milliseconds())
	}
}

func (t *seedTransport) RoundTrip(req *http.Request) (*http.Response, error) {
	start := time.Now()
	// The engine owns the http.Client. Stop redirects here, before it can
	// forward a file path or range to a different server.
	if req.Response != nil {
		if original := req.Response.Request; original != nil {
			t.report(original, req.Response.StatusCode, "redirect_blocked", start)
		}
		return nil, errors.New("Web Seed redirect blocked")
	}
	resp, err := t.Transport.RoundTrip(req)
	if err != nil {
		t.report(req, 0, diagnosticError(err), start)
	} else {
		result := "headers"
		if resp.StatusCode == http.StatusOK && req.Header.Get("Range") != "" {
			result = "range_ignored"
		}
		t.report(req, resp.StatusCode, result, start)
	}
	return resp, err
}

func webSeeds(m *metadata) (urls []string) {
	for _, raw := range m.mi.UrlList {
		if len(raw) > 2048 || slices.Contains(urls, raw) {
			continue
		}
		u, err := url.Parse(raw)
		if err != nil || (u.Scheme != "http" && u.Scheme != "https") ||
			u.Hostname() == "" || u.User != nil || u.Fragment != "" {
			continue
		}
		if ip := net.ParseIP(u.Hostname()); ip != nil && !publicIP(ip) {
			continue
		}
		if u.Port() != "" {
			if n, err := strconv.ParseUint(u.Port(), 10, 16); err != nil || n == 0 {
				continue
			}
		}
		// The engine appends escaped path components to directory URLs.
		if m.info.IsDir() && (!strings.HasSuffix(u.Path, "/") || !strings.HasSuffix(raw, "/") || u.RawQuery != "") {
			continue
		}
		urls = append(urls, raw)
		if len(urls) == 8 {
			break
		}
	}
	return
}
