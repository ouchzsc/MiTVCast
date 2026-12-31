package main

import (
	"bytes"
	"context"
	"errors"
	"io"
	"net"
	"os"
	"path/filepath"
	"slices"
	"sync"
	"testing"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/bencode"
	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/storage"
)

const pieceSize = 32 << 10
const cacheLimit = 8 * pieceSize

func TestPeerAndTrackerPolicy(t *testing.T) {
	cfg := clientConfig(&metadata{})
	if cfg.NoDHT || cfg.DisablePEX || !cfg.NoDefaultPortForwarding || !cfg.NoUpload ||
		!cfg.DisableWebseeds || cfg.Seed || cfg.TrackerInsecureSkipVerify {
		t.Fatal("unexpected public torrent settings")
	}
	for _, value := range []string{"127.0.0.1", "10.0.0.1", "172.16.0.1", "192.168.0.1", "169.254.1.2", "100.64.0.1", "::1", "224.0.0.1"} {
		if _, blocked := cfg.IPBlocklist.Lookup(net.ParseIP(value)); !blocked {
			t.Errorf("unexpected peer address allowed: %s", value)
		}
	}
	if _, blocked := cfg.IPBlocklist.Lookup(net.ParseIP("1.1.1.1")); blocked {
		t.Fatal("public peer address blocked")
	}
	tier := []string{"https://tracker.example/a", "udp://tracker.example:80/announce"}
	got := trackers([][]string{tier, {"file:///a", "wss://tracker.example", tier[0], "http://user@tracker.example/"}})
	if len(got) != 1 || !slices.Equal(got[0], tier) {
		t.Fatalf("unfiltered tracker list %v", got)
	}
}

func encodeTorrent(t *testing.T, info metainfo.Info) []byte {
	t.Helper()
	private := true
	info.Private = &private
	raw, err := bencode.Marshal(info)
	if err != nil {
		t.Fatal(err)
	}
	data, err := bencode.Marshal(metainfo.MetaInfo{InfoBytes: raw})
	if err != nil {
		t.Fatal(err)
	}
	return data
}

// The only peer source is an explicit loopback address supplied by the test.
func localConfig(m *metadata) *torrent.ClientConfig {
	cfg := clientConfig(m).SetListenAddr("127.0.0.1:0")
	cfg.NoDHT, cfg.DisablePEX, cfg.DisableTrackers = true, true, true
	cfg.DisableUTP, cfg.DisableIPv6, cfg.NoDefaultPortForwarding = true, true, true
	cfg.PeriodicallyAnnounceTorrentsToDht = false
	cfg.LocalServiceDiscovery = nil
	cfg.IPBlocklist = nil
	return cfg
}

func TestInvalidMetainfo(t *testing.T) {
	info := metainfo.Info{Name: "clip.mp4", PieceLength: pieceSize, Length: pieceSize, Pieces: make([]byte, 20)}
	valid := encodeTorrent(t, info)
	cases := map[string][]byte{
		"empty": nil, "oversize": make([]byte, (4<<20)+1),
		"truncated": valid[:len(valid)-1], "trailing": append(valid, 'x'),
		"invalid length": []byte("d4:info999999999:ae"),
	}
	for name, mutate := range map[string]func(*metainfo.Info){
		"negative length":   func(i *metainfo.Info) { i.Length = -1 },
		"wrong piece count": func(i *metainfo.Info) { i.Length++ },
		"truncated hash":    func(i *metainfo.Info) { i.Pieces = i.Pieces[:19] },
		"small piece":       func(i *metainfo.Info) { i.Length, i.PieceLength = 8192, 8192 },
		"large piece":       func(i *metainfo.Info) { i.PieceLength = 33 << 20 },
		"ambiguous files":   func(i *metainfo.Info) { i.Files = []metainfo.FileInfo{{Length: pieceSize}} },
	} {
		bad := info
		mutate(&bad)
		cases[name] = encodeTorrent(t, bad)
	}
	for name, data := range cases {
		if m, err := inspect(data); m != nil || !errors.Is(err, invalid) {
			t.Errorf("%s: expected invalid metadata, got %v", name, err)
		}
	}
}

