package main

import (
	"fmt"
	"math"
	"slices"
	"time"
)

var clockBase = time.Now()

func now() float64 {
	return float64(time.Since(clockBase).Nanoseconds()) / 1e6
}

func roundTo(value float64, digits int) float64 {
	f := math.Pow(10, float64(digits))
	return math.Floor(value*f+0.5) / f
}

func percentile(sorted []float64, p float64) float64 {
	if len(sorted) == 0 {
		return 0
	}
	rank := int(math.Ceil(p/100*float64(len(sorted)))) - 1
	rank = min(len(sorted)-1, max(0, rank))
	return sorted[rank]
}

func ptr(v float64) *float64 {
	return &v
}

func latencyResult(name, kind string, samples []float64, totalMs float64, ops int, unit string, extra map[string]any, bytes int64) BenchResult {
	sorted := slices.Clone(samples)
	slices.Sort(sorted)
	if extra == nil {
		extra = map[string]any{}
	}
	r := BenchResult{
		Name:      name,
		Kind:      kind,
		Status:    "ok",
		Ops:       int64(ops),
		TotalMs:   roundTo(totalMs, 3),
		OpsPerSec: roundTo(float64(ops)/(totalMs/1000), 1),
		Unit:      unit,
		Extra:     extra,
	}
	if len(sorted) > 0 {
		r.P50Ms = ptr(roundTo(percentile(sorted, 50), 4))
		r.P95Ms = ptr(roundTo(percentile(sorted, 95), 4))
		r.P99Ms = ptr(roundTo(percentile(sorted, 99), 4))
	}
	if bytes >= 0 {
		r.MbPerSec = ptr(roundTo(float64(bytes)/(1024*1024)/(totalMs/1000), 2))
	}
	return r
}

func failedResult(name, kind string, err error) BenchResult {
	return BenchResult{Name: name, Kind: kind, Status: "failed", Unit: "ops", Extra: map[string]any{}, Error: err.Error()}
}

func check(cond bool, format string, args ...any) {
	if !cond {
		panic(checkFailure{fmt.Errorf(format, args...)})
	}
}

func must[T any](v T, err error) func(string, ...any) T {
	return func(format string, args ...any) T {
		if err != nil {
			panic(checkFailure{fmt.Errorf("%s: %w", fmt.Sprintf(format, args...), err)})
		}
		return v
	}
}

type checkFailure struct {
	err error
}

func capture(fn func()) (err error) {
	defer func() {
		if r := recover(); r != nil {
			if f, ok := r.(checkFailure); ok {
				err = f.err
				return
			}
			err = fmt.Errorf("panic: %v", r)
		}
	}()
	fn()
	return nil
}

func sleepMs(ms int) {
	time.Sleep(time.Duration(ms) * time.Millisecond)
}
