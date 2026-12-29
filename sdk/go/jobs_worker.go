package terrascale

import (
	"context"
	"encoding/json"
	"fmt"
	"math"
	"slices"
	"strconv"
	"sync"
	"sync/atomic"
	"time"
)

type JobContext struct {
	ID           string
	Name         string
	Attempt      int
	MaxAttempts  int
	ScheduledAt  time.Time
	Runs         int
	Interval     time.Duration
	WorkerID     string
	leaseUntilFn func() int64
}

func (c *JobContext) LeaseUntil() time.Time {
	if c.leaseUntilFn == nil {
		return time.Time{}
	}
	return time.UnixMilli(c.leaseUntilFn()).UTC()
}

type JobHandler func(ctx context.Context, payload json.RawMessage, job *JobContext) error

type JobHandlers map[string]JobHandler

func TypedJobHandler[T any](fn func(ctx context.Context, payload T, job *JobContext) error) JobHandler {
	return func(ctx context.Context, payload json.RawMessage, job *JobContext) error {
		if fn == nil {
			return jobsInvalidOptionsError("Job handler function must not be nil.")
		}
		raw := payload
		if len(raw) == 0 {
			raw = json.RawMessage("null")
		}
		var value T
		if err := json.Unmarshal(raw, &value); err != nil {
			return fmt.Errorf("invalid job payload: %w", err)
		}
		return fn(ctx, value, job)
	}
}

type JobWorkerEventKind string

const (
	JobEventClaimed         JobWorkerEventKind = "claimed"
	JobEventFinished        JobWorkerEventKind = "finished"
	JobEventHeartbeatFailed JobWorkerEventKind = "heartbeat_failed"
	JobEventPollFailed      JobWorkerEventKind = "poll_failed"
)

type JobWorkerEvent struct {
	Kind      JobWorkerEventKind
	ID        string
	Name      string
	Attempt   int
	Recovered bool
	Result    *JobRunResult
	Err       error
}

type JobWorkerOptions struct {
	WorkerID    string
	Lease       time.Duration
	Concurrency int
	Poll        time.Duration
	Now         func() time.Time
	OnEvent     func(JobWorkerEvent)
}

type JobRunResult struct {
	ID        string
	Name      string
	Attempt   int
	Outcome   JobRunOutcome
	Error     string
	NextRunAt *time.Time
}

type JobRunReport struct {
	Now       time.Time
	Scanned   int
	Claimed   int
	Recovered int
	Contended int
	Results   []JobRunResult
}

type JobRunSummary struct {
	Iterations int
	Claimed    int
	Results    int
}

type JobWorker struct {
	WorkerID    string
	Lease       time.Duration
	Concurrency int
	Poll        time.Duration
	queue       *JobQueue
	handlers    map[string]JobHandler
	names       []string
	clock       func() time.Time
	onEvent     func(JobWorkerEvent)
	problem     string
	running     atomic.Bool
}

type jobClaim struct {
	parsed       *parsedJob
	token        string
	version      string
	leaseUntilMs int64
	offsetMs     int64
}

type jobScan struct {
	scanned   int
	recovered int
	contended int
	claims    []jobClaim
	settled   []JobRunResult
}

