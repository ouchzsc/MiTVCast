package main

import (
	"context"
	"errors"
	"log/slog"
	"net"
	"net/url"
	"strings"
	"testing"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/tracker/udp"
)

func TestDiagnosticErrors(t *testing.T) {
	for _, tc := range []struct {
		err  error
		want string
	}{
		{nil, "ok"},
		{context.Canceled, "canceled"},
		{errNoPublicIPv4, "non_public_ip"},
		{&net.OpError{Op: "dial", Err: context.DeadlineExceeded}, "dial_timeout"},
		{&net.DNSError{Name: "sensitive", IsTimeout: true}, "dns_timeout"},
		{&net.DNSError{Name: "sensitive", IsNotFound: true}, "dns_not_found"},
		{&url.Error{Op: "Get", URL: "http://sensitive", Err: errors.New("not following redirect to another host: sensitive")}, "redirect_blocked"},
		{errors.New("response from tracker: 403 Forbidden: sensitive"), "http_403"},
		{errors.New("response from tracker: sensitive"), "http_error"},
		{errors.New("error decoding sensitive: bad data"), "invalid_response"},
		{errors.New("tracker gave failure reason: sensitive"), "rejected"},
		{udp.ErrorResponse{Message: "sensitive"}, "rejected"},
		{errors.New("sensitive"), "other"},
	} {
		if got := trackerResult(tc.err); got != tc.want {
			t.Errorf("result = %q, want %q", got, tc.want)
		}
	}
}

func TestDiagnosticFilteringAndSampling(t *testing.T) {
	var lines []string
	d := &diagnostics{write: func(line string) { lines = append(lines, line) }}
	cfg := clientConfig(&metadata{})
	d.configure(cfg, [][]string{{"udp://sensitive/announce"}})
	log := cfg.Slogger.With("url", "udp4://sensitive/announce", "infohash", "sensitive")
	log.Warn("sensitive", "raw", "sensitive")
	log.Debug("announced", "err", errors.New("response from tracker: 404 Not Found: sensitive"))
	log.Debug("error establishing outgoing connection to sensitive: all initial dials failed")
	log.Debug("error establishing outgoing connection to sensitive: bittorrent protocol handshake")
	log.Debug("error establishing outgoing connection to sensitive: sensitive")
	var stats torrent.TorrentStats
	d.sample(&stats, 1, 2, false)
	d.sample(&stats, 1, 2, false)
	stats.BytesReadUsefulData.Add(512)
	d.sample(&stats, 1, 2, false)
	d.sample(&stats, 1, 2, true)
	got := strings.Join(lines, " ")
	if len(lines) != 4 || strings.Contains(got, "sensitive") || !strings.Contains(got, "tracker source=1 result=http_404") ||
		!strings.Contains(got, "dial_failed=1 handshake_failed=1 other_failed=1 useful_bytes=512") ||
		!strings.Contains(got, "final=true") || !log.Enabled(context.Background(), slog.LevelDebug) {
		t.Fatalf("unexpected diagnostics: %s", got)
	}
}
