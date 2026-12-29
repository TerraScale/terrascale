package terrascale

import (
	"math"
	"strings"
	"sync/atomic"
	"time"
)

const cfCacheStatusHeader = "Cf-Cache-Status"

type ReadDiagnosticEventKind string

const (
	ReadEventBatch           ReadDiagnosticEventKind = "batch"
	ReadEventCoalesce        ReadDiagnosticEventKind = "coalesce"
	ReadEventCacheHit        ReadDiagnosticEventKind = "cache_hit"
	ReadEventCacheRevalidate ReadDiagnosticEventKind = "cache_revalidate"
	ReadEventCacheMiss       ReadDiagnosticEventKind = "cache_miss"
	ReadEventCacheWrite      ReadDiagnosticEventKind = "cache_write"
	ReadEventCacheInvalidate ReadDiagnosticEventKind = "cache_invalidate"
	ReadEventCacheAuthPurge  ReadDiagnosticEventKind = "cache_auth_purge"
	ReadEventCFResponse      ReadDiagnosticEventKind = "cf_response"
)

type ReadDiagnosticEvent struct {
	Kind            ReadDiagnosticEventKind
	Path            string
	Collection      string
	Source          string
	Scope           string
	Reason          string
	Status          string
	Callers         int
	UniqueIDs       int
	Chunks          int
	RequestsAvoided int
	Coalesced       int
	Bytes           int
	Stale           bool
	NotModified     bool
	ConfirmedHit    bool
	Removed         int
}

type ReadDiagnosticsOptions struct {
	CostPerMillionRequestsCents float64
	OnEvent                     func(ReadDiagnosticEvent)
}

type ReadDiagnosticsSnapshot struct {
	StartedAt                      time.Time
	CapturedAt                     time.Time
	LogicalReads                   int64
	ReadRequestsSent               int64
	BatchedReadCalls               int64
	BatchExecutions                int64
	RequestsAvoidedByBatching      int64
	RequestsAvoidedByCoalescing    int64
	CacheHits                      int64
	CacheStaleHits                 int64
	CacheRevalidations             int64
	CacheNotModified               int64
	CacheMisses                    int64
	CacheWrites                    int64
	CacheInvalidations             int64
	CacheAuthPurges                int64
	CFCacheHit                     int64
	CFCacheMiss                    int64
	CFCacheExpired                 int64
	CFCacheStale                   int64
	CFCacheRevalidated             int64
	CFCacheDynamic                 int64
	CFCacheBypass                  int64
	CFCacheOther                   int64
	CFCacheUnavailable             int64
	TotalRequestsAvoidedLocally    int64
	ConfirmedOriginRequestsAvoided int64
	OriginRequestsEstimatedSent    int64
	OriginRequestReductionRatio    float64
	ResponseBytesAvoided           int64
	CostPerMillionRequestsCents    float64
	EstimatedCostSavedCents        float64
}

type readDiagnostics struct {
	rateCents                   float64
	hasRate                     bool
	onEvent                     func(ReadDiagnosticEvent)
	startedAtNano               atomic.Int64
	logicalReads                atomic.Int64
	readRequestsSent            atomic.Int64
	batchedReadCalls            atomic.Int64
	batchExecutions             atomic.Int64
	requestsAvoidedByBatching   atomic.Int64
	requestsAvoidedByCoalescing atomic.Int64
	cacheHits                   atomic.Int64
	cacheStaleHits              atomic.Int64
	cacheRevalidations          atomic.Int64
	cacheNotModified            atomic.Int64
	cacheMisses                 atomic.Int64
	cacheWrites                 atomic.Int64
	cacheInvalidations          atomic.Int64
	cacheAuthPurges             atomic.Int64
	cfHit                       atomic.Int64
	cfMiss                      atomic.Int64
	cfExpired                   atomic.Int64
	cfStale                     atomic.Int64
	cfRevalidated               atomic.Int64
	cfDynamic                   atomic.Int64
	cfBypass                    atomic.Int64
	cfOther                     atomic.Int64
	cfUnavailable               atomic.Int64
	responseBytesAvoided        atomic.Int64
}

func newReadDiagnostics(opts ReadDiagnosticsOptions) *readDiagnostics {
	d := &readDiagnostics{
		onEvent: opts.OnEvent,
	}
	if opts.CostPerMillionRequestsCents > 0 && !math.IsNaN(opts.CostPerMillionRequestsCents) && !math.IsInf(opts.CostPerMillionRequestsCents, 0) {
		d.rateCents = opts.CostPerMillionRequestsCents
		d.hasRate = true
	}
	d.startedAtNano.Store(time.Now().UnixNano())
	return d
}

func parseCFCacheStatus(raw string) string {
	trimmed := strings.ToUpper(strings.TrimSpace(raw))
	if trimmed == "" {
		return ""
	}
	switch trimmed {
	case "HIT", "MISS", "EXPIRED", "STALE", "REVALIDATED", "DYNAMIC", "BYPASS":
		return trimmed
	default:
		return "OTHER"
	}
}