func newJobWorker(queue *JobQueue, handlers JobHandlers, opts *JobWorkerOptions) *JobWorker {
	workerID := "worker-" + newQueueLeaseID()[:12]
	lease := DefaultJobLease
	concurrency := DefaultJobConcurrency
	poll := DefaultJobPoll
	clock := queue.Now
	var onEvent func(JobWorkerEvent)
	if opts != nil {
		if opts.WorkerID != "" {
			workerID = opts.WorkerID
		}
		if opts.Lease != 0 {
			lease = opts.Lease
		}
		if opts.Concurrency != 0 {
			concurrency = opts.Concurrency
		}
		if opts.Poll != 0 {
			poll = opts.Poll
		}
		if opts.Now != nil {
			clock = opts.Now
		}
		onEvent = opts.OnEvent
	}
	copied := make(map[string]JobHandler, len(handlers))
	names := make([]string, 0, len(handlers))
	for name, h := range handlers {
		if h != nil {
			copied[name] = h
			names = append(names, name)
		}
	}
	slices.Sort(names)
	problem := ""
	switch {
	case !isValidWorkerID(workerID):
		problem = "workerId must match ^[A-Za-z0-9_.:-]{1,128}$."
	case lease < MinJobLease || lease > MaxJobLease:
		problem = "lease must be between " + strconv.FormatInt(MinJobLease.Milliseconds(), 10) + "ms and " + strconv.FormatInt(MaxJobLease.Milliseconds(), 10) + "ms."
	case concurrency < 1 || concurrency > MaxJobConcurrency:
		problem = "concurrency must be an integer from 1 to " + strconv.Itoa(MaxJobConcurrency) + "."
	case poll < MinJobPoll || poll > MaxJobPoll:
		problem = "poll must be between " + strconv.FormatInt(MinJobPoll.Milliseconds(), 10) + "ms and " + strconv.FormatInt(MaxJobPoll.Milliseconds(), 10) + "ms."
	case len(copied) == 0:
		problem = "Register at least one job handler."
	}
	return &JobWorker{
		WorkerID:    workerID,
		Lease:       lease,
		Concurrency: concurrency,
		Poll:        poll,
		queue:       queue,
		handlers:    copied,
		names:       names,
		clock:       clock,
		onEvent:     onEvent,
		problem:     problem,
	}
}

func (w *JobWorker) clockMs() int64 {
	return w.clock().UnixMilli()
}

func (w *JobWorker) RunOnce(ctx context.Context, now ...time.Time) (*JobRunReport, error) {
	if len(now) > 1 {
		return nil, jobsInvalidOptionsError("RunOnce accepts at most one timestamp.")
	}
	at := w.clock()
	if len(now) == 1 {
		at = now[0]
	}
	atMs := at.UnixMilli()
	scan, err := w.scan(ctx, atMs, w.Concurrency)
	if err != nil {
		return nil, err
	}
	finished := make([]JobRunResult, len(scan.claims))
	var wg sync.WaitGroup
	wg.Add(len(scan.claims))
	for i, c := range scan.claims {
		go func(idx int, claim jobClaim) {
			defer wg.Done()
			finished[idx] = w.execute(claim, ctx)
		}(i, c)
	}
	wg.Wait()
	results := make([]JobRunResult, 0, len(scan.settled)+len(finished))
	results = append(results, scan.settled...)
	results = append(results, finished...)
	return &JobRunReport{
		Now:       time.UnixMilli(atMs).UTC(),
		Scanned:   scan.scanned,
		Claimed:   len(scan.claims),
		Recovered: scan.recovered,
		Contended: scan.contended,
		Results:   results,
	}, nil
}

func (w *JobWorker) Run(ctx context.Context) (*JobRunSummary, error) {
	if !w.running.CompareAndSwap(false, true) {
		return nil, jobsInvalidOptionsError("This worker is already running.")
	}
	defer w.running.Store(false)
	doneCh := make(chan struct{}, w.Concurrency)
	inFlight := 0
	iterations := 0
	claimed := 0
	results := 0
	failures := 0
	drainDone := func() {
		for {
			select {
			case <-doneCh:
				inFlight--
				results++
			default:
				return
			}
		}
	}
	waitAll := func() {
		for inFlight > 0 {
			<-doneCh
			inFlight--
			results++
		}
	}
	for ctx.Err() == nil {
		drainDone()
		free := w.Concurrency - inFlight
		if free <= 0 {
			select {
			case <-doneCh:
				inFlight--
				results++
			case <-ctx.Done():
			}
			continue
		}
		iterations++
		scan, err := w.scan(ctx, w.clockMs(), free)
		if err != nil {
			if sdkErr, ok := AsSdkError(err); ok && (sdkErr.Kind == KindInvalid || sdkErr.Code == "jobs_region_not_single") {
				waitAll()
				return nil, err
			}
			if ctx.Err() != nil {
				break
			}
			failures++
			w.emit(JobWorkerEvent{Kind: JobEventPollFailed, Err: err})
			delay := min(w.Poll<<min(failures, 6), jobsMaxPollBackoff)
			sleepCtx(ctx, delay)
			continue
		}
		failures = 0
		results += len(scan.settled)
		claimed += len(scan.claims)
		for _, c := range scan.claims {
			inFlight++
			go func(claim jobClaim) {
				w.execute(claim, ctx)
				doneCh <- struct{}{}
			}(c)
		}
		if len(scan.claims) == 0 && len(scan.settled) == 0 {
			timer := time.NewTimer(w.Poll)
			select {
			case <-timer.C:
			case <-doneCh:
				if !timer.Stop() {
					select {
					case <-timer.C:
					default:
					}
				}
				inFlight--
				results++
			case <-ctx.Done():
				if !timer.Stop() {
					select {
					case <-timer.C:
					default:
					}
				}
			}
		}
	}
	waitAll()
	return &JobRunSummary{Iterations: iterations, Claimed: claimed, Results: results}, nil
}

