package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
	"strconv"
	"strings"
	"sync"
	"time"
)

type JobQueue struct {
	db             *Database
	collectionName string
	nowFn          func() time.Time
	store          *Collection[jobFields]
	docs           *Collection[Document]
	regionMu       sync.RWMutex
	region         string
}

func (db *Database) Jobs(opts *JobsOptions) *JobQueue {
	collection := DefaultJobsCollection
	nowFn := time.Now
	if opts != nil {
		if opts.Collection != "" {
			collection = opts.Collection
		}
		if opts.Now != nil {
			nowFn = opts.Now
		}
	}
	return &JobQueue{
		db:             db,
		collectionName: collection,
		nowFn:          nowFn,
		store:          CollectionOf[jobFields](db, collection),
		docs:           db.Collection(collection),
	}
}

func (q *JobQueue) Database() *Database {
	return q.db
}

func (q *JobQueue) CollectionName() string {
	return q.collectionName
}

func (q *JobQueue) Collection() *Collection[Document] {
	return q.docs
}

func (q *JobQueue) Now() time.Time {
	return q.nowFn()
}

func (q *JobQueue) nowMs() int64 {
	return q.nowFn().UnixMilli()
}

func (q *JobQueue) Worker(handlers JobHandlers, opts *JobWorkerOptions) *JobWorker {
	return newJobWorker(q, handlers, opts)
}

func (q *JobQueue) VerifyRegion(ctx context.Context) (string, error) {
	q.regionMu.RLock()
	region := q.region
	q.regionMu.RUnlock()
	if region != "" {
		return region, nil
	}
	details, err := q.db.Get(ctx)
	if err != nil {
		return "", err
	}
	regions := details.Regions
	if len(regions) != 1 || regions[0] == "" {
		return "", jobsRegionNotSingleError(
			"Jobs need a database served from exactly one region; '" + q.db.name + "' is served from " + joinRegionList(regions) + ". Create a dedicated database with one region.",
		)
	}
	q.regionMu.Lock()
	q.region = regions[0]
	q.regionMu.Unlock()
	return regions[0], nil
}

func (q *JobQueue) Setup(ctx context.Context) (*JobSetupResult, error) {
	if !isValidQueueCollection(q.collectionName) {
		return nil, jobsInvalidOptionsError("collection must be a lowercase name such as jobs.")
	}
	region, err := q.VerifyRegion(ctx)
	if err != nil {
		return nil, err
	}
	_, err = q.db.CreateCollection(ctx, jobsCollectionRequest(q.collectionName))
	if err == nil {
		return &JobSetupResult{Collection: q.collectionName, Region: region, Created: true}, nil
	}
	if !isJobExistsConflict(err) {
		return nil, err
	}
	existing, err := q.db.GetCollection(ctx, q.collectionName)
	if err != nil {
		return nil, err
	}
	missing := missingJobFields(existing)
	if existing.Mode != ModeSchema || len(missing) > 0 {
		detail := ""
		if len(missing) > 0 {
			detail = " (missing " + strings.Join(missing, ", ") + ")"
		}
		return nil, jobsInvalidRecordError("Collection '" + q.collectionName + "' exists but is not a jobs collection" + detail + ". Use a dedicated collection.")
	}
	hasIndex := false
	for _, idx := range existing.Indexes {
		if idx.Name == jobsDueIndex {
			hasIndex = true
			break
		}
	}
	if !hasIndex {
		if _, err := q.docs.CreateIndex(ctx, jobsDueIndex, []string{"due_at"}, false); err != nil && !isJobExistsConflict(err) {
			return nil, err
		}
	}
	return &JobSetupResult{Collection: q.collectionName, Region: region, Created: false}, nil
}

func (q *JobQueue) Schedule(ctx context.Context, name string, payload any, opts *JobScheduleOptions) (*JobRecord, error) {
	return q.At(ctx, q.Now(), name, payload, opts)
}

func (q *JobQueue) After(ctx context.Context, delay time.Duration, name string, payload any, opts *JobScheduleOptions) (*JobRecord, error) {
	if delay < 0 {
		return nil, jobsInvalidOptionsError("delay must be zero or more.")
	}
	nowMs := q.nowMs()
	if opts != nil && opts.Now != nil {
		nowMs = opts.Now().UnixMilli()
	}
	return q.create(ctx, name, payload, nowMs+queueDelayMillis(delay), nil, opts)
}

func (q *JobQueue) At(ctx context.Context, when time.Time, name string, payload any, opts *JobScheduleOptions) (*JobRecord, error) {
	return q.create(ctx, name, payload, when.UnixMilli(), nil, opts)
}

