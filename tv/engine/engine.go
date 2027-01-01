package main

import (
	"bytes"
	"context"
	"errors"
	"io"
	"log/slog"
	"net"
	"net/url"
	"path"
	"runtime"
	"runtime/debug"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unicode"

	"github.com/anacrolix/dht/v2"
	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/iplist"
	"github.com/anacrolix/torrent/metainfo"
)

func main() {}

func init() {
	debug.SetMemoryLimit(96 << 20)
	runtime.GOMAXPROCS(min(4, runtime.GOMAXPROCS(0)))
}

type video struct {
	Index int    `json:"index"`
	Name  string `json:"name"`
	Size  int64  `json:"size"`
}

type metadata struct {
	mi     metainfo.MetaInfo
	info   metainfo.Info
	videos []video
}

var invalid = errors.New("invalid or unsupported metainfo")

// Browsing never constructs a client, resolves trackers or creates files.
func inspect(data []byte) (m *metadata, err error) {
	defer func() {
		if recover() != nil {
			m, err = nil, invalid
		}
	}()
	if len(data) == 0 || len(data) > 4<<20 {
		return nil, invalid
	}
	m = &metadata{videos: []video{}}
	d := bencode.NewDecoder(bytes.NewReader(data))
	d.MaxStrLen = int64(len(data))
	if d.Decode(&m.mi) != nil || d.ReadEOF() != nil {
		return nil, invalid
	}
	info := &m.info
	d = bencode.NewDecoder(bytes.NewReader(m.mi.InfoBytes))
	d.MaxStrLen = int64(len(data))
	if d.Decode(info) != nil || d.ReadEOF() != nil {
		return nil, invalid
	}
	pl := info.PieceLength
	if pl < 16<<10 || pl > 32<<20 || len(info.Files) > 4096 || info.Length < 0 ||
		(len(info.Files) > 0 && info.Length != 0) || len(info.Pieces)%20 != 0 ||
		(!info.HasV1() && !info.HasV2()) {
		return nil, invalid
	}
	if info.HasV2() && info.FileTree.Validate() != nil {
		return nil, invalid
	}
	var total int64
	i := 0
	for f := range info.UpvertedFilesIter() {
		if i >= 4096 || f.Length < 0 || f.Length > 4<<40 {
			return nil, invalid
		}
		total += f.Length
		if total > 4<<40 {
			return nil, invalid
		}
		name := strings.Map(func(r rune) rune {
			if unicode.IsControl(r) || unicode.Is(unicode.Cf, r) {
				return -1
			}
			return r
		}, f.DisplayPath(info))
		if len(name) > 2048 {
			return nil, invalid
		}
		if f.Length > 0 && !strings.ContainsAny(f.Attr, "pl") && !strings.ContainsAny(info.Attr, "pl") {
			switch strings.ToLower(path.Ext(name)) {
			case ".mkv", ".mp4", ".mov", ".m4v", ".webm", ".ts", ".m2ts", ".mts", ".avi", ".mpg", ".mpeg", ".flv", ".3gp", ".ogv":
				m.videos = append(m.videos, video{i, name, f.Length})
			}
		}
		i++
	}
	n := info.NumPieces()
	if total == 0 || n <= 0 || n > 150000 {
		return nil, invalid
	}
	if info.HasV2() {
		if metainfo.ValidatePieceLayers(m.mi.PieceLayers, &info.FileTree, pl) != nil {
			return nil, invalid
		}
	} else if (total+pl-1)/pl != int64(n) {
		return nil, invalid
	}
	return m, nil
}

type peerFilter struct{}

func publicIP(ip net.IP) bool {
	v := ip.To4()
	return v != nil && v.IsGlobalUnicast() && !v.IsPrivate() && v[0] != 0 && v[0] < 224 &&
		!(v[0] == 100 && v[1]&192 == 64)
}
func (peerFilter) Lookup(ip net.IP) (iplist.Range, bool) {
	return iplist.Range{Description: "non-public address"}, !publicIP(ip)
}
func (peerFilter) NumRanges() int { return 1 }

type trackerSocket struct{ net.PacketConn }

func (s trackerSocket) WriteTo(b []byte, addr net.Addr) (int, error) {
	a, ok := addr.(*net.UDPAddr)
	if !ok || !publicIP(a.IP) {
		return 0, invalid
	}
	return s.PacketConn.WriteTo(b, addr)
}