func (w *JobWorker) emit(event JobWorkerEvent) {
	if w.onEvent == nil {
		return
	}
	defer func() {
		_ = recover()
	}()
	w.onEvent(event)
}

func (w *JobWorker) finish(res JobRunResult) JobRunResult {
	copied := res
	w.emit(JobWorkerEvent{Kind: JobEventFinished, ID: res.ID, Name: res.Name, Attempt: res.Attempt, Result: &copied})
	return res
}

func (w *JobWorker) scan(ctx context.Context, nowMs int64, slots int) (*jobScan, error) {
	leaseMs := w.Lease.Milliseconds()
	if nowMs < 0 || nowMs > math.MaxInt64-leaseMs {
		return nil, jobsInvalidOptionsError("Use a valid epoch time in milliseconds.")
	}
	offsetMs := nowMs - w.clockMs()
	if w.problem != "" {
		return nil, jobsInvalidOptionsError(w.problem)
	}
	if _, err := w.queue.VerifyRegion(ctx); err != nil {
		return nil, err
	}
	nameVals := make([]any, len(w.names))
	for i, n := range w.names {
		nameVals[i] = n
	}
	page, err := w.queue.store.RunQuery(withNoStoreCache(ctx), QueryRequest{
		Where: Ptr(And(
			In("status", []any{string(JobStatusScheduled), string(JobStatusRunning)}),
			Lte("due_at", nowMs),
			In("name", nameVals),
		)),
		Sort:         []SortSpec{{Field: "due_at", Direction: Asc}, {Field: "id", Direction: Asc}},
		Limit:        Int(min(slots*2, jobsMaxPollLimit)),
		IncludeTotal: Bool(false),
	})
	if err != nil {
		return nil, err
	}
	out := &jobScan{scanned: len(page.Items)}
	for _, doc := range page.Items {
		if len(out.claims) >= slots || ctx.Err() != nil {
			break
		}
		parsed, err := parseJob(doc)
		if err != nil {
			if marked := w.markInvalid(ctx, doc); marked != nil {
				out.settled = append(out.settled, w.finish(*marked))
			}
			continue
		}
		rec := parsed.record
		stale := rec.Status == JobStatusRunning
		if stale && rec.Attempt >= rec.MaxAttempts {
			exhausted := w.exhaust(ctx, parsed, nowMs)
			if exhausted == nil {
				out.contended++
			} else {
				out.recovered++
				out.settled = append(out.settled, w.finish(*exhausted))
			}
			continue
		}
		claim, err := w.claim(ctx, parsed, w.clockMs()+offsetMs, offsetMs)
		if err != nil {
			if len(out.claims) == 0 && len(out.settled) == 0 {
				return nil, err
			}
			w.emit(JobWorkerEvent{Kind: JobEventPollFailed, Err: err})
			break
		}
		if claim == nil {
			out.contended++
			continue
		}
		if stale {
			out.recovered++
		}
		w.emit(JobWorkerEvent{
			Kind:      JobEventClaimed,
			ID:        rec.ID,
			Name:      rec.Name,
			Attempt:   claim.parsed.record.Attempt,
			Recovered: stale,
		})
		out.claims = append(out.claims, *claim)
	}
	return out, nil
}

