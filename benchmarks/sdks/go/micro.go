package main

import (
	"fmt"
	"net/http"
	"os"
	"strings"
	"sync"
	"sync/atomic"
	"time"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type sseRun struct {
	events    int
	documents int
	ms        float64
}

func sseParseOnce(m *Manifest, bytes []byte, chunk int) sseRun {
	db := fakeDatabase(func(r *http.Request) []byte {
		if isEvents(r) {
			return bytes
		}
		return nil
	}, chunk)
	started := now()
	sub := must(ts.CollectionOf[Item](db, m.Sse.Collection).Subscribe(bg, &ts.SubscribeOptions{Reconnect: ts.Bool(false), IdleTimeout: -1}))("subscribe")
	defer sub.Close()
	run := sseRun{}
	for ev, err := range sub.Events() {
		if err != nil {
			check(ts.ErrorCode(err) == ts.CodeStreamEnded, "sse subscription failed: %v", err)
			break
		}
		run.events++
		if ev.Document != nil {
			run.documents++
		}
	}
	run.ms = now() - started
	return run
}

func microSseParse(env *Env, m *Manifest) BenchResult {
	chunk := env.Workload.Micro.SseParse.ChunkBytes
	bytes := must(os.ReadFile(m.Sse.File))("read sse fixture")
	sseParseOnce(m, bytes, chunk)
	run := sseParseOnce(m, bytes, chunk)
	check(run.events == m.Sse.Frames, "sse parse produced %d events, expected %d", run.events, m.Sse.Frames)
	return latencyResult("micro_sse_parse", "micro", nil, run.ms, run.events, "frames", map[string]any{"bytes": len(bytes), "chunkBytes": chunk, "documents": run.documents}, int64(len(bytes)))
}

func fastSession() *ts.LiveSessionOptions {
	return &ts.LiveSessionOptions{Debounce: -1, VerifyDigests: ts.Bool(false), IdleTimeout: -1, MaxReconnectAttempts: ts.Int(0)}
}

func liveFixtureDB(bytes []byte) *ts.Database {
	return fakeDatabase(func(r *http.Request) []byte {
		if isLive(r) {
			return bytes
		}
		return nil
	}, 16_384)
}

type doneSignal struct {
	once sync.Once
	ch   chan struct{}
	at   float64
	err  error
}

func newDone() *doneSignal {
	return &doneSignal{ch: make(chan struct{})}
}

func (d *doneSignal) finish(err error) {
	d.once.Do(func() {
		d.at = now()
		d.err = err
		close(d.ch)
	})
}

func (d *doneSignal) wait(handle *ts.LiveQuery, label string) {
	timeout := time.NewTimer(2 * time.Minute)
	defer timeout.Stop()
	tick := time.NewTicker(time.Millisecond)
	defer tick.Stop()
	for {
		select {
		case <-d.ch:
			if d.err != nil {
				panic(checkFailure{d.err})
			}
			return
		case <-timeout.C:
			panic(checkFailure{fmt.Errorf("%s stream never delivered the end marker", label)})
		case <-tick.C:
			if handle.Status() == ts.LiveStatusError {
				panic(checkFailure{fmt.Errorf("%s errored: %v", label, handle.Err())})
			}
		}
	}
}

func livePatchOnce(m *Manifest, bytes []byte) (float64, int, int) {
	session := liveFixtureDB(bytes).Live(fastSession())
	defer session.Close()
	started := now()
	handle := must(session.Query(m.Live.Collection, &ts.LiveQueryOptions{Name: m.Live.Query}))("live query")
	var reads atomic.Int64
	rows := 0
	fired := false
	done := newDone()
	unsubscribe := handle.Subscribe(func() {
		snapshot := handle.Get()
		reads.Add(1)
		if fired {
			return
		}
		if _, ok := snapshot.Row("__end__"); ok {
			fired = true
			rows = len(snapshot.Items)
			done.finish(nil)
		}
	})
	done.wait(handle, "live patch")
	unsubscribe()
	return done.at - started, int(reads.Load()), rows
}

func microLivePatch(m *Manifest) BenchResult {
	bytes := must(os.ReadFile(m.Live.File))("read live fixture")
	livePatchOnce(m, bytes)
	ms, reads, rows := livePatchOnce(m, bytes)
	check(rows == m.Live.FinalRows, "live patch ended with %d rows, expected %d", rows, m.Live.FinalRows)
	return latencyResult("micro_live_patch", "micro", nil, ms, m.Live.Deltas, "deltas", map[string]any{
		"rows":          m.Live.Rows,
		"finalRows":     rows,
		"snapshotReads": reads,
		"bytes":         len(bytes),
	}, int64(len(bytes)))
}

func aggregateOnce(m *Manifest, bytes []byte) (float64, int) {
	session := liveFixtureDB(bytes).Live(fastSession())
	defer session.Close()
	started := now()
	handle := must(session.Aggregate(m.Aggregate.Collection, ts.LiveAggregateOptions{
		Name:    m.Aggregate.Query,
		GroupBy: []string{"category"},
		Metrics: []ts.AggregateMetric{ts.Metric("n", ts.AggCount, ""), ts.Metric("v", ts.AggSum, "views")},
	}))("live aggregate")
	var reads atomic.Int64
	done := newDone()
	unsubscribe := handle.Subscribe(func() {
		rows := handle.Get().AggregateRows
		reads.Add(1)
		if len(rows) > 0 && strOf(rows[0]["category"]) == "__end__" {
			if len(rows) == m.Aggregate.Rows {
				done.finish(nil)
			} else {
				done.finish(fmt.Errorf("aggregate frame had %d rows", len(rows)))
			}
		}
	})
	done.wait(handle, "aggregate")
	unsubscribe()
	return done.at - started, int(reads.Load())
}

func microAggregateDiff(m *Manifest) BenchResult {
	bytes := must(os.ReadFile(m.Aggregate.File))("read aggregate fixture")
	aggregateOnce(m, bytes)
	ms, reads := aggregateOnce(m, bytes)
	return latencyResult("micro_aggregate_diff", "micro", nil, ms, m.Aggregate.Frames, "frames", map[string]any{
		"rowsPerFrame":  m.Aggregate.Rows,
		"snapshotReads": reads,
		"bytes":         len(bytes),
	}, int64(len(bytes)))
}

func bookmarkPass(lines []string, count int) (float64, int, string) {
	var current ts.ParsedBookmark
	has := false
	updates := 0
	started := now()
	for i := 0; i < count; i++ {
		candidate, ok := ts.ParseBookmark(lines[i%len(lines)])
		if ok && (!has || candidate.NewerThan(current)) {
			current, has = candidate, true
			updates++
		}
	}
	ms := now() - started
	final := ""
	if has {
		final = fmt.Sprintf("%s:%d:%d", current.OriginNode, current.Seq, current.HLC)
	}
	return ms, updates, final
}

func microBookmark(env *Env, m *Manifest) BenchResult {
	raw := must(os.ReadFile(m.Bookmarks.File))("read bookmarks")
	var lines []string
	for _, line := range strings.Split(string(raw), "\n") {
		if line != "" {
			lines = append(lines, line)
		}
	}
	count := env.Workload.Micro.BookmarkObserve.Count
	bookmarkPass(lines, count/10)
	ms, updates, final := bookmarkPass(lines, count)
	return latencyResult("micro_bookmark_observe", "micro", nil, ms, count, "observations", map[string]any{"updates": updates, "final": final}, -1)
}

func queryPass(env *Env, count int) (float64, int64) {
	client, err := ts.NewClient(ts.ClientOptions{URL: "http://bench.invalid", APIKey: "tsk_bench"})
	if err != nil {
		fatal(err)
	}
	col := ts.CollectionOf[Item](client.DBForProject("proj_bench", "benchdb"), env.Collection)
	categories := make([]string, env.Workload.Categories)
	for i := range categories {
		categories[i] = "cat-" + itoa(i)
	}
	var bytes int64
	started := now()
	for i := 0; i < count; i++ {
		req := col.Query().
			WhereEq("category", categories[i%len(categories)]).
			WhereGte("score", i%50).
			WhereLt("views", 900).
			WhereIsNotNull("title").
			Sort("score", ts.Desc).
			Sort("views", ts.Asc).
			Limit(20).
			Offset(i % 3).
			ToRequest()
		encoded, err := req.AppendJSON(make([]byte, 0, 256))
		if err != nil {
			panic(checkFailure{err})
		}
		bytes += int64(len(encoded))
	}
	return now() - started, bytes
}

func microQueryBuild(env *Env) BenchResult {
	count := env.Workload.Micro.QueryBuild.Count
	queryPass(env, count/10)
	ms, bytes := queryPass(env, count)
	return latencyResult("micro_query_build", "micro", nil, ms, count, "queries", map[string]any{"jsonBytes": bytes}, bytes)
}

type microBench struct {
	name string
	run  func() BenchResult
}

func runMicro(env *Env) []BenchResult {
	results := []BenchResult{}
	m, err := readManifest(env.Fixtures)
	if err != nil {
		for _, name := range []string{"micro_sse_parse", "micro_live_patch", "micro_aggregate_diff", "micro_bookmark_observe", "micro_query_build"} {
			if env.Wants(name) {
				results = append(results, failedResult(name, "micro", err))
			}
		}
		return results
	}
	plan := []microBench{
		{"micro_sse_parse", func() BenchResult { return microSseParse(env, m) }},
		{"micro_live_patch", func() BenchResult { return microLivePatch(m) }},
		{"micro_aggregate_diff", func() BenchResult { return microAggregateDiff(m) }},
		{"micro_bookmark_observe", func() BenchResult { return microBookmark(env, m) }},
		{"micro_query_build", func() BenchResult { return microQueryBuild(env) }},
	}
	for _, b := range plan {
		if !env.Wants(b.name) {
			continue
		}
		var result BenchResult
		if err := capture(func() { result = b.run() }); err != nil {
			logf("  %-22s FAILED %s", b.name, err)
			results = append(results, failedResult(b.name, "micro", err))
			continue
		}
		mb := ""
		if result.MbPerSec != nil {
			mb = fmt.Sprintf("  %v MB/s", *result.MbPerSec)
		}
		logf("  %-22s %12v %s/s%s", b.name, result.OpsPerSec, result.Unit, mb)
		results = append(results, result)
	}
	return results
}