func (q *JobQueue) Every(ctx context.Context, interval time.Duration, name string, payload any, opts *JobScheduleOptions) (*JobRecord, error) {
	if interval < MinJobInterval {
		return nil, jobsInvalidOptionsError("interval must be at least " + strconv.FormatInt(MinJobInterval.Milliseconds(), 10) + "ms.")
	}
	intervalMs := interval.Milliseconds()
	nowMs := q.nowMs()
	if opts != nil && opts.Now != nil {
		nowMs = opts.Now().UnixMilli()
	}
	firstMs := nowMs + intervalMs
	if opts != nil && opts.StartAt != nil {
		firstMs = opts.StartAt.UnixMilli()
	}
	return q.create(ctx, name, payload, firstMs, &intervalMs, opts)
}

func (q *JobQueue) Get(ctx context.Context, id string) (*JobRecord, error) {
	if !isValidJobID(id) {
		return nil, jobsInvalidOptionsError("Job id must match ^[A-Za-z0-9_-]{1,128}$.")
	}
	loaded, err := q.load(withNoStoreCache(ctx), id)
	if err != nil || loaded == nil {
		return nil, err
	}
	rec := loaded.record
	return &rec, nil
}

func (q *JobQueue) List(ctx context.Context, opts *ListJobsOptions) (*JobPage, error) {
	limit := 50
	cursor := ""
	var statuses []JobStatus
	var names []string
	if opts != nil {
		if opts.Limit != 0 {
			limit = opts.Limit
		}
		cursor = opts.Cursor
		statuses = opts.Status
		names = opts.Name
	}
	if limit < 1 || limit > jobsMaxListLimit {
		return nil, jobsInvalidOptionsError("limit must be an integer from 1 to " + strconv.Itoa(jobsMaxListLimit) + ".")
	}
	var filters []FilterNode
	if len(statuses) > 0 {
		vals := make([]any, len(statuses))
		for i, s := range statuses {
			vals[i] = string(s)
		}
		filters = append(filters, In("status", vals))
	}
	if len(names) > 0 {
		vals := make([]any, len(names))
		for i, n := range names {
			vals[i] = n
		}
		filters = append(filters, In("name", vals))
	}
	req := QueryRequest{
		Sort:         []SortSpec{{Field: "createdAt", Direction: Asc}, {Field: "id", Direction: Asc}},
		Limit:        Int(limit),
		Cursor:       cursor,
		IncludeTotal: Bool(false),
	}
	if len(filters) == 1 {
		req.Where = &filters[0]
	} else if len(filters) > 1 {
		req.Where = Ptr(And(filters...))
	}
	page, err := q.store.RunQuery(withNoStoreCache(ctx), req)
	if err != nil {
		return nil, err
	}
	items := make([]JobRecord, 0, len(page.Items))
	for _, doc := range page.Items {
		parsed, err := parseJob(doc)
		if err == nil {
			items = append(items, parsed.record)
		}
	}
	return &JobPage{Items: items, NextCursor: page.NextCursor}, nil
}

func (q *JobQueue) Cancel(ctx context.Context, id string) (*JobRecord, error) {
	if !isValidJobID(id) {
		return nil, jobsInvalidOptionsError("Job id must match ^[A-Za-z0-9_-]{1,128}$.")
	}
	for attempt := 0; attempt < jobsCASAttempts; attempt++ {
		loaded, err := q.load(withNoStoreCache(ctx), id)
		if err != nil {
			return nil, err
		}
		if loaded == nil {
			return nil, jobNotFoundError("Job '" + id + "' does not exist.")
		}
		current := loaded.record
		if current.Status == JobStatusSucceeded || current.Status == JobStatusFailed || current.Status == JobStatusCancelled {
			return &current, nil
		}
		updated, err := q.docs.Update(
			ctx,
			id,
			Patch{
				"status":       string(JobStatusCancelled),
				"due_at":       nil,
				"lease_token":  nil,
				"lease_until":  nil,
				"completed_at": q.nowMs(),
			},
			&UpdateOptions{ExpectedUpdatedAt: current.UpdatedAt},
		)
		if err == nil {
			parsed, perr := parseJobFromDocument(*updated)
			if perr != nil {
				return nil, perr
			}
			rec := parsed.record
			return &rec, nil
		}
		if isJobMissing(err) {
			return nil, jobNotFoundError("Job '" + id + "' does not exist.")
		}
		if !isJobConflict(err) {
			return nil, err
		}
		if !sleepCtx(ctx, time.Duration(20*(attempt+1))*time.Millisecond) {
			return nil, contextError(ctx, ctx.Err())
		}
	}
	return nil, jobConflictError("Job '" + id + "' kept changing; cancellation did not apply. Try again.")
}