func (w *JobWorker) claim(ctx context.Context, parsed *parsedJob, nowMs, offsetMs int64) (*jobClaim, error) {
	rec := parsed.record
	token := newQueueLeaseID()
	leaseUntilMs := nowMs + w.Lease.Milliseconds()
	attempt := rec.Attempt + 1
	updated, err := w.queue.docs.Update(
		ctx,
		rec.ID,
		Patch{
			"status":      string(JobStatusRunning),
			"attempt":     attempt,
			"lease_token": token,
			"lease_until": leaseUntilMs,
			"due_at":      leaseUntilMs,
			"worker_id":   w.WorkerID,
			"last_run_at": nowMs,
		},
		&UpdateOptions{ExpectedUpdatedAt: rec.UpdatedAt},
	)
	if err == nil {
		next, perr := parseJobFromDocument(*updated)
		if perr != nil {
			return nil, perr
		}
		return &jobClaim{parsed: next, token: token, version: updated.UpdatedAt, leaseUntilMs: leaseUntilMs, offsetMs: offsetMs}, nil
	}
	if isJobConflict(err) || isJobMissing(err) {
		return nil, nil
	}
	if !isJobUnknownOutcome(err) {
		return nil, err
	}
	check, cerr := w.queue.load(context.Background(), rec.ID)
	if cerr != nil || check == nil || check.leaseToken != token {
		return nil, nil
	}
	return &jobClaim{parsed: check, token: token, version: check.record.UpdatedAt, leaseUntilMs: leaseUntilMs, offsetMs: offsetMs}, nil
}

func (w *JobWorker) markInvalid(ctx context.Context, doc StoredDocument[jobFields]) *JobRunResult {
	_, err := w.queue.docs.Update(
		ctx,
		doc.ID,
		Patch{
			"status":      string(JobStatusFailed),
			"due_at":      nil,
			"lease_token": nil,
			"lease_until": nil,
			"last_error":  "Invalid job record.",
		},
		&UpdateOptions{ExpectedUpdatedAt: doc.UpdatedAt},
	)
	if err != nil {
		return nil
	}
	name, _, _ := readOptJobText(doc.Data, "name")
	return &JobRunResult{ID: doc.ID, Name: name, Outcome: JobOutcomeInvalidRecord, Error: "Invalid job record."}
}

func (w *JobWorker) exhaust(ctx context.Context, parsed *parsedJob, nowMs int64) *JobRunResult {
	rec := parsed.record
	errMsg := "Lease expired after attempt " + strconv.Itoa(rec.Attempt) + " of " + strconv.Itoa(rec.MaxAttempts) + " before the job finished."
	var patch Patch
	var nextRunAt *time.Time
	outcome := JobOutcomeFailed
	if parsed.intervalMs == 0 {
		patch = Patch{
			"status":       string(JobStatusFailed),
			"due_at":       nil,
			"lease_token":  nil,
			"lease_until":  nil,
			"completed_at": nowMs,
			"last_error":   errMsg,
		}
	} else {
		nextMs := nextJobSlot(parsed.slotAtMs, parsed.intervalMs, nowMs)
		patch = rescheduleJobPatch(nextMs, errMsg)
		nextRunAt = msPtrTime(nextMs, true)
		outcome = JobOutcomeRescheduled
	}
	if _, err := w.queue.docs.Update(ctx, rec.ID, patch, &UpdateOptions{ExpectedUpdatedAt: rec.UpdatedAt}); err != nil {
		return nil
	}
	res := makeJobRunResult(rec, rec.Attempt, outcome, errMsg, nextRunAt)
	return &res
}

func rescheduleJobPatch(nextMs int64, errMsg string) Patch {
	var lastErr any
	if errMsg != "" {
		lastErr = errMsg
	}
	return Patch{
		"status":      string(JobStatusScheduled),
		"run_at":      nextMs,
		"slot_at":     nextMs,
		"due_at":      nextMs,
		"attempt":     0,
		"lease_token": nil,
		"lease_until": nil,
		"last_error":  lastErr,
	}
}

