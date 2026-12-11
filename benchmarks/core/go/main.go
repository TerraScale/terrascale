package main

import (
	"encoding/json"
	"fmt"
	"math"
	"os"
	"path/filepath"
	"runtime"
	"sort"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
)

const (
	categories             = 8
	insertSingleCount      = 500
	bulkBatches            = 4
	bulkBatchSize          = 250
	getByIdCount           = 5000
	updatePartialCount     = 500
	queryCount             = 1000
	searchCount            = 1000
	aggregateCount         = 500
	concurrentReaders      = 8
	concurrentReadsPerTask = 500
	concurrentWrites       = 400
)

var topics = []string{
	"distributed sqlite replication hybrid storage",
	"causal consistency multi region edge routing",
	"zstd cold tiering snapshot backup recovery",
	"reactive live queries optimistic ui mutations",
	"fulltext bm25 search indexing analytics",
	"atomic transactions relational foreign keys",
	"streaming cursor pagination ndjson export",
	"hmac webhook delivery cryptographic verification",
}

var searchTerms = []string{
	"sqlite",
	"causal",
	"zstd",
	"reactive",
	"bm25",
	"atomic",
	"cursor",
	"hmac",
}

type BenchMetric struct {
	Name      string  `json:"name"`
	Ops       int     `json:"ops"`
	TotalMs   float64 `json:"totalMs"`
	OpsPerSec float64 `json:"opsPerSec"`
	P50Us     float64 `json:"p50Us"`
	P95Us     float64 `json:"p95Us"`
	P99Us     float64 `json:"p99Us"`
	CpuMs     float64 `json:"cpuMs"`
	BytesOut  int64   `json:"bytesOut"`
}

type BenchReport struct {
	Engine        string        `json:"engine"`
	Runtime       string        `json:"runtime"`
	SqliteVersion string        `json:"sqliteVersion"`
	ColdStartMs   float64       `json:"coldStartMs"`
	SetupMs       float64       `json:"setupMs"`
	TotalCpuMs    float64       `json:"totalCpuMs"`
	UserCpuMs     float64       `json:"userCpuMs"`
	SysCpuMs      float64       `json:"sysCpuMs"`
	PeakRssMb     float64       `json:"peakRssMb"`
	Benchmarks    []BenchMetric `json:"benchmarks"`
}

func main() {
	dataDir, coldMode := parseArgs(os.Args[1:])
	if err := os.MkdirAll(dataDir, 0o755); err != nil {
		panic(err)
	}

	tBoot := time.Now()
	engine, err := NewEngine(dataDir, "bench-node")
	if err != nil {
		panic(err)
	}
	defer engine.Close()
	coldStartMs := float64(time.Since(tBoot).Nanoseconds()) / 1e6

	if coldMode {
		db, authors := setupDatabase(engine, "cold")
		buf := make([]byte, 0, 1024)
		id, out, err := db.InsertArticle(makeArticlePayload(0, authors[0]), buf)
		if err != nil {
			panic(err)
		}
		if _, err := db.GetArticle(id, out); err != nil {
			panic(err)
		}
		fmt.Printf("%.3f\n", float64(time.Since(tBoot).Nanoseconds())/1e6)
		return
	}

	runWarmup(engine)

	tSetup := time.Now()
	db, authors := setupDatabase(engine, "bench")
	setupMs := float64(time.Since(tSetup).Nanoseconds()) / 1e6

	articleIds := make([]string, 0, insertSingleCount+(bulkBatches*bulkBatchSize)+concurrentWrites)
	results := make([]BenchMetric, 0, 8)

	m1, ids1 := benchInsertSingle(db, authors)
	articleIds = append(articleIds, ids1...)
	results = append(results, m1)

	m2, ids2 := benchBulkInsert(db, authors)
	articleIds = append(articleIds, ids2...)
	results = append(results, m2)

	results = append(results, benchGetById(db, articleIds))
	results = append(results, benchUpdatePartial(db, articleIds))
	results = append(results, benchQueryFilteredSort(db))
	results = append(results, benchSearchFts(db))
	results = append(results, benchAggregateGroupBy(db))
	results = append(results, benchConcurrentRw(db, authors, articleIds))

	userCpuMs, sysCpuMs, peakRssMb := readRusage()
	totalCpuMs := userCpuMs + sysCpuMs

	report := BenchReport{
		Engine:        "go",
		Runtime:       runtime.Version(),
		SqliteVersion: sqliteVersion(),
		ColdStartMs:   round3(coldStartMs),
		SetupMs:       round3(setupMs),
		TotalCpuMs:    round3(totalCpuMs),
		UserCpuMs:     round3(userCpuMs),
		SysCpuMs:      round3(sysCpuMs),
		PeakRssMb:     round2(peakRssMb),
		Benchmarks:    results,
	}
	out, err := json.Marshal(report)
	if err != nil {
		panic(err)
	}
	fmt.Println(string(out))
}

