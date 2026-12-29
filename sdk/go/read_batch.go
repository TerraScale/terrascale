package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"slices"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	defaultReadBatchWindow   = time.Duration(0)
	defaultReadBatchMaxSize  = 100
	maxReadBatchSize         = 500
	defaultReadBatchURLLimit = 2048
)

type ReadBatchingOptions struct {
	Enabled      *bool
	Window       time.Duration
	MaxBatchSize int
	URLLimit     int
}

type readBatchKey struct {
	collection string
	includeKey string
	selectKey  string
	bookmark   string
}

type readBatchFetchFunc func(ctx context.Context, ids []string) (map[string]json.RawMessage, error)

type readBatchResult struct {
	data json.RawMessage
	err  error
}

type batchCaller struct {
	id      string
	ctx     context.Context
	ch      chan readBatchResult
	settled atomic.Bool
}

type batchBucket struct {
	key       readBatchKey
	fetch     readBatchFetchFunc
	callers   []*batchCaller
	uniqueIDs map[string]struct{}
	timer     *time.Timer
	scheduled bool
	flushed   bool
}

type readBatcher struct {
	window       time.Duration
	maxBatchSize int
	urlLimit     int
	diag         *readDiagnostics
	mu           sync.Mutex
	buckets      map[readBatchKey]*batchBucket
}

func newReadBatcher(opts *ReadBatchingOptions, diag *readDiagnostics) *readBatcher {
	if opts != nil && opts.Enabled != nil && !*opts.Enabled {
		return nil
	}
	window := defaultReadBatchWindow
	maxSize := defaultReadBatchMaxSize
	urlLimit := defaultReadBatchURLLimit
	if opts != nil {
		if opts.Window > 0 {
			window = opts.Window
		}
		if opts.MaxBatchSize > 0 {
			maxSize = opts.MaxBatchSize
			if maxSize < 2 {
				maxSize = 2
			}
			if maxSize > maxReadBatchSize {
				maxSize = maxReadBatchSize
			}
		}
		if opts.URLLimit > 0 {
			urlLimit = opts.URLLimit
		}
	}
	return &readBatcher{
		window:       window,
		maxBatchSize: maxSize,
		urlLimit:     urlLimit,
		diag:         diag,
		buckets:      make(map[readBatchKey]*batchBucket),
	}
}

func (b *readBatcher) get(ctx context.Context, key readBatchKey, id string, fetch readBatchFetchFunc) (json.RawMessage, error) {
	if ctx == nil {
		ctx = context.Background()
	}
	if err := ctx.Err(); err != nil {
		return nil, contextError(ctx, err)
	}
	if fetch == nil {
		return nil, validationError("read batch fetch function is required.")
	}
	if b == nil {
		docs, err := fetch(ctx, []string{id})
		if err != nil {
			return nil, err
		}
		raw, ok := docs[id]
		if !ok {
			return nil, batchDocumentNotFoundError(key.collection, id)
		}
		return bytes.Clone(raw), nil
	}

	caller := &batchCaller{
		id:  id,
		ctx: ctx,
		ch:  make(chan readBatchResult, 1),
	}

	b.mu.Lock()
	bucket := b.buckets[key]
	if bucket == nil {
		bucket = &batchBucket{
			key:       key,
			fetch:     fetch,
			uniqueIDs: make(map[string]struct{}),
		}
		b.buckets[key] = bucket
	}
	bucket.callers = append(bucket.callers, caller)
	bucket.uniqueIDs[id] = struct{}{}
	flushNow := len(bucket.uniqueIDs) >= b.maxBatchSize
	if !flushNow && !bucket.scheduled {
		bucket.scheduled = true
		target := bucket
		bucket.timer = time.AfterFunc(b.window, func() {
			b.flushBucket(target)
		})
	}
	b.mu.Unlock()

	if flushNow {
		b.flushBucket(bucket)
	}

	select {
	case res := <-caller.ch:
		return res.data, res.err
	case <-ctx.Done():
		if caller.settled.CompareAndSwap(false, true) {
			b.pruneBucket(bucket)
		}
		return nil, contextError(ctx, ctx.Err())
	}
}

