package main

import (
	"fmt"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

const (
	maxCacheEntries = 256
	maxValueBytes   = 16 << 10
)

type CounterState struct {
	Hits       int64  `json:"hits"`
	Misses     int64  `json:"misses"`
	Calls      int64  `json:"calls"`
	LastReason string `json:"lastReason,omitempty"`
}

var (
	countersCol = ts.CollectionOf[CounterState]("counters")
	cache       = make(map[string]string, maxCacheEntries)
	counters    CounterState
	instanceID  string
	instanceKey string
	router      = buildRouter()
)

func counterDocID() string {
	if instanceKey != "" {
		return "inst-" + instanceKey
	}
	return "inst-default"
}

func buildRouter() *ts.Router {
	r := ts.NewRouter()

	r.Get("/", func(*ts.Request) *ts.Response {
		return ts.Text(200, "Each server has its own temporary cache, and entries can disappear at any time. Store durable data in the database. Instance keys give affinity within a server only.\n\nPUT /item/{key} to cache up to 16 KiB. GET /item/{key} to look it up. GET /stats for local counters.")
	})

	r.Get("/item/{key}", func(req *ts.Request) *ts.Response {
		counters.Calls++
		k := req.PathValue("key")
		v, ok := cache[k]
		if ok {
			counters.Hits++
		} else {
			counters.Misses++
		}
		return ts.JSON(200, map[string]any{
			"key":      k,
			"hit":      ok,
			"value":    v,
			"hits":     counters.Hits,
			"misses":   counters.Misses,
			"calls":    counters.Calls,
			"instance": req.Instance,
		})
	})

	r.Put("/item/{key}", func(req *ts.Request) *ts.Response {
		if len(req.Body) > maxValueBytes {
			return ts.Text(413, "Cache values are limited to 16 KiB")
		}
		counters.Calls++
		k := req.PathValue("key")
		if _, exists := cache[k]; !exists && len(cache) >= maxCacheEntries {
			for oldKey := range cache {
				delete(cache, oldKey)
				break
			}
		}
		cache[k] = string(req.Body)
		return ts.JSON(200, map[string]any{
			"key":       k,
			"cacheSize": len(cache),
			"calls":     counters.Calls,
		})
	})

	r.Get("/stats", func(req *ts.Request) *ts.Response {
		counters.Calls++
		return ts.JSON(200, map[string]any{
			"hits":       counters.Hits,
			"misses":     counters.Misses,
			"calls":      counters.Calls,
			"cacheSize":  len(cache),
			"instanceId": instanceID,
			"instance":   req.Instance,
		})
	})

	return r
}

//go:wasmexport on_start
func onStart() int32 {
	return ts.HandleStart(func(ev *ts.StartEvent) error {
		if ev.Instance != nil {
			instanceID = ev.Instance.ID
			instanceKey = ev.Instance.Key
		}
		doc, err := countersCol.Get(counterDocID(), nil)
		if err != nil && !ts.IsNotFound(err) {
			return err
		}
		if doc != nil {
			counters = doc.Data
		}
		fmt.Println("cache: instance started", instanceID, ev.Version)
		return nil
	})
}

//go:wasmexport handle
func handle() int32 {
	return ts.HandleRequest(router)
}

//go:wasmexport on_stop
func onStop() int32 {
	return ts.HandleStop(func(ev *ts.StopEvent) error {
		counters.LastReason = ev.Reason
		_, err := countersCol.Upsert(counterDocID(), counters, "")
		fmt.Println("cache: instance stopped", instanceID, ev.Reason, counters.Calls)
		return err
	})
}

func main() {}
