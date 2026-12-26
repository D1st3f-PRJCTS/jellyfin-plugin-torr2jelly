package cache

import (
	"context"
	"io"
	"math"
	"os"
	"sync/atomic"
	"time"

	g "github.com/anacrolix/generics"
	"github.com/anacrolix/torrent/metainfo"
	"github.com/anacrolix/torrent/storage"
)

// Storage returns the anacrolix storage backed by the manager.
func (m *Manager) Storage() storage.ClientImpl { return clientImpl{m} }

type clientImpl struct{ m *Manager }

func (c clientImpl) OpenTorrent(_ context.Context, info *metainfo.Info, ih metainfo.Hash) (storage.TorrentImpl, error) {
	t := c.m.torrent(ih)
	t.open(info)
	return storage.TorrentImpl{
		PieceWithHash: func(p metainfo.Piece, _ g.Option[[]byte]) storage.PieceImpl {
			return pieceImpl{t: t, idx: p.Index(), length: p.Length()}
		},
		Close: func() error {
			t.close()
			return nil
		},
	}, nil
}

type pieceImpl struct {
	t      *Torrent
	idx    int
	length int64
}

func (pi pieceImpl) ReadAt(b []byte, off int64) (int, error) {
	t := pi.t
	p := t.lookup(pi.idx)
	if p == nil {
		return 0, errPieceMissing
	}
	p.mu.RLock()
	if p.complete && !p.verified {
		p.mu.RUnlock()
		if err := t.verify(p); err != nil {
			return 0, err
		}
		p.mu.RLock()
	}
	defer p.mu.RUnlock()
	var f *os.File
	var err error
	switch {
	case p.complete:
		f, err = t.handle(p, false, false)
	case p.part.Load() > 0:
		f, err = t.handle(p, true, false)
	default:
		return 0, errPieceMissing
	}
	if err != nil {
		return 0, err
	}
	n, err := f.ReadAt(b, off)
	if n == len(b) {
		err = nil
	} else if err == nil {
		err = io.ErrUnexpectedEOF
	}
	return n, err
}

func (pi pieceImpl) WriteAt(b []byte, off int64) (int, error) {
	t := pi.t
	m := t.m
	if m.critical() {
		m.writeRefused.Add(1)
		m.Kick()
		return 0, ErrDiskFull
	}
	p := t.piece(pi.idx, pi.length)
	p.mu.RLock()
	defer p.mu.RUnlock()
	if p.complete {
		return len(b), nil
	}
	f, err := t.handle(p, true, true)
	if err != nil {
		return 0, err
	}
	n, err := f.WriteAt(b, off)
	if n > 0 {
		// Rewrites of a chunk are counted twice; MarkComplete settles the piece at its length.
		add := int64(n)
		if over := p.part.Load() + add - p.length; over > 0 {
			add -= over
		}
		if add > 0 {
			p.part.Add(add)
			t.used.Add(add)
			m.used.Add(add)
		}
		p.access.Store(time.Now().UnixNano())
		m.afterWrite(int64(n))
	}
	return n, err
}

func (pi pieceImpl) MarkComplete() error {
	t := pi.t
	p := t.piece(pi.idx, pi.length)
	p.mu.Lock()
	defer p.mu.Unlock()
	if p.complete {
		return nil
	}
	t.m.closeHandle(p)
	if err := os.Rename(t.partPath(p.idx), t.finalPath(p.idx)); err != nil {
		return err
	}
	pb := p.part.Swap(0)
	delta := p.length - pb
	t.used.Add(delta)
	t.m.used.Add(delta)
	p.complete, p.verified = true, true
	now := time.Now().UnixNano()
	p.access.Store(now)
	atomic.StoreInt64(&p.persisted, now)
	return nil
}

func (pi pieceImpl) MarkNotComplete() error {
	t := pi.t
	p := t.lookup(pi.idx)
	if p == nil {
		return nil
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	t.m.closeHandle(p)
	var freed int64
	if p.complete {
		os.Remove(t.finalPath(p.idx))
		freed += p.length
	}
	if pb := p.part.Swap(0); pb > 0 {
		os.Remove(t.partPath(p.idx))
		freed += pb
	}
	t.used.Add(-freed)
	t.m.used.Add(-freed)
	p.complete, p.verified = false, false
	return nil
}

func (pi pieceImpl) Completion() storage.Completion {
	p := pi.t.lookup(pi.idx)
	if p == nil {
		return storage.Completion{Ok: true}
	}
	p.mu.RLock()
	defer p.mu.RUnlock()
	return storage.Completion{Ok: true, Complete: p.complete}
}

func floatBits(f float64) uint64     { return math.Float64bits(f) }
func floatFromBits(u uint64) float64 { return math.Float64frombits(u) }
