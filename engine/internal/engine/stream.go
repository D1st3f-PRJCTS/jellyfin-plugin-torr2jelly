package engine

import (
	"context"
	"errors"
	"io"
	"time"

	"github.com/anacrolix/torrent"
	"github.com/anacrolix/torrent/metainfo"

	"t2j-stream/internal/cache"
	"t2j-stream/internal/compat"
)

var (
	ErrFileNotFound = errors.New("file not found")
	ErrClosed       = errors.New("torrent closed")
)

// Stream is one open file of a torrent for one HTTP request.
type Stream struct {
	e      *Engine
	a      *Active
	File   compat.File
	tf     *torrent.File
	r      torrent.Reader
	prot   *cache.Protection
	pieceL int64
	nPiece int

	pos       int64
	lastPiece int
	Stalls    int
	StallTime time.Duration
	// Whether the piece of the first read was on disk when the read started.
	Warm        bool
	readStarted bool
	closed      bool
}

// Resolve finds a torrent by info-hash and makes sure it is loaded with its info. Unknown hashes
// give ErrNotFound (with DHT off there is nowhere to get their metadata from).
func (e *Engine) Resolve(ctx context.Context, h metainfo.Hash, reason string) (*Active, error) {
	if e.meta(h.HexString()) == nil {
		e.mu.Lock()
		a := e.active[h]
		e.mu.Unlock()
		if a == nil {
			return nil, ErrNotFound
		}
	}
	a, err := e.load(h, reason)
	if err != nil {
		return nil, err
	}
	if a.t.Info() != nil {
		return a, nil
	}
	wctx, cancel := e.waitCtx(ctx, e.conf().MetadataTimeout)
	defer cancel()
	select {
	case <-a.t.GotInfo():
		e.mu.Lock()
		if a.files == nil {
			a.files = compat.Files(a.t.Info())
		}
		e.mu.Unlock()
		return a, nil
	case <-a.t.Closed():
		return nil, ErrClosed
	case <-wctx.Done():
		return nil, ErrNoInfo
	}
}

// Files of a loaded torrent with info.
func (a *Active) Files() []compat.File { return a.files }

func (a *Active) Torrent() *torrent.Torrent { return a.t }

// Status of a loaded torrent.
func (e *Engine) StatusOf(a *Active) *compat.TorrentStatus { return e.statusFiles(a.hashStr, true) }

// OpenStream opens file id (TorrServer numbering) of a loaded torrent. A torrent with one file
// serves it whatever the id, as TorrServer does.
func (e *Engine) OpenStream(ctx context.Context, a *Active, id int) (*Stream, error) {
	e.mu.Lock()
	files := a.files
	e.mu.Unlock()
	var file *compat.File
	if len(files) == 1 {
		file = &files[0]
	} else {
		for i := range files {
			if files[i].Id == id {
				file = &files[i]
				break
			}
		}
	}
	if file == nil {
		return nil, ErrFileNotFound
	}
	tf := findTorrentFile(a.t, *file)
	if tf == nil {
		return nil, ErrFileNotFound
	}
	info := a.t.Info()
	s := &Stream{e: e, a: a, File: *file, tf: tf, pieceL: info.PieceLength, nPiece: info.NumPieces(), lastPiece: -1}
	s.r = tf.NewReader()
	s.r.SetContext(ctx)
	// Start small (players probe with short reads after every seek) and grow with the contiguous
	// run up to the configured readahead.
	maxRA := e.conf().Readahead
	minRA := min(maxRA, 16<<20)
	s.r.SetReadaheadFunc(func(rc torrent.ReadaheadContext) int64 {
		return min(max(minRA, 2*(rc.CurrentPos-rc.ContiguousReadStartPos)), maxRA)
	})
	s.prot = e.cache.Protect(a.hash)
	e.readerOpened(a)
	s.protect()
	e.prefetchEdges(a, tf)
	return s, nil
}