func (d *readDiagnostics) recordLogicalRead(count int64) {
	if d == nil || count <= 0 {
		return
	}
	d.logicalReads.Add(count)
}

func (d *readDiagnostics) recordReadRequestSent() {
	if d == nil {
		return
	}
	d.readRequestsSent.Add(1)
}

func (d *readDiagnostics) recordBatch(collection string, callers, uniqueIDs, chunks int) {
	if d == nil {
		return
	}
	coalesced := callers - uniqueIDs
	if coalesced < 0 {
		coalesced = 0
	}
	requestsAvoided := uniqueIDs - chunks
	if requestsAvoided < 0 {
		requestsAvoided = 0
	}
	d.batchedReadCalls.Add(int64(uniqueIDs))
	d.batchExecutions.Add(int64(chunks))
	d.requestsAvoidedByBatching.Add(int64(requestsAvoided))
	if coalesced > 0 {
		d.requestsAvoidedByCoalescing.Add(int64(coalesced))
	}
	d.emit(ReadDiagnosticEvent{
		Kind:            ReadEventBatch,
		Collection:      collection,
		Callers:         callers,
		UniqueIDs:       uniqueIDs,
		Chunks:          chunks,
		RequestsAvoided: requestsAvoided,
		Coalesced:       coalesced,
	})
}

func (d *readDiagnostics) recordCoalesced(source, path string, count int) {
	if d == nil || count <= 0 {
		return
	}
	d.requestsAvoidedByCoalescing.Add(int64(count))
	d.emit(ReadDiagnosticEvent{
		Kind:            ReadEventCoalesce,
		Source:          source,
		Path:            path,
		RequestsAvoided: count,
	})
}

func (d *readDiagnostics) recordCacheHit(path string, stale bool, bytesSaved int) {
	if d == nil {
		return
	}
	d.cacheHits.Add(1)
	if stale {
		d.cacheStaleHits.Add(1)
	}
	if bytesSaved > 0 {
		d.responseBytesAvoided.Add(int64(bytesSaved))
	}
	d.emit(ReadDiagnosticEvent{
		Kind:  ReadEventCacheHit,
		Path:  path,
		Stale: stale,
		Bytes: bytesSaved,
	})
}

func (d *readDiagnostics) recordCacheRevalidation(path string, notModified bool, bytesSaved int) {
	if d == nil {
		return
	}
	d.cacheRevalidations.Add(1)
	saved := 0
	if notModified {
		d.cacheNotModified.Add(1)
		if bytesSaved > 0 {
			saved = bytesSaved
			d.responseBytesAvoided.Add(int64(bytesSaved))
		}
	}
	d.emit(ReadDiagnosticEvent{
		Kind:        ReadEventCacheRevalidate,
		Path:        path,
		NotModified: notModified,
		Bytes:       saved,
	})
}

func (d *readDiagnostics) recordCacheMiss(path string) {
	if d == nil {
		return
	}
	d.cacheMisses.Add(1)
	d.emit(ReadDiagnosticEvent{
		Kind: ReadEventCacheMiss,
		Path: path,
	})
}

func (d *readDiagnostics) recordCacheWrite(path string, sizeBytes int) {
	if d == nil {
		return
	}
	d.cacheWrites.Add(1)
	d.emit(ReadDiagnosticEvent{
		Kind:  ReadEventCacheWrite,
		Path:  path,
		Bytes: sizeBytes,
	})
}

func (d *readDiagnostics) recordCacheInvalidation(scope string, removed int) {
	if d == nil {
		return
	}
	d.cacheInvalidations.Add(1)
	d.emit(ReadDiagnosticEvent{
		Kind:    ReadEventCacheInvalidate,
		Scope:   scope,
		Removed: removed,
	})
}

func (d *readDiagnostics) recordCacheAuthPurge(reason string, removed int) {
	if d == nil {
		return
	}
	d.cacheAuthPurges.Add(1)
	d.emit(ReadDiagnosticEvent{
		Kind:    ReadEventCacheAuthPurge,
		Reason:  reason,
		Removed: removed,
	})
}

func (d *readDiagnostics) recordCFStatus(header string) {
	d.recordCFResponse("", header)
}

func (d *readDiagnostics) recordCFResponse(path, header string) {
	if d == nil {
		return
	}
	status := parseCFCacheStatus(header)
	confirmedHit := false
	switch status {
	case "":
		d.cfUnavailable.Add(1)
	case "HIT":
		d.cfHit.Add(1)
		confirmedHit = true
	case "MISS":
		d.cfMiss.Add(1)
	case "EXPIRED":
		d.cfExpired.Add(1)
	case "STALE":
		d.cfStale.Add(1)
	case "REVALIDATED":
		d.cfRevalidated.Add(1)
	case "DYNAMIC":
		d.cfDynamic.Add(1)
	case "BYPASS":
		d.cfBypass.Add(1)
	default:
		d.cfOther.Add(1)
	}
	d.emit(ReadDiagnosticEvent{
		Kind:         ReadEventCFResponse,
		Path:         path,
		Status:       status,
		ConfirmedHit: confirmedHit,
	})
}