func parseArgs(args []string) (string, bool) {
	dataDir := filepath.Join(os.TempDir(), fmt.Sprintf("ts-core-bench-go-%d", os.Getpid()))
	cold := false
	for i := 0; i < len(args); i++ {
		if args[i] == "--data-dir" && i+1 < len(args) {
			dataDir = args[i+1]
			i++
		} else if args[i] == "--cold-check" {
			cold = true
		}
	}
	return dataDir, cold
}

func setupDatabase(engine *Engine, key string) (*DbHandle, []string) {
	db, err := engine.OpenDatabase(key)
	if err != nil {
		panic(err)
	}
	authors := make([]string, 8)
	for i := 0; i < 8; i++ {
		region := "fra"
		if i%2 == 0 {
			region = "gru"
		}
		payload := []byte(fmt.Sprintf(`{"name":"Author %d","email":"author-%s-%d@example.com","region":"%s"}`, i, key, i, region))
		id, err := db.InsertAuthor(payload)
		if err != nil {
			panic(err)
		}
		authors[i] = id
	}
	return db, authors
}

func runWarmup(engine *Engine) {
	db, authors := setupDatabase(engine, "warmup")
	buf := make([]byte, 0, 32*1024)
	ids := make([]string, 0, 120)
	for i := 0; i < 60; i++ {
		var id string
		var err error
		id, buf, err = db.InsertArticle(makeArticlePayload(i, authors[i%len(authors)]), buf)
		if err != nil {
			panic(err)
		}
		ids = append(ids, id)
	}
	batch := make([][]byte, 60)
	for i := 0; i < 60; i++ {
		batch[i] = makeArticlePayload(60+i, authors[(60+i)%len(authors)])
	}
	bIds, outBuf, err := db.BulkInsertArticles(batch, buf)
	if err != nil {
		panic(err)
	}
	buf = outBuf
	ids = append(ids, bIds...)
	for i := 0; i < 1000; i++ {
		buf, err = db.GetArticle(ids[i%len(ids)], buf)
		if err != nil {
			panic(err)
		}
	}
	for i := 0; i < 200; i++ {
		patch := []byte(fmt.Sprintf(`{"score":%d,"views":%d}`, (i*19)%1000, i+10))
		buf, err = db.UpdateArticlePartial(ids[i%len(ids)], patch, buf)
		if err != nil {
			panic(err)
		}
	}
	for i := 0; i < 400; i++ {
		buf, _, err = db.QueryFilteredSort(fmt.Sprintf("cat-%d", i%categories), 250, 20, buf)
		if err != nil {
			panic(err)
		}
	}
	for i := 0; i < 200; i++ {
		buf, _, err = db.SearchFts(searchTerms[i%len(searchTerms)], 20, buf)
		if err != nil {
			panic(err)
		}
	}
	for i := 0; i < 100; i++ {
		buf, _, err = db.AggregateGroupBy(buf)
		if err != nil {
			panic(err)
		}
	}
	time.Sleep(100 * time.Millisecond)
	engine.CloseDatabase("warmup")
}

