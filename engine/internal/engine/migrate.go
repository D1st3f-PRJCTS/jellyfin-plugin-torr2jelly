package engine

import (
	"t2j-stream/internal/importer"
	"t2j-stream/internal/store"
)

const migrationPrivateTrackers = "migration.private-trackers.v1"

// migrate runs one-time fixes of the stored torrents.
func (e *Engine) migrate() {
	if e.store.Meta(migrationPrivateTrackers) == nil {
		// Imports before the retracker cleanup kept TorrServer's public retrackers on private
		// torrents: drop them now (first tier only, known retrackers out).
		retr := importer.NewRetrackers()
		fixed, dropped := 0, 0
		for _, r := range e.store.List() {
			if !r.Private || r.Source != "torrserver" {
				continue
			}
			kept, out := retr.CleanPrivate(r.Trackers)
			if len(out) == 0 {
				continue
			}
			if _, err := e.store.Update(r.Hash, func(x *store.Record) { x.Trackers = kept }); err != nil {
				e.log.Error("migration: saving trackers", "hash", r.Hash, "err", err)
				continue
			}
			fixed++
			dropped += len(out)
		}
		if err := e.store.PutMeta(migrationPrivateTrackers, []byte("done")); err != nil {
			e.log.Error("migration: marking done", "err", err)
		}
		if fixed > 0 {
			e.log.Warn("migration: dropped TorrServer retrackers from private torrents", "torrents", fixed, "trackers", dropped)
		}
	}
}
