package main

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"errors"
	"fmt"
	"io"
	"log/slog"
	"net"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/tracker"
	"github.com/anacrolix/torrent/tracker/udp"
)

// Set by the Android bridge. All event arguments must be numbers, booleans
// or labels from a fixed vocabulary. Never forward a library log or err.Error().
var diagnosticSink func(string)

type diagnostics struct {
	write     func(string)
	mu        sync.Mutex
	last      time.Time
	firstData bool

	connected       atomic.Int64
	dialFailed      atomic.Int64
	handshakeFailed atomic.Int64
	otherFailed     atomic.Int64
}

func (d *diagnostics) event(format string, args ...any) {
	if d == nil || d.write == nil {
		return
	}
	d.mu.Lock()
	defer d.mu.Unlock()
	d.write(fmt.Sprintf(format, args...))
}

func diagnosticError(err error) string {
	var dns *net.DNSError
	var cert *tls.CertificateVerificationError
	var authority x509.UnknownAuthorityError
	var timeout net.Error
	var op *net.OpError
	var tlsHeader tls.RecordHeaderError
	switch {
	case err == nil:
		return "ok"
	case errors.Is(err, context.Canceled):
		return "canceled"
	case errors.Is(err, errNoPublicIPv4):
		return "non_public_ip"
	case errors.As(err, &dns):
		if dns.IsTimeout {
			return "dns_timeout"
		}
		if dns.IsNotFound {
			return "dns_not_found"
		}
		return "dns_error"
	case errors.As(err, &cert), errors.As(err, &authority):
		return "tls_certificate"
	case errors.As(err, &tlsHeader):
		return "tls_protocol"
	case errors.Is(err, syscall.ECONNREFUSED):
		return "refused"
	case errors.Is(err, syscall.ECONNRESET):
		return "reset"
	case errors.Is(err, syscall.EHOSTUNREACH), errors.Is(err, syscall.ENETUNREACH):
		return "unreachable"
	case errors.Is(err, context.DeadlineExceeded), errors.As(err, &timeout) && timeout.Timeout():
		if errors.As(err, &op) && op.Op == "dial" {
			return "dial_timeout"
		}
		return "timeout"
	case errors.Is(err, io.EOF), errors.Is(err, io.ErrUnexpectedEOF):
		return "eof"
	default:
		return "other"
	}
}

// The HTTP tracker library embeds arbitrary server text in errors. Extract
// only the numeric status from the known prefix or report a fixed category.
func trackerResult(err error) string {
	if err == nil {
		return "ok"
	}
	var rejection udp.ErrorResponse
	if errors.As(err, &rejection) {
		return "rejected"
	}
	for cause := err; cause != nil; cause = errors.Unwrap(cause) {
		msg := cause.Error()
		switch {
		case strings.HasPrefix(msg, "response from tracker: "):
			status := strings.TrimPrefix(msg, "response from tracker: ")
			if len(status) >= 3 {
				if code, e := strconv.Atoi(status[:3]); e == nil && code >= 100 && code < 600 {
					return fmt.Sprintf("http_%d", code)
				}
			}
			return "http_error"
		case strings.HasPrefix(msg, "tracker gave failure reason:"):
			return "rejected"
		case strings.HasPrefix(msg, "error decoding "), strings.HasPrefix(msg, "reading response peers:"):
			return "invalid_response"
		case strings.HasPrefix(msg, "not following redirect"), strings.HasPrefix(msg, "stopped after "):
			return "redirect_blocked"
		}
	}
	return diagnosticError(err)
}