func benchInsertSingle(db *DbHandle, authors []string) (BenchMetric, []string) {
	payloads := make([][]byte, insertSingleCount)
	for i := 0; i < insertSingleCount; i++ {
		payloads[i] = makeArticlePayload(i, authors[i%len(authors)])
	}
	samples := make([]float64, insertSingleCount)
	ids := make([]string, insertSingleCount)
	buf := make([]byte, 0, 1024)
	var bytesOut int64

	cpu0 := readCpuMs()
	tAll := time.Now()
	for i := 0; i < insertSingleCount; i++ {
		t0 := time.Now()
		id, out, err := db.InsertArticle(payloads[i], buf)
		if err != nil {
			panic(err)
		}
		buf = out
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
		ids[i] = id
	}
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0
	return buildMetric("insert_single", insertSingleCount, elapsedMs, samples, cpuMs, bytesOut), ids
}

func benchBulkInsert(db *DbHandle, authors []string) (BenchMetric, []string) {
	batches := make([][][]byte, bulkBatches)
	for b := 0; b < bulkBatches; b++ {
		batch := make([][]byte, bulkBatchSize)
		for k := 0; k < bulkBatchSize; k++ {
			idx := insertSingleCount + (b * bulkBatchSize) + k
			batch[k] = makeArticlePayload(idx, authors[idx%len(authors)])
		}
		batches[b] = batch
	}
	samples := make([]float64, bulkBatches)
	ids := make([]string, 0, bulkBatches*bulkBatchSize)
	buf := make([]byte, 0, 128*1024)
	var bytesOut int64

	cpu0 := readCpuMs()
	tAll := time.Now()
	for b := 0; b < bulkBatches; b++ {
		t0 := time.Now()
		bIds, out, err := db.BulkInsertArticles(batches[b], buf)
		if err != nil {
			panic(err)
		}
		buf = out
		bytesOut += int64(len(out))
		samples[b] = float64(time.Since(t0).Nanoseconds()) / 1e3
		ids = append(ids, bIds...)
	}
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0
	return buildMetric("bulk_insert_250", bulkBatches*bulkBatchSize, elapsedMs, samples, cpuMs, bytesOut), ids
}