func TestVideoSelectionSkipsPaddingAndLinks(t *testing.T) {
	files := []metainfo.FileInfo{
		{Path: []string{"notes.txt"}, Length: 40},
		{Path: []string{"season", "a.MKV"}, Length: 2048},
		{Path: []string{"padding.mp4"}, Length: pieceSize - 2088},
		{Path: []string{"alias.ts"}, Length: 32},
		{Path: []string{"empty.mov"}},
		{Path: []string{"season", "b.mp4"}, Length: 4096},
	}
	files[2].Attr, files[3].Attr = "p", "l"
	info := metainfo.Info{Name: "test", PieceLength: pieceSize, Pieces: make([]byte, 40), Files: files}
	m, err := inspect(encodeTorrent(t, info))
	if err != nil {
		t.Fatal(err)
	}
	want := []video{{1, "season/a.MKV", 2048}, {5, "season/b.mp4", 4096}}
	if !slices.Equal(m.videos, want) {
		t.Fatalf("video indices must refer to original files: got %+v", m.videos)
	}
	cfg := clientConfig(m)
	if !cfg.NoDHT || !cfg.DisablePEX || cfg.PeriodicallyAnnounceTorrentsToDht || !cfg.NoUpload || cfg.Seed {
		t.Fatal("unexpected discovery or upload settings for private metadata")
	}
	root := t.TempDir()
	for _, tc := range []struct {
		index int
		limit int64
	}{
		{-1, cacheLimit}, {0, cacheLimit}, {2, cacheLimit}, {3, cacheLimit}, {4, cacheLimit},
		{6, cacheLimit}, {1, 4*pieceSize - 1}, {5, (512 << 20) + 1},
	} {
		s, err := start(m, tc.index, root, tc.limit, localConfig(m))
		if s != nil {
			s.close()
			t.Fatalf("started invalid selection %+v", tc)
		}
		if !errors.Is(err, invalid) {
			t.Fatalf("selection %+v: %v", tc, err)
		}
	}
	if entries, err := os.ReadDir(root); err != nil || len(entries) != 0 {
		t.Fatalf("invalid selections left files: %v (%v)", entries, err)
	}
}

func localSession(t *testing.T, m *metadata, index int, limit int64) (*session, func()) {
	t.Helper()
	root := t.TempDir()
	s, err := start(m, index, root, limit, localConfig(m))
	if err != nil {
		t.Fatal(err)
	}
	stop := sync.OnceFunc(func() {
		closed := make(chan struct{})
		go func() { s.close(); close(closed) }()
		select {
		case <-closed:
		case <-time.After(5 * time.Second):
			t.Fatal("session close hung")
		}
		if entries, err := os.ReadDir(root); err != nil || len(entries) != 0 {
			t.Fatalf("cache not removed: %v (%v)", entries, err)
		}
	})
	t.Cleanup(stop)
	if s.cache.limit != limit {
		t.Fatalf("cache limit %d, want %d", s.cache.limit, limit)
	}
	return s, stop
}

func TestCancelPendingReadWithoutPeers(t *testing.T) {
	info := metainfo.Info{Name: "clip.mp4", PieceLength: pieceSize, Length: pieceSize, Pieces: make([]byte, 20)}
	m, err := inspect(encodeTorrent(t, info))
	if err != nil {
		t.Fatal(err)
	}
	s, stop := localSession(t, m, 0, cacheLimit)
	buf := make([]byte, 1024)
	if n, err := s.read(0, buf, 25*time.Millisecond); n != 0 || !errors.Is(err, context.DeadlineExceeded) {
		t.Fatalf("peerless read: n=%d err=%v", n, err)
	}
	done := make(chan error, 1)
	go func() {
		_, err := s.read(100, buf, 30*time.Second)
		done <- err
	}()
	deadline := time.Now().Add(2 * time.Second)
	for s.pos.Load() != 100 {
		if time.Now().After(deadline) {
			t.Fatal("second read did not start")
		}
		time.Sleep(time.Millisecond)
	}
	stop()
	select {
	case err := <-done:
		if !errors.Is(err, context.Canceled) {
			t.Fatalf("expected canceled read, got %v", err)
		}
	case <-time.After(time.Second):
		t.Fatal("pending read not released by close")
	}
}

func checkDiskUsage(t *testing.T, c *pieceCache) {
	t.Helper()
	c.mu.Lock()
	defer c.mu.Unlock()
	files, err := os.ReadDir(c.dir)
	if err != nil {
		t.Fatal(err)
	}
	var total int64
	for _, f := range files {
		stat, err := f.Info()
		if err != nil {
			t.Fatal(err)
		}
		total += stat.Size()
	}
	if total <= 0 || total > c.used || c.used > c.limit {
		t.Fatalf("disk=%d reserved=%d limit=%d", total, c.used, c.limit)
	}
}

func seededSession(t *testing.T, path string, pl int64, index int, limit int64) *session {
	t.Helper()
	info := metainfo.Info{PieceLength: pl}
	if err := info.BuildFromFilePath(path); err != nil {
		t.Fatal(err)
	}
	m, err := inspect(encodeTorrent(t, info))
	if err != nil {
		t.Fatal(err)
	}
	cfg := localConfig(m)
	files := storage.NewFileOpts(storage.NewFileClientOpts{
		ClientBaseDir: filepath.Dir(path), PieceCompletion: storage.NewMapPieceCompletion(),
	})
	t.Cleanup(func() { files.Close() })
	cfg.DefaultStorage, cfg.Seed, cfg.NoUpload = files, true, false
	cl, err := torrent.NewClient(cfg)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { cl.Close() })
	seed, err := cl.AddTorrent(&m.mi)
	if err != nil {
		t.Fatal(err)
	}
	select {
	case <-seed.Complete().On():
	case <-time.After(10 * time.Second):
		t.Fatal("seeder verification timed out")
	}
	s, _ := localSession(t, m, index, limit)
	if s.t.AddPeers([]torrent.PeerInfo{{Addr: cl.ListenAddrs()[0]}}) != 1 {
		t.Fatal("could not add local peer")
	}
	return s
}