func (d *readDiagnostics) emit(event ReadDiagnosticEvent) {
	if d == nil || d.onEvent == nil {
		return
	}
	defer func() {
		_ = recover()
	}()
	d.onEvent(event)
}

func (d *readDiagnostics) snapshot() ReadDiagnosticsSnapshot {
	if d == nil {
		return ReadDiagnosticsSnapshot{}
	}
	logicalReads := d.logicalReads.Load()
	readRequestsSent := d.readRequestsSent.Load()
	avoidedBatch := d.requestsAvoidedByBatching.Load()
	avoidedCoalesce := d.requestsAvoidedByCoalescing.Load()
	cacheHits := d.cacheHits.Load()
	cfHit := d.cfHit.Load()
	totalLocal := avoidedBatch + avoidedCoalesce + cacheHits
	confirmedOrigin := totalLocal + cfHit
	originSent := readRequestsSent - cfHit
	if originSent < 0 {
		originSent = 0
	}
	denom := logicalReads
	if denom <= 0 {
		denom = totalLocal + readRequestsSent
	}
	ratio := 0.0
	if denom > 0 {
		ratio = float64(confirmedOrigin) / float64(denom)
		if ratio > 1 {
			ratio = 1
		}
	}
	costSaved := 0.0
	if d.hasRate {
		costSaved = (float64(confirmedOrigin) * d.rateCents) / 1_000_000
	}
	return ReadDiagnosticsSnapshot{
		StartedAt:                      time.Unix(0, d.startedAtNano.Load()),
		CapturedAt:                     time.Now(),
		LogicalReads:                   logicalReads,
		ReadRequestsSent:               readRequestsSent,
		BatchedReadCalls:               d.batchedReadCalls.Load(),
		BatchExecutions:                d.batchExecutions.Load(),
		RequestsAvoidedByBatching:      avoidedBatch,
		RequestsAvoidedByCoalescing:    avoidedCoalesce,
		CacheHits:                      cacheHits,
		CacheStaleHits:                 d.cacheStaleHits.Load(),
		CacheRevalidations:             d.cacheRevalidations.Load(),
		CacheNotModified:               d.cacheNotModified.Load(),
		CacheMisses:                    d.cacheMisses.Load(),
		CacheWrites:                    d.cacheWrites.Load(),
		CacheInvalidations:             d.cacheInvalidations.Load(),
		CacheAuthPurges:                d.cacheAuthPurges.Load(),
		CFCacheHit:                     cfHit,
		CFCacheMiss:                    d.cfMiss.Load(),
		CFCacheExpired:                 d.cfExpired.Load(),
		CFCacheStale:                   d.cfStale.Load(),
		CFCacheRevalidated:             d.cfRevalidated.Load(),
		CFCacheDynamic:                 d.cfDynamic.Load(),
		CFCacheBypass:                  d.cfBypass.Load(),
		CFCacheOther:                   d.cfOther.Load(),
		CFCacheUnavailable:             d.cfUnavailable.Load(),
		TotalRequestsAvoidedLocally:    totalLocal,
		ConfirmedOriginRequestsAvoided: confirmedOrigin,
		OriginRequestsEstimatedSent:    originSent,
		OriginRequestReductionRatio:    ratio,
		ResponseBytesAvoided:           d.responseBytesAvoided.Load(),
		CostPerMillionRequestsCents:    d.rateCents,
		EstimatedCostSavedCents:        costSaved,
	}
}

func (d *readDiagnostics) reset() {
	if d == nil {
		return
	}
	d.startedAtNano.Store(time.Now().UnixNano())
	d.logicalReads.Store(0)
	d.readRequestsSent.Store(0)
	d.batchedReadCalls.Store(0)
	d.batchExecutions.Store(0)
	d.requestsAvoidedByBatching.Store(0)
	d.requestsAvoidedByCoalescing.Store(0)
	d.cacheHits.Store(0)
	d.cacheStaleHits.Store(0)
	d.cacheRevalidations.Store(0)
	d.cacheNotModified.Store(0)
	d.cacheMisses.Store(0)
	d.cacheWrites.Store(0)
	d.cacheInvalidations.Store(0)
	d.cacheAuthPurges.Store(0)
	d.cfHit.Store(0)
	d.cfMiss.Store(0)
	d.cfExpired.Store(0)
	d.cfStale.Store(0)
	d.cfRevalidated.Store(0)
	d.cfDynamic.Store(0)
	d.cfBypass.Store(0)
	d.cfOther.Store(0)
	d.cfUnavailable.Store(0)
	d.responseBytesAvoided.Store(0)
}