// findTorrentFile maps a TorrServer-numbered file to the client's file: by path, then by layout.
func findTorrentFile(t *torrent.Torrent, f compat.File) *torrent.File {
	files := t.Files()
	for _, tf := range files {
		if tf.Path() == f.Path {
			return tf
		}
	}
	for _, tf := range files {
		if tf.Offset() == f.Offset && tf.Length() == f.Length {
			return tf
		}
	}
	return nil
}

// prefetchEdges asks for the last ProtectEdges bytes of a file early: players read the index of
// MP4 (and seek tables of MKV) from the end before they play.
func (e *Engine) prefetchEdges(a *Active, tf *torrent.File) {
	edge := e.conf().ProtectEdges
	if edge <= 0 || tf.Length() <= 2*edge {
		return
	}
	pl := a.t.Info().PieceLength
	begin := int((tf.Offset() + tf.Length() - edge) / pl)
	end := int((tf.Offset()+tf.Length()-1)/pl) + 1
	a.t.DownloadPieces(begin, end)
}

func (s *Stream) Length() int64 { return s.tf.Length() }

func (s *Stream) pieceAt(fileOff int64) int {
	return int((s.tf.Offset() + fileOff) / s.pieceL)
}

// protect keeps the pieces from the read position through the readahead, and the file's edges,
// out of eviction, and marks the current piece as recently used.
func (s *Stream) protect() {
	cur := s.pieceAt(s.pos)
	ahead := s.pieceAt(min(s.pos+s.e.conf().Readahead, s.tf.Length()-1)) + 2
	ranges := [][2]int{{max(cur-1, 0), min(ahead, s.nPiece)}}
	if edge := s.e.conf().ProtectEdges; edge > 0 {
		ranges = append(ranges,
			[2]int{s.pieceAt(0), s.pieceAt(min(edge, s.tf.Length()-1)) + 1},
			[2]int{s.pieceAt(max(s.tf.Length()-edge, 0)), s.pieceAt(s.tf.Length()-1) + 1})
	}
	s.prot.Set(ranges...)
}

func (s *Stream) Read(p []byte) (int, error) {
	if !s.readStarted {
		s.readStarted = true
		if pc := s.pieceAt(s.pos); pc < s.nPiece {
			s.Warm = s.a.t.PieceState(pc).Complete
		}
	}
	start := time.Now()
	n, err := s.r.Read(p)
	if d := time.Since(start); d >= s.e.conf().StallThreshold {
		s.Stalls++
		s.StallTime += d
		s.e.M.StreamStalls.Inc()
		s.e.M.StreamStallTime.Observe(d.Seconds())
		s.e.log.Warn("stream stall", "hash", s.a.hashStr, "file", s.File.Id, "pos", s.pos, "waited", d.Round(time.Millisecond).String(),
			"peers", s.a.t.Stats().ActivePeers)
	}
	if n > 0 {
		s.a.streamed.Add(int64(n))
		s.pos += int64(n)
		if pc := s.pieceAt(max(s.pos-1, 0)); pc != s.lastPiece {
			s.lastPiece = pc
			s.e.cache.Touch(s.a.hash, pc)
			s.protect()
		}
	}
	return n, err
}

func (s *Stream) Seek(off int64, whence int) (int64, error) {
	pos, err := s.r.Seek(off, whence)
	if err == nil && pos != s.pos {
		s.pos = pos
		s.protect()
	}
	return pos, err
}

func (s *Stream) Close() error {
	if s.closed {
		return nil
	}
	s.closed = true
	s.prot.Release()
	err := s.r.Close()
	s.e.readerClosed(s.a)
	return err
}

var _ io.ReadSeekCloser = (*Stream)(nil)

// Hash of the stream's torrent.
func (s *Stream) Hash() string { return s.a.hashStr }

// ActivePeers of the stream's torrent right now.
func (s *Stream) ActivePeers() int { return s.a.t.Stats().ActivePeers }
