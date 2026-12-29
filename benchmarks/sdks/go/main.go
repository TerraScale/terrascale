package main

import (
	"encoding/json"
	"fmt"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"time"
)

type Workload struct {
	Categories int `json:"categories"`
	Real       struct {
		CrudSeqInsert struct {
			Count int `json:"count"`
		} `json:"crud_seq_insert"`
		CrudSeqGet struct {
			Count int `json:"count"`
		} `json:"crud_seq_get"`
		CrudSeqUpdate struct {
			Count int `json:"count"`
		} `json:"crud_seq_update"`
		CrudConcurrent struct {
			Workers int `json:"workers"`
			Total   int `json:"total"`
		} `json:"crud_concurrent_32"`
		BulkInsert struct {
			Batches   int `json:"batches"`
			BatchSize int `json:"batchSize"`
		} `json:"bulk_insert_250"`
		QueryFilteredSort struct {
			Count int `json:"count"`
			Limit int `json:"limit"`
		} `json:"query_filtered_sort"`
		CursorStream struct {
			Docs  int `json:"docs"`
			Limit int `json:"limit"`
		} `json:"cursor_stream_1000"`
		LiveDelivery struct {
			Inserts   int `json:"inserts"`
			Updates   int `json:"updates"`
			TimeoutMs int `json:"timeoutMs"`
		} `json:"live_e2e_delivery"`
	} `json:"real"`
	Micro struct {
		SseParse struct {
			Frames     int `json:"frames"`
			ChunkBytes int `json:"chunkBytes"`
		} `json:"micro_sse_parse"`
		LivePatch struct {
			Deltas int `json:"deltas"`
			Rows   int `json:"rows"`
		} `json:"micro_live_patch"`
		AggregateDiff struct {
			Frames int `json:"frames"`
			Rows   int `json:"rows"`
		} `json:"micro_aggregate_diff"`
		BookmarkObserve struct {
			Count    int `json:"count"`
			Distinct int `json:"distinct"`
		} `json:"micro_bookmark_observe"`
		QueryBuild struct {
			Count int `json:"count"`
		} `json:"micro_query_build"`
	} `json:"micro"`
}

type Manifest struct {
	Sse struct {
		File       string `json:"file"`
		Bytes      int    `json:"bytes"`
		Frames     int    `json:"frames"`
		Collection string `json:"collection"`
	} `json:"sse"`
	Live struct {
		File       string `json:"file"`
		Bytes      int    `json:"bytes"`
		Deltas     int    `json:"deltas"`
		Rows       int    `json:"rows"`
		Query      string `json:"query"`
		Collection string `json:"collection"`
		FinalRows  int    `json:"finalRows"`
	} `json:"live"`
	Aggregate struct {
		File       string `json:"file"`
		Bytes      int    `json:"bytes"`
		Frames     int    `json:"frames"`
		Rows       int    `json:"rows"`
		Query      string `json:"query"`
		Collection string `json:"collection"`
	} `json:"aggregate"`
	Bookmarks struct {
		File     string `json:"file"`
		Distinct int    `json:"distinct"`
	} `json:"bookmarks"`
}

type Env struct {
	URL        string
	APIKey     string
	UserToken  string
	ProjectID  string
	Database   string
	Collection string
	Fixtures   string
	Workload   Workload
	SDK        string
	Only       map[string]bool
}

func (e *Env) Wants(name string) bool {
	return e.Only == nil || e.Only[name]
}

type BenchResult struct {
	Name      string         `json:"name"`
	Kind      string         `json:"kind"`
	Status    string         `json:"status"`
	Ops       int64          `json:"ops"`
	TotalMs   float64        `json:"totalMs"`
	OpsPerSec float64        `json:"opsPerSec"`
	Unit      string         `json:"unit"`
	P50Ms     *float64       `json:"p50Ms"`
	P95Ms     *float64       `json:"p95Ms"`
	P99Ms     *float64       `json:"p99Ms"`
	MbPerSec  *float64       `json:"mbPerSec"`
	Extra     map[string]any `json:"extra"`
	Error     string         `json:"error,omitempty"`
}

type E2eStep struct {
	Name   string  `json:"name"`
	Ok     bool    `json:"ok"`
	Ms     float64 `json:"ms"`
	Detail string  `json:"detail,omitempty"`
}