func (w *JobWorker) execute(claim jobClaim, shutdownCtx context.Context) JobRunResult {
	parsed := claim.parsed
	rec := parsed.record
	nowMs := func() int64 { return w.clockMs() + claim.offsetMs }
	handler := w.handlers[rec.Name]
	jobCtx, cancelJob := context.WithCancel(context.Background())
	defer cancelJob()
	if nowMs() >= claim.leaseUntilMs {
		return w.finish(makeJobRunResult(rec, rec.Attempt, JobOutcomeLeaseLost, "", nil))
	}
	var mu sync.Mutex
	version := claim.version
	leaseUntilMs := claim.leaseUntilMs
	lost := false
	var deadline *time.Timer
	armDeadline := func() {
		if deadline != nil {
			deadline.Stop()
		}
		wait := max(0, leaseUntilMs-nowMs())
		deadline = time.AfterFunc(time.Duration(wait)*time.Millisecond, func() {
			mu.Lock()
			lost = true
			mu.Unlock()
			cancelJob()
		})
	}
	mu.Lock()
	armDeadline()
	mu.Unlock()
	hbCtx, cancelHB := context.WithCancel(jobCtx)
	hbDone := make(chan struct{})
	go func() {
		defer close(hbDone)
		interval := max(time.Second, w.Lease/3)
		ticker := time.NewTicker(interval)
		defer ticker.Stop()
		for {
			select {
			case <-hbCtx.Done():
				return
			case <-ticker.C:
				mu.Lock()
				if lost || nowMs() >= leaseUntilMs {
					mu.Unlock()
					return
				}
				curVersion := version
				mu.Unlock()
				next := nowMs() + w.Lease.Milliseconds()
				updated, err := w.queue.docs.Update(
					hbCtx,
					rec.ID,
					Patch{"lease_until": next, "due_at": next},
					&UpdateOptions{ExpectedUpdatedAt: curVersion},
				)
				mu.Lock()
				if lost {
					mu.Unlock()
					return
				}
				if err == nil {
					version = updated.UpdatedAt
					leaseUntilMs = next
					armDeadline()
					mu.Unlock()
					continue
				}
				if isJobConflict(err) || isJobMissing(err) {
					lost = true
					mu.Unlock()
					cancelJob()
					return
				}
				mu.Unlock()
				if hbCtx.Err() == nil {
					w.emit(JobWorkerEvent{Kind: JobEventHeartbeatFailed, ID: rec.ID, Err: err})
				}
			}
		}
	}()
	jctx := &JobContext{
		ID:          rec.ID,
		Name:        rec.Name,
		Attempt:     rec.Attempt,
		MaxAttempts: rec.MaxAttempts,
		ScheduledAt: rec.SlotAt,
		Runs:        rec.Runs,
		Interval:    rec.Interval,
		WorkerID:    w.WorkerID,
		leaseUntilFn: func() int64 {
			mu.Lock()
			defer mu.Unlock()
			return leaseUntilMs
		},
	}
	failure := invokeJobHandler(jobCtx, handler, rec.Payload, jctx, rec.Name)
	cancelHB()
	<-hbDone
	mu.Lock()
	if deadline != nil {
		deadline.Stop()
	}
	isLost := lost
	curVersion := version
	curLeaseUntil := leaseUntilMs
	mu.Unlock()
	if isLost || nowMs() >= curLeaseUntil {
		return w.finish(w.classifyLost(context.Background(), rec, claim.token, failure))
	}
	return w.finish(w.complete(context.Background(), parsed, claim.token, curVersion, failure, nowMs(), shutdownCtx))
}

func invokeJobHandler(ctx context.Context, handler JobHandler, payload json.RawMessage, job *JobContext, name string) (failure string) {
	if handler == nil {
		return "No handler is registered for job '" + name + "'."
	}
	defer func() {
		if r := recover(); r != nil {
			failure = truncateJobError(fmt.Sprint(r))
		}
	}()
	if err := handler(ctx, payload, job); err != nil {
		return truncateJobError(err.Error())
	}
	return ""
}

