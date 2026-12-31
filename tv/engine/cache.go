package main

import (
	"container/list"
	"context"
	"io"
	"os"
	"path/filepath"
	"strconv"
	"sync"

	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/storage"
)

// One session, one torrent. Reserve the entire piece on its first write, so
// out-of-order writes and sparse files can never overcommit the byte budget.
type pieceCache struct {
	mu          sync.Mutex
	dir         string
	limit, used int64
	completed   list.List // least recently read verified piece first
	openFiles   int
	entries     map[int]*entry
	dirty       map[int]struct{}
	wake        chan struct{}
}

type entry struct {
	file *os.File
	size int64
	node *list.Element
}

type piece struct {
	*pieceCache
	index int
	size  int64
}

func newCache(root string, limit int64) (*pieceCache, error) {
	dir, err := os.MkdirTemp(root, "play-")
	if err != nil {
		return nil, err
	}
	return &pieceCache{dir: dir, limit: limit, entries: make(map[int]*entry), dirty: make(map[int]struct{}), wake: make(chan struct{}, 1)}, nil
}

func (c *pieceCache) OpenTorrent(_ context.Context, _ *metainfo.Info, _ metainfo.Hash) (storage.TorrentImpl, error) {
	return storage.TorrentImpl{
		Piece: func(p metainfo.Piece) storage.PieceImpl { return piece{c, p.Index(), p.Length()} },
		Close: c.close,
	}, nil
}

func (c *pieceCache) close() error {
	c.mu.Lock()
	defer c.mu.Unlock()
	for _, e := range c.entries {
		if e.file != nil {
			e.file.Close()
		}
	}
	c.entries = nil
	c.completed.Init()
	c.openFiles = 0
	c.used = 0
	return os.RemoveAll(c.dir)
}

func (c *pieceCache) path(i int) string {
	// Never use a name or path from the torrent on the filesystem.
	return filepath.Join(c.dir, strconv.Itoa(i))
}

func (c *pieceCache) closeWriter(e *entry) {
	if e.file != nil {
		e.file.Close()
		e.file = nil
		c.openFiles--
	}
}

func (c *pieceCache) unmark(e *entry) {
	if e.node != nil {
		c.completed.Remove(e.node)
		e.node = nil
	}
}

func (c *pieceCache) evict() error {
	var index int
	if front := c.completed.Front(); front != nil {
		index = front.Value.(int)
	} else {
		// Repeated seeks can leave only abandoned partial pieces.
		for i := range c.entries {
			index = i
			break
		}
	}
	victim := c.entries[index]
	if victim == nil {
		return io.ErrShortWrite
	}
	c.closeWriter(victim)
	if err := os.Remove(c.path(index)); err != nil && !os.IsNotExist(err) {
		return err
	}
	c.unmark(victim)
	delete(c.entries, index)
	c.used -= victim.size
	// UpdateCompletion takes the client lock, which can already be held
	// when storage is called. Notify the session outside both locks.
	c.dirty[index] = struct{}{}
	select {
	case c.wake <- struct{}{}:
	default:
	}
	return nil
}

func (c *pieceCache) invalidations() map[int]struct{} {
	c.mu.Lock()
	defer c.mu.Unlock()
	stale := c.dirty
	c.dirty = make(map[int]struct{})
	return stale
}

func (p piece) WriteAt(data []byte, off int64) (int, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.entries == nil || off < 0 || off > p.size-int64(len(data)) {
		return 0, io.ErrShortWrite
	}
	e := p.entries[p.index]
	if e == nil {
		for p.used+p.size > p.limit {
			if err := p.evict(); err != nil {
				return 0, err
			}
		}
		e = &entry{size: p.size}
		p.entries[p.index] = e
		p.used += p.size
	}
	if e.file == nil {
		f, err := os.OpenFile(p.path(p.index), os.O_CREATE|os.O_RDWR, 0600)
		if err != nil {
			return 0, err
		}
		e.file = f
		p.openFiles++
	}
	p.unmark(e)
	n, err := e.file.WriteAt(data, off)
	// Small pieces and repeated seeks can otherwise exhaust Android's
	// file descriptor limit while multiple partial pieces remain.
	if p.openFiles > 64 {
		p.closeWriter(e)
	}
	return n, err
}

func (p piece) ReadAt(data []byte, off int64) (int, error) {
	p.mu.Lock()
	defer p.mu.Unlock()
	e := p.entries[p.index]
	if e == nil {
		return 0, io.EOF
	}
	if e.node != nil {
		p.completed.MoveToBack(e.node)
	}
	if e.file != nil {
		return e.file.ReadAt(data, off)
	}
	f, err := os.Open(p.path(p.index))
	if err != nil {
		p.unmark(e)
		return 0, err
	}
	defer f.Close()
	return f.ReadAt(data, off)
}

func (p piece) Completion() storage.Completion {
	p.mu.Lock()
	defer p.mu.Unlock()
	e := p.entries[p.index]
	return storage.Completion{Ok: true, Complete: e != nil && e.node != nil}
}

func (p piece) mark(verified bool) error {
	p.mu.Lock()
	defer p.mu.Unlock()
	if e := p.entries[p.index]; e != nil {
		p.closeWriter(e)
		p.unmark(e)
		if verified {
			e.node = p.completed.PushBack(p.index)
		}
	}
	return nil
}

func (p piece) MarkComplete() error    { return p.mark(true) }
func (p piece) MarkNotComplete() error { return p.mark(false) }
