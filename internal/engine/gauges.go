package engine

import "t2j-stream/internal/metrics"

func (e *Engine) gauges() metrics.Gauges {
	f := func(v int64) float64 { return float64(v) }
	peers := func(pick func(connected, seeders, known int) int) func() float64 {
		return func() float64 {
			e.mu.Lock()
			defer e.mu.Unlock()
			n := 0
			for _, a := range e.active {
				ts := a.t.Stats()
				n += pick(ts.ActivePeers, ts.ConnectedSeeders, ts.TotalPeers)
			}
			return float64(n)
		}
	}
	liveSum := func(pick func(up, down, hashBad int64) int64) int64 {
		e.mu.Lock()
		defer e.mu.Unlock()
		var n int64
		for _, a := range e.active {
			ts := a.t.Stats()
			n += pick(ts.BytesWrittenData.Int64(), ts.BytesReadUsefulData.Int64(), ts.PiecesDirtiedBad.Int64())
		}
		return n
	}
	return metrics.Gauges{
		CacheUsed:     func() float64 { return f(e.cache.Used()) },
		CacheBudget:   func() float64 { return f(e.cache.Budget()) },
		DiskFree:      func() float64 { return f(e.cache.DiskFree()) },
		DiskMinFree:   func() float64 { return f(e.cache.MinFree()) },
		OpenFiles:     func() float64 { return float64(e.cache.OpenHandles()) },
		EvictedBytes:  func() float64 { return f(e.cache.EvictedBytes()) },
		EvictedPieces: func() float64 { return f(e.cache.EvictedPieces()) },
		VerifiedOK:    func() float64 { return f(e.cache.VerifiedOK()) },
		VerifyFailed:  func() float64 { return f(e.cache.VerifyFailed()) },
		WritesRefused: func() float64 { return f(e.cache.WritesRefused()) },
		TorrentsStored: func() float64 {
			return float64(len(e.store.List()))
		},
		TorrentsLoaded:   func() float64 { l, _ := e.counts(); return float64(l) },
		TorrentsSeeding:  func() float64 { _, s := e.counts(); return float64(s) },
		PeersConnected:   peers(func(c, _, _ int) int { return c }),
		SeedersConnected: peers(func(_, s, _ int) int { return s }),
		PeersKnown:       peers(func(_, _, k int) int { return k }),
		DownloadSpeed:    func() float64 { return f(e.downSpeed.Load()) },
		UploadSpeed:      func() float64 { return f(e.upSpeed.Load()) },
		DownloadedTotal: func() float64 {
			return f(e.droppedDown.Load() + liveSum(func(_, d, _ int64) int64 { return d }))
		},
		UploadedTotal: func() float64 {
			return f(e.droppedUp.Load() + liveSum(func(u, _, _ int64) int64 { return u }))
		},
		PieceHashFailures: func() float64 {
			return f(e.droppedHashBad.Load() + liveSum(func(_, _, b int64) int64 { return b }))
		},
		PeerPort: func() float64 { return float64(e.socks.Port()) },
		UploadLimit: func() float64 {
			l := e.upLimiter.Limit()
			if l == limitOf(0) {
				return 0
			}
			return float64(l)
		},
	}
}