func (d *diagnostics) configure(cfg *torrent.ClientConfig, tiers [][]string) {
	ids := make(map[string]trackerSource)
	for _, tier := range tiers {
		for _, raw := range tier {
			u, err := url.Parse(raw)
			if err != nil {
				continue
			}
			if u.Scheme == "udp" {
				u.Scheme = "udp4" // The engine expands UDP trackers by address family.
			}
			ids[u.String()] = trackerSource{len(ids) + 1, u.Scheme}
		}
	}
	cfg.Slogger = slog.New(diagnosticHandler{d: d, ids: ids})
	cfg.Debug = true // Enables the outgoing connection failure event below.
	cfg.Callbacks.PeerConnAdded = append(cfg.Callbacks.PeerConnAdded, func(p *torrent.PeerConn) {
		source := "other"
		switch p.Discovery {
		case torrent.PeerSourceTracker:
			source = "tracker"
		case torrent.PeerSourceDhtGetPeers, torrent.PeerSourceDhtAnnouncePeer:
			source = "dht"
		case torrent.PeerSourcePex:
			source = "pex"
		case torrent.PeerSourceIncoming:
			source = "incoming"
		}
		if d.connected.Add(1) <= 6 {
			d.event("peer connected via=%s", source)
		}
	})
}

func (d *diagnostics) sample(st *torrent.TorrentStats, nodes, queries int64, final bool) {
	if d == nil {
		return
	}
	useful := st.BytesReadUsefulData.Int64()
	d.mu.Lock()
	defer d.mu.Unlock()
	if !final && time.Since(d.last) < 10*time.Second && (d.firstData || useful == 0) {
		return
	}
	d.last = time.Now()
	d.firstData = useful > 0
	d.write(fmt.Sprintf("stats final=%t dht_nodes=%d dht_queries=%d candidates=%d pending=%d dialing=%d active=%d seeders=%d connected_total=%d dial_failed=%d handshake_failed=%d other_failed=%d useful_bytes=%d web_bytes=%d verified=%d invalid=%d hash_errors=%d",
		final, nodes, queries, st.TotalPeers, st.PendingPeers, st.HalfOpenPeers, st.ActivePeers, st.ConnectedSeeders,
		d.connected.Load(), d.dialFailed.Load(), d.handshakeFailed.Load(), d.otherFailed.Load(),
		useful, st.WebSeeds.BytesReadUsefulData.Int64(), st.PiecesHashedGood.Int64(), st.PiecesHashedBad.Int64(), st.PiecesHashedErrors.Int64()))
}

// The regular HTTP/UDP trackers in anacrolix v1.66 report results only via
// slog. Keep only the configured source number from the logger's context.
type trackerSource struct {
	id     int
	scheme string
}

type diagnosticHandler struct {
	d      *diagnostics
	ids    map[string]trackerSource
	source trackerSource
}

func (h diagnosticHandler) Enabled(_ context.Context, level slog.Level) bool {
	return level >= slog.LevelDebug
}
func (h diagnosticHandler) WithGroup(string) slog.Handler { return h }
func (h diagnosticHandler) WithAttrs(attrs []slog.Attr) slog.Handler {
	for _, a := range attrs {
		if a.Key == "url" {
			h.source = h.ids[fmt.Sprint(a.Value.Any())]
		}
	}
	return h
}

func (h diagnosticHandler) Handle(_ context.Context, r slog.Record) error {
	switch r.Message {
	case "announcing":
		h.d.event("tracker source=%d announcing protocol=%s", h.source.id, h.source.scheme)
	case "announced", "error starting tracker announcer":
		var peers int
		result := "unknown"
		r.Attrs(func(a slog.Attr) bool {
			switch a.Key {
			case "url":
				h.source = h.ids[fmt.Sprint(a.Value.Any())]
			case "resp":
				if resp, ok := a.Value.Any().(tracker.AnnounceResponse); ok {
					peers = len(resp.Peers)
				}
			case "err":
				if err, ok := a.Value.Any().(error); ok || a.Value.Any() == nil {
					result = trackerResult(err)
				}
			}
			return true
		})
		h.d.event("tracker source=%d result=%s peers=%d", h.source.id, result, peers)
	default:
		// Outgoing failures are formatted by the library. Only count known
		// stages, never retain or forward the text (it contains a peer address).
		if strings.HasPrefix(r.Message, "error establishing outgoing connection to ") {
			switch {
			case strings.Contains(r.Message, "all initial dials failed"):
				h.d.dialFailed.Add(1)
			case strings.Contains(r.Message, "handshake"):
				h.d.handshakeFailed.Add(1)
			default:
				h.d.otherFailed.Add(1)
			}
		}
	}
	return nil
}