func (b *readBatcher) flush() {
	if b == nil {
		return
	}
	b.mu.Lock()
	if len(b.buckets) == 0 {
		b.mu.Unlock()
		return
	}
	pending := make([]*batchBucket, 0, len(b.buckets))
	for _, bucket := range b.buckets {
		pending = append(pending, bucket)
	}
	b.mu.Unlock()

	for _, bucket := range pending {
		b.flushBucket(bucket)
	}
}

func (b *readBatcher) pruneBucket(bucket *batchBucket) {
	b.mu.Lock()
	defer b.mu.Unlock()
	if bucket.flushed {
		return
	}
	for _, caller := range bucket.callers {
		if !caller.settled.Load() {
			return
		}
	}
	bucket.flushed = true
	if bucket.timer != nil {
		bucket.timer.Stop()
		bucket.timer = nil
	}
	if b.buckets[bucket.key] == bucket {
		delete(b.buckets, bucket.key)
	}
}

func (b *readBatcher) flushBucket(bucket *batchBucket) {
	b.mu.Lock()
	if bucket.flushed {
		b.mu.Unlock()
		return
	}
	bucket.flushed = true
	if bucket.timer != nil {
		bucket.timer.Stop()
		bucket.timer = nil
	}
	if b.buckets[bucket.key] == bucket {
		delete(b.buckets, bucket.key)
	}
	callers := bucket.callers
	b.mu.Unlock()

	byID := make(map[string][]*batchCaller)
	activeCount := 0
	for _, caller := range callers {
		if caller.settled.Load() {
			continue
		}
		if err := caller.ctx.Err(); err != nil {
			settleBatchCaller(caller, readBatchResult{err: contextError(caller.ctx, err)})
			continue
		}
		activeCount++
		byID[caller.id] = append(byID[caller.id], caller)
	}
	if activeCount == 0 {
		return
	}
	if b.diag != nil {
		b.diag.recordLogicalRead(int64(activeCount))
	}

	if len(byID) == 1 {
		for id, group := range byID {
			if len(group) > 1 && b.diag != nil {
				b.diag.recordCoalesced("batch", bucket.key.collection, len(group)-1)
			}
			go b.dispatchChunk(bucket, []string{id}, group)
		}
		return
	}

	sortedIDs := make([]string, 0, len(byID))
	for id := range byID {
		sortedIDs = append(sortedIDs, id)
	}
	slices.Sort(sortedIDs)
	chunks := chunkIDsForBatch(sortedIDs, bucket.key.includeKey, bucket.key.selectKey, b.maxBatchSize, b.urlLimit)
	if b.diag != nil {
		b.diag.recordBatch(bucket.key.collection, activeCount, len(sortedIDs), len(chunks))
	}
	for _, chunkIDs := range chunks {
		chunkCallers := make([]*batchCaller, 0, len(chunkIDs))
		for _, id := range chunkIDs {
			chunkCallers = append(chunkCallers, byID[id]...)
		}
		go b.dispatchChunk(bucket, chunkIDs, chunkCallers)
	}
}

func (b *readBatcher) dispatchChunk(bucket *batchBucket, chunkIDs []string, callers []*batchCaller) {
	chunkCtx, cancel := context.WithCancel(context.Background())
	defer cancel()

	var remaining atomic.Int32
	remaining.Store(int32(len(callers)))
	stops := make([]func() bool, 0, len(callers))
	for _, caller := range callers {
		c := caller
		stop := context.AfterFunc(c.ctx, func() {
			if remaining.Add(-1) == 0 {
				cancel()
			}
		})
		stops = append(stops, stop)
	}
	defer func() {
		for _, stop := range stops {
			stop()
		}
	}()

	if chunkCtx.Err() != nil {
		for _, caller := range callers {
			if err := caller.ctx.Err(); err != nil {
				settleBatchCaller(caller, readBatchResult{err: contextError(caller.ctx, err)})
			}
		}
		return
	}

	var (
		docs map[string]json.RawMessage
		err  error
	)
	func() {
		defer func() {
			if rec := recover(); rec != nil {
				err = NewSdkError(KindInvalid, CodeCallbackPanicked, fmt.Sprintf("read batch fetch callback panicked: %v", rec), 0, nil)
			}
		}()
		docs, err = bucket.fetch(chunkCtx, slices.Clone(chunkIDs))
	}()

	if err != nil {
		for _, caller := range callers {
			settleBatchCaller(caller, readBatchResult{err: err})
		}
		return
	}
	for _, caller := range callers {
		if caller.settled.Load() {
			continue
		}
		raw, ok := docs[caller.id]
		if !ok {
			settleBatchCaller(caller, readBatchResult{err: batchDocumentNotFoundError(bucket.key.collection, caller.id)})
			continue
		}
		settleBatchCaller(caller, readBatchResult{data: bytes.Clone(raw)})
	}
}