func clientConfig(m *metadata) *torrent.ClientConfig {
	cfg := torrent.NewDefaultClientConfig()
	cfg.ListenPort = 0
	cfg.NoDefaultPortForwarding = true
	cfg.NoUpload = true
	cfg.Seed = false
	cfg.AnonymousMode = true
	// Tracker errors and Web Seed requests can contain tokens and file names.
	cfg.Slogger = slog.New(slog.DiscardHandler)
	cfg.DisableIPv6 = true
	cfg.DisableWebtorrent = true
	cfg.DisableWebseeds = len(m.mi.UrlList) == 0
	cfg.WebTransport = newSeedTransport()
	cfg.EstablishedConnsPerTorrent = 24
	cfg.HalfOpenConnsPerTorrent = 6
	cfg.PieceHashersPerTorrent = 1
	cfg.MaxUnverifiedBytes = max(32<<20, 2*m.info.PieceLength)
	cfg.IPBlocklist = peerFilter{}
	cfg.TrackerDialContext = publicDial
	cfg.TrackerListenPacket = func(network, addr string) (net.PacketConn, error) {
		conn, err := net.ListenPacket(network, addr)
		if err != nil {
			return nil, err
		}
		return trackerSocket{conn}, nil
	}
	if m.info.Private != nil && *m.info.Private {
		cfg.DisableWebseeds = true
		cfg.NoDHT = true
		cfg.DisablePEX = true
		cfg.PeriodicallyAnnounceTorrentsToDht = false
	}
	return cfg
}

func trackers(tiers [][]string) (result [][]string) {
	seen := make(map[string]bool)
	for _, tier := range tiers {
		var valid []string
		for _, s := range tier {
			if len(s) > 2048 || seen[s] || len(seen) >= 24 {
				continue
			}
			u, err := url.Parse(s)
			if err != nil || u.User != nil || u.Hostname() == "" {
				continue
			}
			switch u.Scheme {
			case "http", "https", "udp":
				valid = append(valid, s)
				seen[s] = true
			}
		}
		if len(valid) > 0 {
			result = append(result, valid)
		}
	}
	return
}

type session struct {
	cl                 *torrent.Client
	t                  *torrent.Torrent
	reader             torrent.Reader
	cache              *pieceCache
	ctx                context.Context
	cancel             context.CancelFunc
	done               chan struct{}
	mu                 sync.Mutex
	pos                atomic.Int64
	seenPeers          atomic.Bool
	trackers, webSeeds int64
	transport          *seedTransport
	diag               *diagnostics
	offset, length, pl int64
}

func start(m *metadata, index int, root string, limit int64, cfg *torrent.ClientConfig) (*session, error) {
	var size int64
	for _, v := range m.videos {
		if v.Index == index {
			size = v.Size
			break
		}
	}
	if size == 0 || limit < 4*m.info.PieceLength || limit > 512<<20 {
		return nil, invalid
	}
	spec, err := torrent.TorrentSpecFromMetaInfoErr(&m.mi)
	if err != nil {
		return nil, err
	}
	if cfg.DisableWebseeds {
		spec.Webseeds = nil
	} else {
		spec.Webseeds = webSeeds(m)
	}
	spec.DhtNodes = nil
	spec.Trackers = trackers(spec.Trackers)
	// A nonempty announce-list overrides announce even if none of its
	// protocols are supported by the TV.
	if len(spec.Trackers) == 0 && m.mi.Announce != "" {
		spec.Trackers = trackers([][]string{{m.mi.Announce}})
	}
	cache, err := newCache(root, limit)
	if err != nil {
		return nil, err
	}
	ctx, cancel := context.WithCancel(context.Background())
	transport, _ := cfg.WebTransport.(*seedTransport)
	var trackerCount int64
	for _, tier := range spec.Trackers {
		trackerCount += int64(len(tier))
	}
	var diag *diagnostics
	if diagnosticSink != nil {
		diag = &diagnostics{write: diagnosticSink}
		diag.configure(cfg, spec.Trackers)
		if transport != nil {
			transport.configureDiagnostics(diag, spec.Webseeds)
		}
		diag.event("start dht=%t pex=%t trackers=%d web=%d", !cfg.NoDHT, !cfg.DisablePEX, trackerCount, len(spec.Webseeds))
	}
	if !cfg.NoDHT {
		nodes := bootstrapNodes(ctx, m.mi.Nodes)
		cfg.DhtStartingNodes = func(string) dht.StartingNodesGetter {
			return func() ([]dht.Addr, error) {
				addrs, err := nodes()
				diag.event("dht bootstrap=%d result=%s", len(addrs), diagnosticError(err))
				return addrs, err
			}
		}
	}
	cfg.DefaultStorage = cache
	cl, err := torrent.NewClient(cfg)
	if err != nil {
		diag.event("start failed=client result=%s", diagnosticError(err))
		cancel()
		cache.close()
		return nil, err
	}
	ok := false
	defer func() {
		if !ok {
			cancel()
			cl.Close()
			cache.close()
		}
	}()
	t, _, err := cl.AddTorrentSpec(spec)
	if err != nil {
		diag.event("start failed=torrent result=%s", diagnosticError(err))
		return nil, err
	}
	files := t.Files()
	if index >= len(files) || files[index].Length() != size {
		return nil, invalid
	}
	f := files[index]
	s := &session{cl: cl, t: t, reader: f.NewReader(), cache: cache, ctx: ctx, cancel: cancel,
		diag: diag, transport: transport, trackers: trackerCount, webSeeds: int64(len(spec.Webseeds)),
		done: make(chan struct{}), offset: f.Offset(), length: size, pl: m.info.PieceLength}
	// Only a file reader requests pieces. No torrent-wide DownloadAll.
	s.reader.SetReadahead(min(32<<20, limit/4))
	go s.watchEvictions()
	ok = true
	return s, nil
}

