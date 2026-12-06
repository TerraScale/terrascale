package main

import (
	"context"
	"sync"
	"sync/atomic"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type realCtx struct {
	env *Env
	db  *ts.Database
	col *ts.Collection[Item]
	ids []string
}

var bg = context.Background()

func newClient(env *Env) *ts.Client {
	client, err := ts.NewClient(ts.ClientOptions{URL: env.URL, APIKey: env.APIKey})
	if err != nil {
		fatal(err)
	}
	return client
}

func handleFor(env *Env) (*ts.Database, *ts.Collection[Item]) {
	db := newClient(env).DBForProject(env.ProjectID, env.Database)
	return db, ts.CollectionOf[Item](db, env.Collection)
}

func crudSeqInsert(c *realCtx) BenchResult {
	count := c.env.Workload.Real.CrudSeqInsert.Count
	samples := make([]float64, 0, count)
	started := now()
	for i := 0; i < count; i++ {
		t0 := now()
		created := must(c.col.Insert(bg, itemData(i, c.env.Workload.Categories, "")))("insert %d", i)
		samples = append(samples, now()-t0)
		c.ids = append(c.ids, created.ID)
	}
	return latencyResult("crud_seq_insert", "real", samples, now()-started, count, "docs", nil, -1)
}

func crudSeqGet(c *realCtx) BenchResult {
	count := c.env.Workload.Real.CrudSeqGet.Count
	samples := make([]float64, 0, count)
	started := now()
	for i := 0; i < count; i++ {
		id := c.ids[i%len(c.ids)]
		t0 := now()
		doc := must(c.col.Get(bg, id, nil))("get %s", id)
		samples = append(samples, now()-t0)
		check(doc.ID == id, "get returned %s for %s", doc.ID, id)
	}
	return latencyResult("crud_seq_get", "real", samples, now()-started, count, "reads", nil, -1)
}

func crudSeqUpdate(c *realCtx) BenchResult {
	count := c.env.Workload.Real.CrudSeqUpdate.Count
	samples := make([]float64, 0, count)
	started := now()
	for i := 0; i < count; i++ {
		id := c.ids[i%len(c.ids)]
		t0 := now()
		doc := must(c.col.Update(bg, id, ts.Patch{"views": 1000 + i}, &ts.UpdateOptions{Unset: []string{"tags"}}))("update %s", id)
		samples = append(samples, now()-t0)
		check(doc.Data.Views != nil && *doc.Data.Views == int64(1000+i) && doc.Data.Tags == nil, "update %s did not apply views/$unset", id)
	}
	return latencyResult("crud_seq_update", "real", samples, now()-started, count, "updates", nil, -1)
}

func crudConcurrent(c *realCtx) BenchResult {
	workers := c.env.Workload.Real.CrudConcurrent.Workers
	perWorker := c.env.Workload.Real.CrudConcurrent.Total / workers
	samples := make([]float64, 0, workers*perWorker)
	var mu sync.Mutex
	var reads, writes atomic.Int64
	var wg sync.WaitGroup
	errs := make([]error, workers)
	started := now()
	for w := 0; w < workers; w++ {
		wg.Add(1)
		go func(w int) {
			defer wg.Done()
			local := make([]float64, 0, perWorker)
			errs[w] = capture(func() {
				for j := 0; j < perWorker; j++ {
					id := c.ids[(w*perWorker+j)%len(c.ids)]
					t0 := now()
					if j%2 == 0 {
						must(c.col.Get(bg, id, nil))("concurrent get %s", id)
						reads.Add(1)
					} else {
						must(c.col.Update(bg, id, ts.Patch{"views": 5000 + w*perWorker + j}, nil))("concurrent update %s", id)
						writes.Add(1)
					}
					local = append(local, now()-t0)
				}
			})
			mu.Lock()
			samples = append(samples, local...)
			mu.Unlock()
		}(w)
	}
	wg.Wait()
	totalMs := now() - started
	for _, err := range errs {
		if err != nil {
			panic(checkFailure{err})
		}
	}
	return latencyResult("crud_concurrent_32", "real", samples, totalMs, workers*perWorker, "ops", map[string]any{"workers": workers, "reads": reads.Load(), "writes": writes.Load()}, -1)
}

func bulkInsert(c *realCtx) BenchResult {
	batches := c.env.Workload.Real.BulkInsert.Batches
	batchSize := c.env.Workload.Real.BulkInsert.BatchSize
	samples := make([]float64, 0, batches)
	started := now()
	for b := 0; b < batches; b++ {
		docs := make([]Item, batchSize)
		for k := range docs {
			docs[k] = itemData(10_000+b*batchSize+k, c.env.Workload.Categories, "bulk")
		}
		t0 := now()
		inserted := must(c.col.BulkInsert(bg, docs))("bulkInsert batch %d", b)
		samples = append(samples, now()-t0)
		check(len(inserted.Items) == batchSize, "bulkInsert batch %d returned %d", b, len(inserted.Items))
	}
	totalMs := now() - started
	return latencyResult("bulk_insert_250", "real", samples, totalMs, batches*batchSize, "docs", map[string]any{
		"batches":    batches,
		"batchSize":  batchSize,
		"msPerBatch": roundTo(totalMs/float64(batches), 3),
		"method":     "BulkInsert",
	}, -1)
}

func queryFilteredSort(c *realCtx) BenchResult {
	count := c.env.Workload.Real.QueryFilteredSort.Count
	limit := c.env.Workload.Real.QueryFilteredSort.Limit
	samples := make([]float64, 0, count)
	rows := 0
	started := now()
	for i := 0; i < count; i++ {
		t0 := now()
		page := must(c.col.Query().
			WhereEq("category", "cat-"+itoa(i%c.env.Workload.Categories)).
			WhereGte("score", i%50).
			Sort("score", ts.Desc).
			Limit(limit).
			Run(bg))("query %d", i)
		samples = append(samples, now()-t0)
		rows += len(page.Items)
		for k := 1; k < len(page.Items); k++ {
			check(page.Items[k-1].Data.Score >= page.Items[k].Data.Score, "query %d not sorted desc", i)
		}
	}
	return latencyResult("query_filtered_sort", "real", samples, now()-started, count, "queries", map[string]any{"rows": rows}, -1)
}

func cursorStream(c *realCtx) BenchResult {
	docs := c.env.Workload.Real.CursorStream.Docs
	limit := c.env.Workload.Real.CursorStream.Limit
	var samples []float64
	seen, pages := 0, 0
	started := now()
	t0 := now()
	for page, err := range c.col.Query().WhereEq("category", "bulk").Limit(limit).IncludeTotal(false).StreamPages(bg) {
		samples = append(samples, now()-t0)
		seen += len(must(page, err)("stream page %d", pages).Items)
		pages++
		t0 = now()
	}
	totalMs := now() - started
	check(seen == docs, "cursor stream saw %d docs, expected %d", seen, docs)
	return latencyResult("cursor_stream_1000", "real", samples, totalMs, seen, "docs", map[string]any{"pages": pages, "limit": limit}, -1)
}

type realBench struct {
	name string
	run  func(*realCtx) BenchResult
}

func runReal(env *Env) []BenchResult {
	results := []BenchResult{}
	plan := []realBench{
		{"crud_seq_insert", crudSeqInsert},
		{"crud_seq_get", crudSeqGet},
		{"crud_seq_update", crudSeqUpdate},
		{"crud_concurrent_32", crudConcurrent},
		{"bulk_insert_250", bulkInsert},
		{"query_filtered_sort", queryFilteredSort},
		{"cursor_stream_1000", cursorStream},
		{"live_e2e_delivery", liveDelivery},
	}
	wanted := false
	for _, b := range plan {
		wanted = wanted || env.Wants(b.name)
	}
	if !wanted {
		return results
	}
	db, col := handleFor(env)
	c := &realCtx{env: env, db: db, col: col}
	_, warm := handleFor(env)
	for i := 0; i < 20; i++ {
		if _, err := warm.Query().WhereEq("category", "warmup").Limit(1).Run(bg); err != nil {
			fatal(err)
		}
	}
	for _, b := range plan {
		if !env.Wants(b.name) {
			continue
		}
		if len(c.ids) == 0 && b.name != "crud_seq_insert" {
			for i := 0; i < 50; i++ {
				doc, err := c.col.Insert(bg, itemData(i, env.Workload.Categories, ""))
				if err != nil {
					fatal(err)
				}
				c.ids = append(c.ids, doc.ID)
			}
		}
		var result BenchResult
		err := capture(func() { result = b.run(c) })
		if err != nil {
			logf("  %-22s FAILED %s", b.name, err)
			results = append(results, failedResult(b.name, "real", err))
			continue
		}
		logf("  %-22s %10v %s/s  p50 %vms  p95 %vms", b.name, result.OpsPerSec, result.Unit, deref(result.P50Ms), deref(result.P95Ms))
		results = append(results, result)
	}
	return results
}

func deref(p *float64) any {
	if p == nil {
		return "null"
	}
	return *p
}
