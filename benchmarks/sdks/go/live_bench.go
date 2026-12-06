package main

import (
	"math"
	"strconv"
	"strings"
	"sync"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type liveTracker struct {
	mu           sync.Mutex
	insertIssued map[int]float64
	insertSeen   map[int]float64
	updateIssued map[int]float64
	updateSeen   map[int]float64
}

func (t *liveTracker) observe(handle *ts.LiveQuery) {
	at := now()
	items := handle.Get().Items
	t.mu.Lock()
	defer t.mu.Unlock()
	for _, row := range items {
		title := strOf(row.Data["title"])
		if !strings.HasPrefix(title, "live-") {
			continue
		}
		index, err := strconv.Atoi(title[5:])
		if err != nil {
			continue
		}
		if _, issued := t.insertIssued[index]; issued {
			if _, seen := t.insertSeen[index]; !seen {
				t.insertSeen[index] = at
			}
		}
		views, _ := numOf(row.Data["views"])
		marker := int(views) - 50_000
		if marker >= 0 {
			if _, issued := t.updateIssued[marker]; issued {
				if _, seen := t.updateSeen[marker]; !seen {
					t.updateSeen[marker] = at
				}
			}
		}
	}
}

func (t *liveTracker) counts() (int, int) {
	t.mu.Lock()
	defer t.mu.Unlock()
	return len(t.insertSeen), len(t.updateSeen)
}

func (t *liveTracker) issue(m map[int]float64, i int) {
	t.mu.Lock()
	m[i] = now()
	t.mu.Unlock()
}

func liveDelivery(c *realCtx) BenchResult {
	cfg := c.env.Workload.Real.LiveDelivery
	inserts, updates, timeoutMs := cfg.Inserts, cfg.Updates, float64(cfg.TimeoutMs)
	handle := must(c.col.Live(bg, &ts.LiveQueryOptions{Where: filterPtr(ts.Eq("category", "live")), Limit: ts.Int(500)}, nil))("live query")
	defer handle.Close()
	t := &liveTracker{insertIssued: map[int]float64{}, insertSeen: map[int]float64{}, updateIssued: map[int]float64{}, updateSeen: map[int]float64{}}
	unsubscribe := handle.Subscribe(func() { t.observe(handle) })
	defer unsubscribe()
	ready := now() + timeoutMs
	for handle.Status() != ts.LiveStatusLive {
		check(now() < ready, "live query never became live (status %s)", handle.Status())
		sleepMs(5)
	}
	ids := make([]string, 0, inserts)
	started := now()
	for i := 0; i < inserts; i++ {
		t.issue(t.insertIssued, i)
		item := itemData(i, c.env.Workload.Categories, "live")
		item.Title = "live-" + itoa(i)
		item.Views = i64(0)
		doc := must(c.col.Insert(bg, item))("live insert %d", i)
		ids = append(ids, doc.ID)
	}
	for i := 0; i < updates; i++ {
		t.issue(t.updateIssued, i)
		must(c.col.Update(bg, ids[i%len(ids)], ts.Patch{"views": 50_000 + i}, nil))("live update %d", i)
	}
	deadline := now() + timeoutMs
	for {
		ins, upd := t.counts()
		if ins >= inserts && upd >= updates {
			break
		}
		check(now() < deadline, "live delivery stalled: %d/%d inserts, %d/%d updates", ins, inserts, upd, updates)
		sleepMs(2)
		t.observe(handle)
	}
	t.mu.Lock()
	samples := make([]float64, 0, inserts+updates)
	lastSeen := math.Inf(-1)
	for i, at := range t.insertSeen {
		samples = append(samples, at-t.insertIssued[i])
		lastSeen = max(lastSeen, at)
	}
	for i, at := range t.updateSeen {
		samples = append(samples, at-t.updateIssued[i])
		lastSeen = max(lastSeen, at)
	}
	t.mu.Unlock()
	return latencyResult("live_e2e_delivery", "real", samples, lastSeen-started, inserts+updates, "events", map[string]any{"inserts": inserts, "updates": updates, "debounceMs": 16}, -1)
}