func (s *session) watchEvictions() {
	defer close(s.done)
	for {
		select {
		case <-s.ctx.Done():
			return
		case <-s.cache.wake:
			for i := range s.cache.invalidations() {
				s.t.Piece(i).UpdateCompletion()
			}
		}
	}
}

func (s *session) read(pos int64, out []byte, timeout time.Duration) (int, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if err := s.ctx.Err(); err != nil {
		return 0, err
	}
	if pos < 0 || pos >= s.length {
		return 0, io.EOF
	}
	if pos != s.pos.Load() {
		if _, err := s.reader.Seek(pos, io.SeekStart); err != nil {
			return 0, err
		}
		s.pos.Store(pos)
	}
	ctx, cancel := context.WithTimeout(s.ctx, timeout)
	defer cancel()
	s.reader.SetContext(ctx)
	n, err := s.reader.Read(out)
	s.pos.Add(int64(n))
	return n, err
}

func (s *session) networkStats(final bool) (torrent.TorrentStats, int64) {
	stats := s.t.Stats()
	var nodes, queries int64
	servers := s.cl.DhtServers()
	if len(servers) == 0 {
		nodes = -1
	}
	for _, server := range servers {
		if st, ok := server.Stats().(dht.ServerStats); ok {
			nodes += int64(st.Nodes)
			queries += st.OutboundQueriesAttempted
		}
	}
	s.diag.sample(&stats, nodes, queries, final)
	return stats, nodes
}

func (s *session) stats() [10]int64 {
	stats, nodes := s.networkStats(false)
	if stats.TotalPeers > 0 {
		s.seenPeers.Store(true)
	}
	var seen int64
	if s.seenPeers.Load() {
		seen = 1
	}
	pos := s.offset + s.pos.Load()
	end := pos
	c := s.cache
	c.mu.Lock()
	defer c.mu.Unlock()
	for end < s.offset+s.length {
		e := c.entries[int(end/s.pl)]
		if e == nil || e.node == nil {
			break
		}
		end = min((end/s.pl+1)*s.pl, s.offset+s.length)
	}
	// Keep in sync with TorrentStats in TorrentDataSource.kt. Web Seeds
	// contribute useful bytes but are never counted in ActivePeers.
	return [10]int64{int64(stats.ActivePeers), stats.BytesReadUsefulData.Int64(), end - pos, c.used,
		int64(stats.TotalPeers), nodes, s.trackers, seen, s.webSeeds, stats.WebSeeds.BytesReadUsefulData.Int64()}
}

func (s *session) close() {
	s.cancel()
	<-s.done
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.diag != nil {
		s.networkStats(true)
	}
	s.reader.Close()
	s.cl.Close()
	if s.transport != nil {
		s.transport.CloseIdleConnections()
	}
	s.cache.close()
}
