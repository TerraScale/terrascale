package main

import (
	"context"
	"fmt"
	"strings"
	"sync"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

const liveTimeout = 20 * time.Second

func waitUntil(predicate func() bool, label string) {
	deadline := time.Now().Add(liveTimeout)
	for !predicate() {
		check(time.Now().Before(deadline), "timed out waiting for %s", label)
		time.Sleep(10 * time.Millisecond)
	}
}

func waitLive(feed *ts.LiveQuery) {
	waitUntil(func() bool {
		status := feed.Status()
		check(status != ts.LiveStatusError, "live query errored: %v", feed.Err())
		return status == ts.LiveStatusLive
	}, "live status")
}

type opRecorder struct {
	mu   sync.Mutex
	prev map[string]string
	ops  []string
}

func rowContent(row *ts.LiveRow) string {
	return row.UpdatedAt + "|" + fmt.Sprint(row.Data["views"]) + "|" + fmt.Sprint(row.Data["score"]) + "|" + strOf(row.Data["title"])
}

func (r *opRecorder) observe(items []*ts.LiveRow) {
	r.mu.Lock()
	defer r.mu.Unlock()
	next := make(map[string]string, len(items))
	for _, row := range items {
		content := rowContent(row)
		next[row.ID] = content
		before, ok := r.prev[row.ID]
		switch {
		case !ok:
			r.ops = append(r.ops, "put")
		case before != content:
			r.ops = append(r.ops, "chg")
		}
	}
	for id := range r.prev {
		if _, ok := next[id]; !ok {
			r.ops = append(r.ops, "rm")
		}
	}
	r.prev = next
}

func (r *opRecorder) has(kinds ...string) bool {
	r.mu.Lock()
	defer r.mu.Unlock()
	for _, k := range kinds {
		found := false
		for _, op := range r.ops {
			found = found || op == k
		}
		if !found {
			return false
		}
	}
	return true
}

func liveRowNum(feed *ts.LiveQuery, id, field string) (float64, bool) {
	row, ok := feed.Row(id)
	if !ok {
		return 0, false
	}
	return numOf(row.Data[field])
}

func (s *e2eSuite) liveFrames() string {
	writer := ts.CollectionOf[Item](newClient(s.env).DBForProject(s.env.ProjectID, s.env.Database), e2eCollection)
	session := s.db.Live(nil)
	defer session.Close()
	feed := must(session.Query(e2eCollection, &ts.LiveQueryOptions{
		Where: filterPtr(ts.Eq("category", "live-frames")),
		Sort:  []ts.SortSpec{{Field: "score", Direction: ts.Asc}},
		Limit: ts.Int(50),
	}))("live query")
	rec := &opRecorder{prev: map[string]string{}}
	unsubscribe := feed.Subscribe(func() { rec.observe(feed.Items()) })
	defer unsubscribe()
	waitLive(feed)
	doc := must(writer.Insert(bg, Item{Title: "frame doc", Category: "live-frames", Score: 5}))("writer insert")
	waitUntil(func() bool { _, ok := feed.Row(doc.ID); return ok }, "live put")
	waitUntil(func() bool { return rec.has("put") }, "put op")
	must(writer.Update(bg, doc.ID, ts.Patch{"views": 99}, nil))("writer update")
	waitUntil(func() bool { v, ok := liveRowNum(feed, doc.ID, "views"); return ok && v == 99 }, "live chg")
	waitUntil(func() bool { return rec.has("chg") }, "chg op")
	typed := must(ts.LiveItems[Item](feed))("decode live rows")
	check(len(typed) == 1 && typed[0].Data.Views != nil && *typed[0].Data.Views == 99 && typed[0].Data.Title == "frame doc", "typed live rows mismatch: %+v", typed)
	must(writer.Delete(bg, doc.ID, nil))("writer delete")
	waitUntil(func() bool { _, ok := feed.Row(doc.ID); return !ok }, "live rm")
	waitUntil(func() bool { return rec.has("put", "chg", "rm") }, "put/chg/rm ops")
	rec.mu.Lock()
	defer rec.mu.Unlock()
	return strings.Join(rec.ops, ",")
}

func describe(m *ts.LiveMutation) string {
	ctx, cancel := context.WithTimeout(bg, liveTimeout)
	defer cancel()
	if _, err := m.WaitSettled(ctx); err != nil {
		if code := ts.ErrorCode(err); code == ts.CodeTimeout || code == ts.CodeAborted {
			return "timeout:" + m.ID()
		}
		return "rejected:" + errCode(err)
	}
	return "settled:" + m.ID()
}

func countTitle(items []*ts.LiveRow, title string) int {
	n := 0
	for _, row := range items {
		if strOf(row.Data["title"]) == title {
			n++
		}
	}
	return n
}

func (s *e2eSuite) confirmedInsert() string {
	session := s.db.Live(nil)
	defer session.Close()
	feed := must(session.Query(e2eCollection, &ts.LiveQueryOptions{Where: filterPtr(ts.Eq("category", "confirmed")), Limit: ts.Int(50)}))("live query")
	waitLive(feed)
	var mu sync.Mutex
	maxSeen := 0
	pendingSeen := false
	unsubscribe := feed.Subscribe(func() {
		items := feed.Items()
		mu.Lock()
		maxSeen = max(maxSeen, countTitle(items, "confirmed insert"))
		for _, row := range items {
			pendingSeen = pendingSeen || row.Pending
		}
		mu.Unlock()
	})
	defer unsubscribe()
	m := session.Mutate().Insert(bg, e2eCollection, ts.Document{"title": "confirmed insert", "category": "confirmed", "score": 3}, nil)
	outcome := describe(m)
	check(strings.HasPrefix(outcome, "settled:"), "insert outcome %s", outcome)
	waitUntil(func() bool {
		items := feed.Items()
		return countTitle(items, "confirmed insert") == 1 && len(items) == 1
	}, "confirmed insert")
	server := must(s.items.Query().WhereEq("category", "confirmed").Run(bg))("server check")
	items := feed.Items()
	check(len(server.Items) == 1 && server.Items[0].ID == items[0].ID && items[0].ID == m.ID(), "server state differs from live state")
	mu.Lock()
	defer mu.Unlock()
	check(maxSeen <= 1, "insert appeared %d times", maxSeen)
	check(!pendingSeen && !items[0].Pending, "tentative row surfaced in live results")
	return outcome
}

func (s *e2eSuite) rejectedUpdate() string {
	seeded := must(s.items.Insert(bg, Item{Title: "rollback target", Category: "rollback", Score: 50}))("seed")
	session := s.db.Live(nil)
	defer session.Close()
	feed := must(session.Query(e2eCollection, &ts.LiveQueryOptions{Where: filterPtr(ts.Eq("category", "rollback")), Limit: ts.Int(10)}))("live query")
	waitUntil(func() bool { _, ok := feed.Row(seeded.ID); return ok }, "seed visible")
	var mu sync.Mutex
	var scores []string
	unsubscribe := feed.Subscribe(func() {
		if v, ok := liveRowNum(feed, seeded.ID, "score"); ok {
			mu.Lock()
			scores = append(scores, fmt.Sprint(v))
			mu.Unlock()
		}
	})
	defer unsubscribe()
	m := session.Mutate().Update(bg, e2eCollection, seeded.ID, ts.Patch{"score": -5}, nil)
	outcome := describe(m)
	check(strings.HasPrefix(outcome, "rejected:"), "constraint violation not rejected (%s)", outcome)
	score, ok := liveRowNum(feed, seeded.ID, "score")
	check(ok && score == 50, "live score %v after rejection", score)
	server := must(s.items.Get(bg, seeded.ID, nil))("server check")
	check(server.Data.Score == 50, "server state changed despite rejection")
	mu.Lock()
	defer mu.Unlock()
	for _, v := range scores {
		check(v == "50", "rejected score became visible: [%s]", strings.Join(scores, ","))
	}
	return fmt.Sprintf("%s, observed scores [%s]", outcome, strings.Join(scores, ","))
}
