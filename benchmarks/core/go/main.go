package main

import (
	"bufio"
	"encoding/json"
	"fmt"
	"math"
	"os"
	"path/filepath"
	"runtime"
	"sort"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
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
	BytesOut  int64   `json:"bytesOut"`
}

type BenchReport struct {
	Lang          string        `json:"lang"`
	Runtime       string        `json:"runtime"`
	SqliteVersion string        `json:"sqliteVersion"`
	SetupMs       float64       `json:"setupMs"`
	PeakRssKb     int64         `json:"peakRssKb"`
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

	if coldMode {
		db, authors := setupDatabase(engine, "cold")
		id, _, err := db.InsertArticle(makeArticlePayload(0, authors[0]))
		if err != nil {
			panic(err)
		}
		if _, err := db.GetArticle(id); err != nil {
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

	report := BenchReport{
		Lang:          "go",
		Runtime:       runtime.Version(),
		SqliteVersion: sqliteVersion(),
		SetupMs:       round3(setupMs),
		PeakRssKb:     readPeakRssKb(),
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
	ids := make([]string, 0, 120)
	for i := 0; i < 60; i++ {
		id, _, err := db.InsertArticle(makeArticlePayload(i, authors[i%len(authors)]))
		if err != nil {
			panic(err)
		}
		ids = append(ids, id)
	}
	batch := make([][]byte, 60)
	for i := 0; i < 60; i++ {
		batch[i] = makeArticlePayload(60+i, authors[(60+i)%len(authors)])
	}
	bIds, _, err := db.BulkInsertArticles(batch)
	if err != nil {
		panic(err)
	}
	ids = append(ids, bIds...)
	for i := 0; i < 200; i++ {
		if _, err := db.GetArticle(ids[i%len(ids)]); err != nil {
			panic(err)
		}
	}
	for i := 0; i < 40; i++ {
		patch := []byte(fmt.Sprintf(`{"score":%d,"views":%d}`, (i*19)%1000, i+10))
		if _, err := db.UpdateArticlePartial(ids[i%len(ids)], patch); err != nil {
			panic(err)
		}
	}
	for i := 0; i < 80; i++ {
		if _, _, err := db.QueryFilteredSort(fmt.Sprintf("cat-%d", i%categories), 250, 20); err != nil {
			panic(err)
		}
	}
	for i := 0; i < 80; i++ {
		if _, _, err := db.SearchFts(searchTerms[i%len(searchTerms)], 20); err != nil {
			panic(err)
		}
	}
	for i := 0; i < 40; i++ {
		if _, _, err := db.AggregateGroupBy(); err != nil {
			panic(err)
		}
	}
}

func benchInsertSingle(db *DbHandle, authors []string) (BenchMetric, []string) {
	samples := make([]float64, insertSingleCount)
	ids := make([]string, insertSingleCount)
	var bytesOut int64
	tAll := time.Now()
	for i := 0; i < insertSingleCount; i++ {
		payload := makeArticlePayload(i, authors[i%len(authors)])
		t0 := time.Now()
		id, out, err := db.InsertArticle(payload)
		if err != nil {
			panic(err)
		}
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
		ids[i] = id
	}
	return buildMetric("insert_single", insertSingleCount, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut), ids
}

func benchBulkInsert(db *DbHandle, authors []string) (BenchMetric, []string) {
	samples := make([]float64, bulkBatches)
	ids := make([]string, 0, bulkBatches*bulkBatchSize)
	var bytesOut int64
	tAll := time.Now()
	for b := 0; b < bulkBatches; b++ {
		batch := make([][]byte, bulkBatchSize)
		for k := 0; k < bulkBatchSize; k++ {
			idx := insertSingleCount + (b * bulkBatchSize) + k
			batch[k] = makeArticlePayload(idx, authors[idx%len(authors)])
		}
		t0 := time.Now()
		bIds, out, err := db.BulkInsertArticles(batch)
		if err != nil {
			panic(err)
		}
		bytesOut += int64(len(out))
		samples[b] = float64(time.Since(t0).Nanoseconds()) / 1e3
		ids = append(ids, bIds...)
	}
	return buildMetric("bulk_insert_250", bulkBatches*bulkBatchSize, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut), ids
}

func benchGetById(db *DbHandle, ids []string) BenchMetric {
	samples := make([]float64, getByIdCount)
	var bytesOut int64
	tAll := time.Now()
	for i := 0; i < getByIdCount; i++ {
		id := ids[i%len(ids)]
		t0 := time.Now()
		out, err := db.GetArticle(id)
		if err != nil {
			panic(err)
		}
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	return buildMetric("get_by_id", getByIdCount, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut)
}

func benchUpdatePartial(db *DbHandle, ids []string) BenchMetric {
	samples := make([]float64, updatePartialCount)
	var bytesOut int64
	tAll := time.Now()
	for i := 0; i < updatePartialCount; i++ {
		id := ids[i%len(ids)]
		patch := []byte(fmt.Sprintf(`{"score":%d,"views":%d}`, ((i*53)+17)%1000, 100+i))
		t0 := time.Now()
		out, err := db.UpdateArticlePartial(id, patch)
		if err != nil {
			panic(err)
		}
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	return buildMetric("update_partial", updatePartialCount, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut)
}

func benchQueryFilteredSort(db *DbHandle) BenchMetric {
	samples := make([]float64, queryCount)
	var bytesOut int64
	tAll := time.Now()
	for i := 0; i < queryCount; i++ {
		cat := fmt.Sprintf("cat-%d", i%categories)
		t0 := time.Now()
		out, count, err := db.QueryFilteredSort(cat, 250, 20)
		if err != nil || count == 0 {
			panic(fmt.Sprintf("query failed: err=%v count=%d", err, count))
		}
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	return buildMetric("query_filtered_sort", queryCount, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut)
}

func benchSearchFts(db *DbHandle) BenchMetric {
	samples := make([]float64, searchCount)
	var bytesOut int64
	tAll := time.Now()
	for i := 0; i < searchCount; i++ {
		term := searchTerms[i%len(searchTerms)]
		t0 := time.Now()
		out, count, err := db.SearchFts(term, 20)
		if err != nil || count == 0 {
			panic(fmt.Sprintf("search failed: err=%v count=%d", err, count))
		}
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	return buildMetric("search_fts_bm25", searchCount, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut)
}

func benchAggregateGroupBy(db *DbHandle) BenchMetric {
	samples := make([]float64, aggregateCount)
	var bytesOut int64
	tAll := time.Now()
	for i := 0; i < aggregateCount; i++ {
		t0 := time.Now()
		out, count, err := db.AggregateGroupBy()
		if err != nil || count != categories {
			panic(fmt.Sprintf("aggregate failed: err=%v count=%d", err, count))
		}
		bytesOut += int64(len(out))
		samples[i] = float64(time.Since(t0).Nanoseconds()) / 1e3
	}
	return buildMetric("aggregate_groupby", aggregateCount, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut)
}

func benchConcurrentRw(db *DbHandle, authors, ids []string) BenchMetric {
	totalOps := (concurrentReaders * concurrentReadsPerTask) + concurrentWrites
	samples := make([]float64, totalOps)
	var bytesOut atomic.Int64
	var wg sync.WaitGroup
	tAll := time.Now()

	for r := 0; r < concurrentReaders; r++ {
		wg.Add(1)
		go func(readerIdx int) {
			defer wg.Done()
			offset := readerIdx * concurrentReadsPerTask
			var local int64
			for i := 0; i < concurrentReadsPerTask; i++ {
				id := ids[(readerIdx*97+i)%len(ids)]
				t0 := time.Now()
				out, err := db.GetArticle(id)
				if err != nil {
					panic(err)
				}
				local += int64(len(out))
				samples[offset+i] = float64(time.Since(t0).Nanoseconds()) / 1e3
			}
			bytesOut.Add(local)
		}(r)
	}

	wg.Add(1)
	go func() {
		defer wg.Done()
		offset := concurrentReaders * concurrentReadsPerTask
		baseIdx := insertSingleCount + (bulkBatches * bulkBatchSize)
		var local int64
		for i := 0; i < concurrentWrites; i++ {
			payload := makeArticlePayload(baseIdx+i, authors[i%len(authors)])
			t0 := time.Now()
			_, out, err := db.InsertArticle(payload)
			if err != nil {
				panic(err)
			}
			local += int64(len(out))
			samples[offset+i] = float64(time.Since(t0).Nanoseconds()) / 1e3
		}
		bytesOut.Add(local)
	}()

	wg.Wait()
	return buildMetric("concurrent_rw", totalOps, float64(time.Since(tAll).Nanoseconds())/1e6, samples, bytesOut.Load())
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

func buildMetric(name string, ops int, totalMs float64, samples []float64, bytesOut int64) BenchMetric {
	sort.Float64s(samples)
	return BenchMetric{
		Name:      name,
		Ops:       ops,
		TotalMs:   round3(totalMs),
		OpsPerSec: math.Round((float64(ops)/(totalMs/1000.0))*10) / 10,
		P50Us:     round2(percentile(samples, 0.50)),
		P95Us:     round2(percentile(samples, 0.95)),
		P99Us:     round2(percentile(samples, 0.99)),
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

func readPeakRssKb() int64 {
	f, err := os.Open("/proc/self/status")
	if err != nil {
		return 0
	}
	defer f.Close()
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		line := sc.Text()
		if strings.HasPrefix(line, "VmHWM:") {
			fields := strings.Fields(line)
			if len(fields) >= 2 {
				v, err := strconv.ParseInt(fields[1], 10, 64)
				if err == nil {
					return v
				}
			}
		}
	}
	return 0
}