func settleBatchCaller(caller *batchCaller, res readBatchResult) {
	if caller.settled.CompareAndSwap(false, true) {
		caller.ch <- res
	}
}

func batchDocumentNotFoundError(collection, id string) *SdkError {
	return NewSdkError(KindHTTP, CodeDocumentNotFound, "Document '"+id+"' not found in '"+collection+"'.", http.StatusNotFound, nil)
}

func fitsBatchChunk(ids []string, includeKey, selectKey string, urlLimit int) bool {
	if len(ids) == 0 {
		return true
	}
	var where strings.Builder
	where.Grow(32 + len(ids)*20)
	where.WriteString(`{"field":"id","op":"In","value":[`)
	for i, id := range ids {
		if i > 0 {
			where.WriteByte(',')
		}
		quoted, err := json.Marshal(id)
		if err != nil {
			return false
		}
		where.Write(quoted)
	}
	where.WriteString(`]}`)
	q := &queryParams{pairs: make([]string, 0, 10)}
	q.add("include", includeKey)
	q.pairs = append(q.pairs, "includeTotal", "false")
	q.pairs = append(q.pairs, "limit", strconv.Itoa(len(ids)))
	q.add("select", selectKey)
	q.pairs = append(q.pairs, "where", where.String())
	return queryEncodedLen(q) <= urlLimit
}

func chunkIDsForBatch(sortedIDs []string, includeKey, selectKey string, maxBatchSize, urlLimit int) [][]string {
	limit := maxBatchSize
	if limit > maxReadBatchSize {
		limit = maxReadBatchSize
	}
	if limit < 1 {
		limit = 1
	}
	if len(sortedIDs) <= limit && fitsBatchChunk(sortedIDs, includeKey, selectKey, urlLimit) {
		return [][]string{slices.Clone(sortedIDs)}
	}
	var chunks [][]string
	cursor := 0
	for cursor < len(sortedIDs) {
		maxEnd := cursor + limit
		if maxEnd > len(sortedIDs) {
			maxEnd = len(sortedIDs)
		}
		if maxEnd-cursor <= 1 {
			chunks = append(chunks, slices.Clone(sortedIDs[cursor:maxEnd]))
			cursor = maxEnd
			continue
		}
		if fitsBatchChunk(sortedIDs[cursor:maxEnd], includeKey, selectKey, urlLimit) {
			chunks = append(chunks, slices.Clone(sortedIDs[cursor:maxEnd]))
			cursor = maxEnd
			continue
		}
		if !fitsBatchChunk(sortedIDs[cursor:cursor+2], includeKey, selectKey, urlLimit) {
			chunks = append(chunks, slices.Clone(sortedIDs[cursor:cursor+1]))
			cursor++
			continue
		}
		low := 2
		high := maxEnd - cursor
		for low < high {
			mid := (low + high + 1) >> 1
			if fitsBatchChunk(sortedIDs[cursor:cursor+mid], includeKey, selectKey, urlLimit) {
				low = mid
			} else {
				high = mid - 1
			}
		}
		chunks = append(chunks, slices.Clone(sortedIDs[cursor:cursor+low]))
		cursor += low
	}
	return chunks
}