func TestStreamSeekAndRewindAfterEviction(t *testing.T) {
	dir := filepath.Join(t.TempDir(), "series")
	if err := os.Mkdir(dir, 0700); err != nil {
		t.Fatal(err)
	}
	// A non-aligned file shares its initial and final pieces with other files.
	const prefix = 2*pieceSize + 19
	data := make([]byte, 96*pieceSize+351)
	for i := range data {
		data[i] = byte(i*31 ^ i>>8 ^ i>>15)
	}
	for name, body := range map[string][]byte{
		"a.mkv": make([]byte, prefix), "b.MP4": data, "c.bin": make([]byte, pieceSize),
	} {
		if err := os.WriteFile(filepath.Join(dir, name), body, 0600); err != nil {
			t.Fatal(err)
		}
	}
	s := seededSession(t, dir, pieceSize, 1, cacheLimit)
	if s.offset != prefix || s.length != int64(len(data)) {
		t.Fatalf("wrong file extent: %d + %d", s.offset, s.length)
	}
	readRange := func(start, end int) {
		t.Helper()
		buf := make([]byte, pieceSize+71)
		for pos := start; pos < end; {
			n, err := s.read(int64(pos), buf[:min(len(buf), end-pos)], 5*time.Second)
			if n <= 0 || (err != nil && !(err == io.EOF && pos+n == len(data))) {
				t.Fatalf("at %d read %d: %v, stats %v", pos, n, err, s.stats())
			}
			if !bytes.Equal(buf[:n], data[pos:pos+n]) {
				t.Fatalf("incorrect data at %d", pos)
			}
			checkDiskUsage(t, s.cache)
			pos += n
		}
	}
	readRange(0, 1024)
	if stats := s.stats(); stats[1] <= 0 || stats[1] >= s.length || stats[2] <= 0 || stats[3] > cacheLimit {
		t.Fatalf("expected buffered playback before full download, stats %v", stats)
	}
	readRange(71*pieceSize+123, len(data)-100)
	tail := make([]byte, 512)
	if n, err := s.read(s.length-100, tail, time.Second); n != 100 || err != io.EOF || !bytes.Equal(tail[:n], data[len(data)-100:]) {
		t.Fatalf("last read crossed selected file boundary: n=%d err=%v", n, err)
	}
	if n, err := s.read(s.length, make([]byte, 1), time.Second); n != 0 || err != io.EOF {
		t.Fatalf("read past video: n=%d err=%v", n, err)
	}
	if _, err := os.Stat(s.cache.path(prefix / pieceSize)); !os.IsNotExist(err) {
		t.Fatalf("first piece should have been evicted: %v", err)
	}
	before := s.stats()[1]
	readRange(0, 2*pieceSize)
	if after := s.stats()[1]; after <= before || after >= s.length {
		t.Fatalf("expected partial re-download on rewind, bytes %d -> %d", before, after)
	}
}

func TestStreamEightMiBPieces(t *testing.T) {
	if testing.Short() {
		t.Skip("writes a 72 MiB fixture and streams with a 32 MiB cache")
	}
	const pl = 8 << 20
	path := filepath.Join(t.TempDir(), "film.mkv")
	f, err := os.Create(path)
	if err != nil {
		t.Fatal(err)
	}
	// Different bytes per piece catch a seek accidentally returning cached data.
	for i := range 9 {
		block := bytes.Repeat([]byte{byte(i + 1)}, 64<<10)
		for range pl / len(block) {
			if _, err := f.Write(block); err != nil {
				f.Close()
				t.Fatal(err)
			}
		}
	}
	if err := f.Close(); err != nil {
		t.Fatal(err)
	}
	s := seededSession(t, path, pl, 0, 4*pl)
	readPiece := func(i int) {
		t.Helper()
		buf := make([]byte, 4096)
		n, err := s.read(int64(i*pl), buf, 10*time.Second)
		if n != len(buf) || err != nil || !bytes.Equal(buf, bytes.Repeat([]byte{byte(i + 1)}, len(buf))) {
			t.Fatalf("piece %d: read %d bytes, err=%v, stats=%v", i, n, err, s.stats())
		}
		checkDiskUsage(t, s.cache)
	}
	readPiece(0)
	if stats := s.stats(); stats[1] < pl || stats[1] >= s.length || stats[2] < pl-4096 {
		t.Fatalf("expected partial download with one verified piece, stats %v", stats)
	}
	for i := 5; i < 9; i++ {
		readPiece(i)
	}
	if _, err := os.Stat(s.cache.path(0)); !os.IsNotExist(err) {
		t.Fatalf("expected eviction after skipping beyond cache: %v", err)
	}
	before := s.stats()[1]
	readPiece(0)
	if after := s.stats()[1]; after-before < pl {
		t.Fatalf("rewind did not re-fetch a complete piece: %d -> %d", before, after)
	}
}