type E2eSummary struct {
	Passed int       `json:"passed"`
	Failed int       `json:"failed"`
	Steps  []E2eStep `json:"steps"`
}

type RuntimeInfo struct {
	Name     string `json:"name"`
	Version  string `json:"version"`
	Platform string `json:"platform"`
	Arch     string `json:"arch"`
}

type Report struct {
	SDK        string        `json:"sdk"`
	Suite      string        `json:"suite"`
	Runtime    RuntimeInfo   `json:"runtime"`
	StartedAt  string        `json:"startedAt"`
	FinishedAt string        `json:"finishedAt"`
	Benchmarks []BenchResult `json:"benchmarks"`
	E2E        *E2eSummary   `json:"e2e"`
}

func required(name string) string {
	value := os.Getenv(name)
	if value == "" {
		fatal(fmt.Errorf("missing environment variable %s", name))
	}
	return value
}

func fatal(err error) {
	fmt.Fprintln(os.Stderr, err)
	os.Exit(2)
}

func readEnv() *Env {
	raw, err := os.ReadFile(required("TS_BENCH_WORKLOAD"))
	if err != nil {
		fatal(err)
	}
	env := &Env{
		URL:        required("TS_URL"),
		APIKey:     required("TS_KEY"),
		UserToken:  os.Getenv("TS_USER_TOKEN"),
		ProjectID:  required("TS_PROJECT"),
		Database:   required("TS_DB"),
		Collection: required("TS_COLLECTION"),
		Fixtures:   required("TS_BENCH_FIXTURES"),
		SDK:        os.Getenv("TS_BENCH_SDK"),
	}
	if env.SDK == "" {
		env.SDK = "go"
	}
	if err := json.Unmarshal(raw, &env.Workload); err != nil {
		fatal(err)
	}
	if only := os.Getenv("TS_BENCH_ONLY"); only != "" {
		env.Only = map[string]bool{}
		for _, name := range strings.Split(only, ",") {
			env.Only[strings.TrimSpace(name)] = true
		}
	}
	return env
}

func readManifest(dir string) (*Manifest, error) {
	raw, err := os.ReadFile(filepath.Join(dir, "manifest.json"))
	if err != nil {
		return nil, err
	}
	m := &Manifest{}
	return m, json.Unmarshal(raw, m)
}

func isoNow() string {
	return time.Now().UTC().Format("2006-01-02T15:04:05.000Z")
}

func logf(format string, args ...any) {
	fmt.Fprintf(os.Stderr, format+"\n", args...)
}

func emit(report *Report) {
	encoded, err := json.Marshal(report)
	if err != nil {
		fatal(err)
	}
	fmt.Fprintf(os.Stdout, "@@RESULT %s\n", encoded)
}

func main() {
	if len(os.Args) < 2 || (os.Args[1] != "bench" && os.Args[1] != "e2e" && os.Args[1] != "queue") {
		fatal(fmt.Errorf("usage: terrascale-go-bench bench|e2e|queue"))
	}
	if os.Args[1] == "queue" {
		runQueueBenchMain()
		return
	}
	env := readEnv()
	report := &Report{
		SDK:        env.SDK,
		Runtime:    RuntimeInfo{Name: "go", Version: strings.TrimPrefix(runtime.Version(), "go"), Platform: runtime.GOOS, Arch: runtime.GOARCH},
		StartedAt:  isoNow(),
		Benchmarks: []BenchResult{},
	}
	failed := false
	if os.Args[1] == "e2e" {
		report.Suite = "e2e"
		logf("[%s] go SDK real-server E2E -> %s", env.SDK, env.URL)
		steps := runE2e(env)
		summary := &E2eSummary{Steps: steps}
		for _, s := range steps {
			if s.Ok {
				summary.Passed++
			} else {
				summary.Failed++
			}
		}
		report.E2E = summary
		failed = summary.Failed > 0
	} else {
		report.Suite = "bench"
		logf("[%s] %s -> %s collection %s", env.SDK, runtime.Version(), env.URL, env.Collection)
		report.Benchmarks = append(report.Benchmarks, runReal(env)...)
		report.Benchmarks = append(report.Benchmarks, runMicro(env)...)
		for _, b := range report.Benchmarks {
			if b.Status == "failed" {
				failed = true
			}
		}
	}
	report.FinishedAt = isoNow()
	emit(report)
	if failed {
		os.Exit(1)
	}
}