func (w *JobWorker) complete(ctx context.Context, parsed *parsedJob, token, version, failure string, nowMs int64, shutdownCtx context.Context) JobRunResult {
	rec := parsed.record
	var patch Patch
	var outcome JobRunOutcome
	var nextRunAt *time.Time
	switch {
	case failure == "" && parsed.intervalMs == 0:
		patch = Patch{
			"status":       string(JobStatusSucceeded),
			"due_at":       nil,
			"completed_at": nowMs,
			"runs":         rec.Runs + 1,
			"last_error":   nil,
		}
		outcome = JobOutcomeSucceeded
	case failure == "":
		nextMs := nextJobSlot(parsed.slotAtMs, parsed.intervalMs, nowMs)
		patch = rescheduleJobPatch(nextMs, "")
		patch["runs"] = rec.Runs + 1
		nextRunAt = msPtrTime(nextMs, true)
		outcome = JobOutcomeRescheduled
	case rec.Attempt < rec.MaxAttempts:
		nextMs := nowMs + jobRetryDelayMs(parsed.retryDelayMs, rec.Backoff, rec.Attempt)
		patch = Patch{
			"status":     string(JobStatusScheduled),
			"run_at":     nextMs,
			"due_at":     nextMs,
			"last_error": failure,
		}
		nextRunAt = msPtrTime(nextMs, true)
		outcome = JobOutcomeRetryScheduled
	case parsed.intervalMs == 0:
		patch = Patch{
			"status":       string(JobStatusFailed),
			"due_at":       nil,
			"completed_at": nowMs,
			"last_error":   failure,
		}
		outcome = JobOutcomeFailed
	default:
		nextMs := nextJobSlot(parsed.slotAtMs, parsed.intervalMs, nowMs)
		patch = rescheduleJobPatch(nextMs, failure)
		nextRunAt = msPtrTime(nextMs, true)
		outcome = JobOutcomeRescheduled
	}
	patch["lease_token"] = nil
	patch["lease_until"] = nil
	patch["finished_token"] = token
	unknown := false
	for attempt := 0; attempt < jobsCompletionAttempts; attempt++ {
		_, err := w.queue.docs.Update(ctx, rec.ID, patch, &UpdateOptions{ExpectedUpdatedAt: version})
		if err == nil {
			return makeJobRunResult(rec, rec.Attempt, outcome, failure, nextRunAt)
		}
		if isJobConflict(err) || isJobMissing(err) {
			settled, lerr := w.queue.load(ctx, rec.ID)
			if lerr == nil && settled != nil && settled.finishedToken == token {
				return makeJobRunResult(rec, rec.Attempt, outcome, failure, nextRunAt)
			}
			if lerr != nil && unknown {
				return makeJobRunResult(rec, rec.Attempt, JobOutcomeCompletionUnknown, failure, nil)
			}
			return classifyLoadedJob(rec, settled, lerr, failure)
		}
		unknown = isJobUnknownOutcome(err)
		if attempt+1 < jobsCompletionAttempts {
			if !sleepCtx(shutdownCtx, (100*time.Millisecond)<<attempt) {
				break
			}
		}
	}
	return makeJobRunResult(rec, rec.Attempt, JobOutcomeCompletionUnknown, failure, nil)
}

func (w *JobWorker) classifyLost(ctx context.Context, rec JobRecord, token, failure string) JobRunResult {
	settled, err := w.queue.load(ctx, rec.ID)
	if err == nil && settled != nil && settled.finishedToken == token {
		return makeJobRunResult(rec, rec.Attempt, JobOutcomeLeaseLost, failure, nil)
	}
	return classifyLoadedJob(rec, settled, err, failure)
}

func classifyLoadedJob(rec JobRecord, settled *parsedJob, err error, failure string) JobRunResult {
	if err == nil && (settled == nil || settled.record.Status == JobStatusCancelled) {
		return makeJobRunResult(rec, rec.Attempt, JobOutcomeCancelled, failure, nil)
	}
	return makeJobRunResult(rec, rec.Attempt, JobOutcomeLeaseLost, failure, nil)
}

func makeJobRunResult(rec JobRecord, attempt int, outcome JobRunOutcome, errMsg string, nextRunAt *time.Time) JobRunResult {
	return JobRunResult{
		ID:        rec.ID,
		Name:      rec.Name,
		Attempt:   attempt,
		Outcome:   outcome,
		Error:     errMsg,
		NextRunAt: nextRunAt,
	}
}

func sleepCtx(ctx context.Context, d time.Duration) bool {
	if ctx.Err() != nil {
		return false
	}
	timer := time.NewTimer(d)
	defer timer.Stop()
	select {
	case <-timer.C:
		return true
	case <-ctx.Done():
		return false
	}
}