func (q *JobQueue) Remove(ctx context.Context, id string) (bool, error) {
	if !isValidJobID(id) {
		return false, jobsInvalidOptionsError("Job id must match ^[A-Za-z0-9_-]{1,128}$.")
	}
	_, err := q.docs.Delete(ctx, id, nil)
	if err == nil {
		return true, nil
	}
	if isJobMissing(err) {
		return false, nil
	}
	return false, err
}

func (q *JobQueue) load(ctx context.Context, id string) (*parsedJob, error) {
	doc, err := q.store.Get(withNoStoreCache(ctx), id, nil)
	if err != nil {
		if isJobMissing(err) {
			return nil, nil
		}
		return nil, err
	}
	return parseJob(*doc)
}

func resolveJobRetry(opts *JobScheduleOptions) (int, int64, JobBackoff, error) {
	maxAttempts := DefaultJobMaxAttempts
	retryDelay := DefaultJobRetryDelay
	backoff := JobBackoffExponential
	if opts != nil {
		if opts.MaxAttempts != 0 {
			maxAttempts = opts.MaxAttempts
		}
		if opts.RetryDelay != nil {
			retryDelay = *opts.RetryDelay
		}
		if opts.Backoff != "" {
			backoff = opts.Backoff
		}
	}
	if maxAttempts < 1 || maxAttempts > MaxJobAttemptsLimit {
		return 0, 0, "", jobsInvalidOptionsError("maxAttempts must be an integer from 1 to " + strconv.Itoa(MaxJobAttemptsLimit) + ".")
	}
	if retryDelay < 0 || retryDelay > MaxJobRetryDelay {
		return 0, 0, "", jobsInvalidOptionsError("retryDelay must be between 0 and " + strconv.FormatInt(MaxJobRetryDelay.Milliseconds(), 10) + "ms.")
	}
	if !isValidJobBackoff(string(backoff)) {
		return 0, 0, "", jobsInvalidOptionsError("backoff must be 'fixed' or 'exponential'.")
	}
	return maxAttempts, retryDelay.Milliseconds(), backoff, nil
}

func (q *JobQueue) create(ctx context.Context, name string, payload any, runAtMs int64, intervalMs *int64, opts *JobScheduleOptions) (*JobRecord, error) {
	if !isValidJobName(name) {
		return nil, jobsInvalidOptionsError("Job name must match ^[A-Za-z][A-Za-z0-9_.:-]{0,127}$.")
	}
	if runAtMs < 0 {
		return nil, jobsInvalidOptionsError("The run time must be a non-negative epoch time.")
	}
	var encoded json.RawMessage
	if payload == nil {
		encoded = json.RawMessage("null")
	} else {
		raw, err := marshalJSON(payload)
		if err != nil {
			return nil, jobsInvalidOptionsError("Job payload must be plain JSON.")
		}
		encoded = json.RawMessage(raw)
	}
	jobID := ""
	if opts != nil && opts.ID != "" {
		if !isValidJobID(opts.ID) {
			return nil, jobsInvalidOptionsError("Job id must match ^[A-Za-z0-9_-]{1,128}$.")
		}
		jobID = opts.ID
	}
	maxAttempts, retryDelayMs, backoff, err := resolveJobRetry(opts)
	if err != nil {
		return nil, err
	}
	data := newJobData(name, encoded, runAtMs, intervalMs, maxAttempts, retryDelayMs, backoff)
	if jobID == "" {
		inserted, err := q.docs.Insert(ctx, data)
		if err != nil {
			return nil, err
		}
		parsed, err := parseJobFromDocument(*inserted)
		if err != nil {
			return nil, err
		}
		rec := parsed.record
		return &rec, nil
	}
	tx := q.db.BeginTransaction()
	tx.Create(q.collectionName, data, &TxCreateOptions{ID: jobID})
	committed, err := tx.Commit(ctx)
	if err != nil {
		if sdkErr, ok := AsSdkError(err); ok && sdkErr.Status == http.StatusConflict {
			return nil, jobExistsError("Job '"+jobID+"' already exists.", err)
		}
		return nil, err
	}
	if len(committed.Results) == 0 || committed.Results[0].Document == nil {
		loaded, err := q.load(ctx, jobID)
		if err != nil {
			return nil, err
		}
		if loaded == nil {
			return nil, jobNotFoundError("Job '" + jobID + "' was created but could not be read back.")
		}
		rec := loaded.record
		return &rec, nil
	}
	parsed, err := parseJobFromDocument(*committed.Results[0].Document)
	if err != nil {
		return nil, err
	}
	rec := parsed.record
	return &rec, nil
}