func benchGetById(db *DbHandle, ids []string) BenchMetric {
	lookupIds := make([]string, getByIdCount)
	for i := 0; i < getByIdCount; i++ {
		lookupIds[i] = ids[i%len(ids)]
	}
	samples := make([]float64, getByIdCount)
	buf := make([]byte, 0, 1024)
	var bytesOut int64

	cpu0 := readCpuMs()
	tAll := time.Now()
	for i := 0; i < getByIdCount; i++ {
		t0 := time.Now()
		out, err := db.GetArticle(lookupIds[i], buf)
		if err != nil {
			panic(err)
		}
		buf = out
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0
	return buildMetric("get_by_id", getByIdCount, elapsedMs, samples, cpuMs, bytesOut)
}

func benchUpdatePartial(db *DbHandle, ids []string) BenchMetric {
	targetIds := make([]string, updatePartialCount)
	patches := make([][]byte, updatePartialCount)
	for i := 0; i < updatePartialCount; i++ {
		targetIds[i] = ids[i%len(ids)]
		patches[i] = []byte(fmt.Sprintf(`{"score":%d,"views":%d}`, ((i*53)+17)%1000, 100+i))
	}
	samples := make([]float64, updatePartialCount)
	buf := make([]byte, 0, 1024)
	var bytesOut int64

	cpu0 := readCpuMs()
	tAll := time.Now()
	for i := 0; i < updatePartialCount; i++ {
		t0 := time.Now()
		out, err := db.UpdateArticlePartial(targetIds[i], patches[i], buf)
		if err != nil {
			panic(err)
		}
		buf = out
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0
	return buildMetric("update_partial", updatePartialCount, elapsedMs, samples, cpuMs, bytesOut)
}

func benchQueryFilteredSort(db *DbHandle) BenchMetric {
	queryCats := make([]string, queryCount)
	for i := 0; i < queryCount; i++ {
		queryCats[i] = fmt.Sprintf("cat-%d", i%categories)
	}
	samples := make([]float64, queryCount)
	buf := make([]byte, 0, 16*1024)
	var bytesOut int64

	cpu0 := readCpuMs()
	tAll := time.Now()
	for i := 0; i < queryCount; i++ {
		t0 := time.Now()
		out, count, err := db.QueryFilteredSort(queryCats[i], 250, 20, buf)
		if err != nil || count == 0 {
			panic(fmt.Sprintf("query failed: err=%v count=%d", err, count))
		}
		buf = out
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0
	return buildMetric("query_filtered_sort", queryCount, elapsedMs, samples, cpuMs, bytesOut)
}

func benchSearchFts(db *DbHandle) BenchMetric {
	searchArgs := make([]string, searchCount)
	for i := 0; i < searchCount; i++ {
		searchArgs[i] = searchTerms[i%len(searchTerms)]
	}
	samples := make([]float64, searchCount)
	buf := make([]byte, 0, 16*1024)
	var bytesOut int64

	cpu0 := readCpuMs()
	tAll := time.Now()
	for i := 0; i < searchCount; i++ {
		t0 := time.Now()
		out, count, err := db.SearchFts(searchArgs[i], 20, buf)
		if err != nil || count == 0 {
			panic(fmt.Sprintf("search failed: err=%v count=%d", err, count))
		}
		buf = out
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0
	return buildMetric("search_fts_bm25", searchCount, elapsedMs, samples, cpuMs, bytesOut)
}

func benchAggregateGroupBy(db *DbHandle) BenchMetric {
	samples := make([]float64, aggregateCount)
	buf := make([]byte, 0, 1024)
	var bytesOut int64

	cpu0 := readCpuMs()
	tAll := time.Now()
	for i := 0; i < aggregateCount; i++ {
		t0 := time.Now()
		out, count, err := db.AggregateGroupBy(buf)
		if err != nil || count != categories {
			panic(fmt.Sprintf("aggregate failed: err=%v count=%d", err, count))
		}
		buf = out
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0
	return buildMetric("aggregate_groupby", aggregateCount, elapsedMs, samples, cpuMs, bytesOut)
}

func benchConcurrentRw(db *DbHandle, authors, ids []string) BenchMetric {
	totalOps := (concurrentReaders * concurrentReadsPerTask) + concurrentWrites
	samples := make([]float64, totalOps)

	readerIds := make([][]string, concurrentReaders)
	for r := 0; r < concurrentReaders; r++ {
		rIds := make([]string, concurrentReadsPerTask)
		for i := 0; i < concurrentReadsPerTask; i++ {
			rIds[i] = ids[(r*97+i)%len(ids)]
		}
		readerIds[r] = rIds
	}

	baseIdx := insertSingleCount + (bulkBatches * bulkBatchSize)
	writePayloads := make([][]byte, concurrentWrites)
	for i := 0; i < concurrentWrites; i++ {
		writePayloads[i] = makeArticlePayload(baseIdx+i, authors[i%len(authors)])
	}

	var bytesOut atomic.Int64
	var readyWg sync.WaitGroup
	var doneWg sync.WaitGroup
	startCh := make(chan struct{})

	readyWg.Add(concurrentReaders + 1)
	doneWg.Add(concurrentReaders + 1)

	for r := 0; r < concurrentReaders; r++ {
		go func(readerIdx int) {
			defer doneWg.Done()
			rIds := readerIds[readerIdx]
			offset := readerIdx * concurrentReadsPerTask
			buf := make([]byte, 0, 1024)
			var local int64
			readyWg.Done()
			<-startCh
			for i := 0; i < concurrentReadsPerTask; i++ {
				t0 := time.Now()
				out, err := db.GetArticle(rIds[i], buf)
				if err != nil {
					panic(err)
				}
				buf = out
				local += int64(len(out))
				samples[offset+i] = float64(time.Since(t0).Nanoseconds()) / 1e3
			}
			bytesOut.Add(local)
		}(r)
	}

	go func() {
		defer doneWg.Done()
		offset := concurrentReaders * concurrentReadsPerTask
		buf := make([]byte, 0, 1024)
		var local int64
		readyWg.Done()
		<-startCh
		for i := 0; i < concurrentWrites; i++ {
			t0 := time.Now()
			_, out, err := db.InsertArticle(writePayloads[i], buf)
			if err != nil {
				panic(err)
			}
			buf = out
			local += int64(len(out))
			samples[offset+i] = float64(time.Since(t0).Nanoseconds()) / 1e3
		}
		bytesOut.Add(local)
	}()

	readyWg.Wait()
	cpu0 := readCpuMs()
	tAll := time.Now()
	close(startCh)
	doneWg.Wait()
	elapsedMs := float64(time.Since(tAll).Nanoseconds()) / 1e6
	cpuMs := readCpuMs() - cpu0

	return buildMetric("concurrent_rw", totalOps, elapsedMs, samples, cpuMs, bytesOut.Load())
}

func makeArticlePayload(index int, authorId string) []byte {
	topic := topics[index%len(topics)]
	category := fmt.Sprintf("cat-%d", index%categories)
	score := (index * 37) % 1000
	views := index % 50
	published := "true"
	if index%5 == 0 {
		published = "false"
	}
	rating := float64((index%50)+1) / 10.0
	return []byte(fmt.Sprintf(
		`{"title":"Article %d: %s","body":"TerraScale benchmark document %d covering %s across cloud regions with predictable latency.","category":"%s","score":%d,"views":%d,"published":%s,"rating":%.1f,"author_id":"%s"}`,
		index, topic, index, topic, category, score, views, published, rating, authorId))
}

func buildMetric(name string, ops int, totalMs float64, samples []float64, cpuMs float64, bytesOut int64) BenchMetric {
	sort.Float64s(samples)
	if cpuMs < 0 {
		cpuMs = 0
	}
	return BenchMetric{
		Name:      name,
		Ops:       ops,
		TotalMs:   round3(totalMs),
		OpsPerSec: math.Round((float64(ops)/(totalMs/1000.0))*10) / 10,
		P50Us:     round2(percentile(samples, 0.50)),
		P95Us:     round2(percentile(samples, 0.95)),
		P99Us:     round2(percentile(samples, 0.99)),
		CpuMs:     round3(cpuMs),
		BytesOut:  bytesOut,
	}
}

func percentile(sorted []float64, p float64) float64 {
	if len(sorted) == 0 {
		return 0
	}
	idx := int(math.Ceil(p*float64(len(sorted)))) - 1
	if idx < 0 {
		idx = 0
	}
	if idx >= len(sorted) {
		idx = len(sorted) - 1
	}
	return sorted[idx]
}

func round2(v float64) float64 { return math.Round(v*100) / 100 }
func round3(v float64) float64 { return math.Round(v*1000) / 1000 }

func readRusage() (float64, float64, float64) {
	var ru syscall.Rusage
	if err := syscall.Getrusage(syscall.RUSAGE_SELF, &ru); err != nil {
		return 0, 0, 0
	}
	userMs := float64(ru.Utime.Sec)*1000.0 + float64(ru.Utime.Usec)/1000.0
	sysMs := float64(ru.Stime.Sec)*1000.0 + float64(ru.Stime.Usec)/1000.0
	peakRssMb := float64(ru.Maxrss) / 1024.0
	return userMs, sysMs, peakRssMb
}

func readCpuMs() float64 {
	u, s, _ := readRusage()
	return u + s
}
