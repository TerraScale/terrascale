package terrascale

import (
	"bytes"
	"encoding/json"
	"net/http"
	"strconv"
	"strings"
	"time"
	"unicode/utf8"
)

const (
	DefaultJobsCollection = "jobs"
	DefaultJobMaxAttempts = 3
	DefaultJobRetryDelay  = 10 * time.Second
	MaxJobRetryDelay      = time.Hour
	MinJobInterval        = time.Second
	MaxJobAttemptsLimit   = 100
	MaxJobErrorLength     = 2000
	DefaultJobLease       = time.Minute
	MinJobLease           = 5 * time.Second
	MaxJobLease           = time.Hour
	DefaultJobPoll        = 5 * time.Second
	MinJobPoll            = 100 * time.Millisecond
	MaxJobPoll            = time.Hour
	DefaultJobConcurrency = 4
	MaxJobConcurrency     = 100
)

const (
	jobsDueIndex           = "jobs_due"
	jobsCASAttempts        = 8
	jobsCompletionAttempts = 4
	jobsMaxPollLimit       = 500
	jobsMaxListLimit       = 500
	jobsMaxRetryBackoffExp = 30
	jobsMaxPollBackoff     = 60 * time.Second
)

type JobStatus string

const (
	JobStatusScheduled JobStatus = "scheduled"
	JobStatusRunning   JobStatus = "running"
	JobStatusSucceeded JobStatus = "succeeded"
	JobStatusFailed    JobStatus = "failed"
	JobStatusCancelled JobStatus = "cancelled"
)

type JobBackoff string

const (
	JobBackoffFixed       JobBackoff = "fixed"
	JobBackoffExponential JobBackoff = "exponential"
)

type JobRunOutcome string

const (
	JobOutcomeSucceeded         JobRunOutcome = "succeeded"
	JobOutcomeRescheduled       JobRunOutcome = "rescheduled"
	JobOutcomeRetryScheduled    JobRunOutcome = "retry_scheduled"
	JobOutcomeFailed            JobRunOutcome = "failed"
	JobOutcomeCancelled         JobRunOutcome = "cancelled"
	JobOutcomeLeaseLost         JobRunOutcome = "lease_lost"
	JobOutcomeCompletionUnknown JobRunOutcome = "completion_unknown"
	JobOutcomeInvalidRecord     JobRunOutcome = "invalid_record"
)

type JobsOptions struct {
	Collection string
	Now        func() time.Time
}

type JobSetupResult struct {
	Collection string
	Region     string
	Created    bool
}

type JobRecord struct {
	ID          string
	Name        string
	Payload     json.RawMessage
	Status      JobStatus
	RunAt       time.Time
	SlotAt      time.Time
	DueAt       *time.Time
	Interval    time.Duration
	Attempt     int
	MaxAttempts int
	RetryDelay  time.Duration
	Backoff     JobBackoff
	LeaseUntil  *time.Time
	WorkerID    string
	Runs        int
	LastError   string
	LastRunAt   *time.Time
	CompletedAt *time.Time
	CreatedAt   string
	UpdatedAt   string
}

type JobScheduleOptions struct {
	ID          string
	MaxAttempts int
	RetryDelay  *time.Duration
	Backoff     JobBackoff
	Now         func() time.Time
	StartAt     *time.Time
}

type ListJobsOptions struct {
	Status []JobStatus
	Name   []string
	Limit  int
	Cursor string
}

type JobPage struct {
	Items      []JobRecord
	NextCursor string
}

type jobFields = map[string]json.RawMessage

type parsedJob struct {
	record        JobRecord
	runAtMs       int64
	slotAtMs      int64
	intervalMs    int64
	retryDelayMs  int64
	leaseToken    string
	finishedToken string
}

var jobStatusValues = []string{
	string(JobStatusScheduled),
	string(JobStatusRunning),
	string(JobStatusSucceeded),
	string(JobStatusFailed),
	string(JobStatusCancelled),
}

var jobBackoffValues = []string{
	string(JobBackoffFixed),
	string(JobBackoffExponential),
}

func jobsCollectionRequest(name string) CreateCollectionRequest {
	return CreateCollectionRequest{
		Name: name,
		Mode: ModeSchema,
		Fields: []FieldDefinition{
			{Name: "name", Type: FieldText, Required: true, MaxLength: Int(128)},
			{Name: "payload", Type: FieldJSON},
			{Name: "status", Type: FieldText, Required: true, AllowedValues: append([]string(nil), jobStatusValues...)},
			{Name: "run_at", Type: FieldWhole, Required: true},
			{Name: "slot_at", Type: FieldWhole, Required: true},
			{Name: "due_at", Type: FieldWhole},
			{Name: "interval_ms", Type: FieldWhole},
			{Name: "attempt", Type: FieldWhole, Required: true},
			{Name: "max_attempts", Type: FieldWhole, Required: true},
			{Name: "retry_delay_ms", Type: FieldWhole, Required: true},
			{Name: "backoff", Type: FieldText, Required: true, AllowedValues: append([]string(nil), jobBackoffValues...)},
			{Name: "lease_token", Type: FieldText},
			{Name: "lease_until", Type: FieldWhole},
			{Name: "worker_id", Type: FieldText},
			{Name: "finished_token", Type: FieldText},
			{Name: "runs", Type: FieldWhole, Required: true},
			{Name: "last_error", Type: FieldText},
			{Name: "last_run_at", Type: FieldWhole},
			{Name: "completed_at", Type: FieldWhole},
		},
		Indexes: []IndexDefinition{
			{Name: jobsDueIndex, Fields: []string{"due_at"}},
		},
	}
}

var requiredJobFields = func() []string {
	req := jobsCollectionRequest(DefaultJobsCollection)
	names := make([]string, len(req.Fields))
	for i, f := range req.Fields {
		names[i] = f.Name
	}
	return names
}()

func jobsRegionNotSingleError(message string) *SdkError {
	return NewSdkError(KindInvalid, "jobs_region_not_single", message, 0, nil)
}

func jobsInvalidOptionsError(message string) *SdkError {
	return NewSdkError(KindInvalid, "jobs_invalid_options", message, 0, nil)
}

func jobsInvalidRecordError(message string) *SdkError {
	return NewSdkError(KindInvalid, "jobs_invalid_record", message, 0, nil)
}

func jobNotFoundError(message string) *SdkError {
	return NewSdkError(KindHTTP, "job_not_found", message, http.StatusNotFound, nil)
}

func jobExistsError(message string, cause error) *SdkError {
	return NewSdkError(KindHTTP, "job_exists", message, http.StatusConflict, cause)
}

func jobConflictError(message string) *SdkError {
	return NewSdkError(KindHTTP, "job_conflict", message, http.StatusConflict, nil)
}

func isJobConflict(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	return sdkErr.Code == CodePreconditionFailed || sdkErr.Status == http.StatusPreconditionFailed
}

func isJobMissing(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	return sdkErr.Status == http.StatusNotFound || sdkErr.Code == CodeDocumentNotFound
}

func isJobExistsConflict(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	return sdkErr.Status == http.StatusConflict || sdkErr.Code == CodeCollectionExists
}

func isJobUnknownOutcome(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	return sdkErr.OutcomeUnknown || sdkErr.Kind == KindNetwork || sdkErr.Kind == KindTimeout
}

func isValidJobName(s string) bool {
	if len(s) < 1 || len(s) > 128 {
		return false
	}
	c := s[0]
	if !((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) {
		return false
	}
	for i := 1; i < len(s); i++ {
		if !isQueueNameChar(s[i]) {
			return false
		}
	}
	return true
}

func isValidJobID(s string) bool {
	if len(s) < 1 || len(s) > 128 {
		return false
	}
	for i := 0; i < len(s); i++ {
		c := s[i]
		if !((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '-') {
			return false
		}
	}
	return true
}

func isValidWorkerID(s string) bool {
	return len(s) >= 1 && len(s) <= 128 && validQueueChars(s)
}

func isValidJobStatus(s string) bool {
	switch JobStatus(s) {
	case JobStatusScheduled, JobStatusRunning, JobStatusSucceeded, JobStatusFailed, JobStatusCancelled:
		return true
	}
	return false
}

func isValidJobBackoff(s string) bool {
	switch JobBackoff(s) {
	case JobBackoffFixed, JobBackoffExponential:
		return true
	}
	return false
}

func truncateJobError(s string) string {
	if utf16Len(s) <= MaxJobErrorLength {
		return s
	}
	n := 0
	for i, r := range s {
		w := 1
		if r >= 0x10000 {
			w = 2
		}
		if n+w > MaxJobErrorLength {
			return s[:i]
		}
		n += w
	}
	return s
}

func jobRetryDelayMs(retryDelayMs int64, backoff JobBackoff, attempt int) int64 {
	maxMs := MaxJobRetryDelay.Milliseconds()
	if retryDelayMs <= 0 {
		return 0
	}
	if backoff == JobBackoffFixed {
		return min(retryDelayMs, maxMs)
	}
	exp := min(max(attempt-1, 0), jobsMaxRetryBackoffExp)
	if retryDelayMs > maxMs>>exp {
		return maxMs
	}
	return retryDelayMs << exp
}

func nextJobSlot(slotAtMs, intervalMs, nowMs int64) int64 {
	next := slotAtMs + intervalMs
	if next > nowMs {
		return next
	}
	return slotAtMs + ((nowMs-slotAtMs)/intervalMs+1)*intervalMs
}

func readOptJobInt(data jobFields, key string) (int64, bool, bool) {
	raw := bytes.TrimSpace(data[key])
	if len(raw) == 0 || bytes.Equal(raw, []byte("null")) {
		return 0, false, true
	}
	if !utf8.Valid(raw) {
		return 0, false, false
	}
	v, err := strconv.ParseInt(string(raw), 10, 64)
	if err != nil {
		return 0, false, false
	}
	return v, true, true
}

func readOptJobText(data jobFields, key string) (string, bool, bool) {
	raw := bytes.TrimSpace(data[key])
	if len(raw) == 0 || bytes.Equal(raw, []byte("null")) {
		return "", false, true
	}
	if raw[0] != '"' {
		return "", false, false
	}
	var s string
	if json.Unmarshal(raw, &s) != nil {
		return "", false, false
	}
	return s, true, true
}

func msPtrTime(ms int64, ok bool) *time.Time {
	if !ok {
		return nil
	}
	t := time.UnixMilli(ms).UTC()
	return &t
}

func parseJob(doc StoredDocument[jobFields]) (*parsedJob, error) {
	data := doc.Data
	invalid := func() (*parsedJob, error) {
		return nil, jobsInvalidRecordError("Job document '" + doc.ID + "' does not match the jobs schema.")
	}
	name, hasName, ok := readOptJobText(data, "name")
	if !ok || !hasName || !isValidJobName(name) {
		return invalid()
	}
	status, hasStatus, ok := readOptJobText(data, "status")
	if !ok || !hasStatus || !isValidJobStatus(status) {
		return invalid()
	}
	backoff, hasBackoff, ok := readOptJobText(data, "backoff")
	if !ok || !hasBackoff || !isValidJobBackoff(backoff) {
		return invalid()
	}
	runAtMs, hasRunAt, ok := readOptJobInt(data, "run_at")
	if !ok || !hasRunAt {
		return invalid()
	}
	slotAtMs, hasSlotAt, ok := readOptJobInt(data, "slot_at")
	if !ok || !hasSlotAt {
		return invalid()
	}
	attempt, hasAttempt, ok := readOptJobInt(data, "attempt")
	if !ok || !hasAttempt {
		return invalid()
	}
	maxAttempts, hasMaxAttempts, ok := readOptJobInt(data, "max_attempts")
	if !ok || !hasMaxAttempts || maxAttempts < 1 {
		return invalid()
	}
	retryDelayMs, hasRetryDelay, ok := readOptJobInt(data, "retry_delay_ms")
	if !ok || !hasRetryDelay {
		return invalid()
	}
	runs, hasRuns, ok := readOptJobInt(data, "runs")
	if !ok || !hasRuns {
		return invalid()
	}
	dueAtMs, hasDueAt, ok := readOptJobInt(data, "due_at")
	if !ok {
		return invalid()
	}
	intervalMs, hasInterval, ok := readOptJobInt(data, "interval_ms")
	if !ok || (hasInterval && intervalMs < MinJobInterval.Milliseconds()) {
		return invalid()
	}
	leaseUntilMs, hasLeaseUntil, ok := readOptJobInt(data, "lease_until")
	if !ok {
		return invalid()
	}
	lastRunAtMs, hasLastRunAt, ok := readOptJobInt(data, "last_run_at")
	if !ok {
		return invalid()
	}
	completedAtMs, hasCompletedAt, ok := readOptJobInt(data, "completed_at")
	if !ok {
		return invalid()
	}
	leaseToken, _, ok := readOptJobText(data, "lease_token")
	if !ok {
		return invalid()
	}
	finishedToken, _, ok := readOptJobText(data, "finished_token")
	if !ok {
		return invalid()
	}
	workerID, _, ok := readOptJobText(data, "worker_id")
	if !ok {
		return invalid()
	}
	lastError, _, ok := readOptJobText(data, "last_error")
	if !ok {
		return invalid()
	}
	var payload json.RawMessage
	if raw := bytes.TrimSpace(data["payload"]); len(raw) > 0 {
		payload = make(json.RawMessage, len(raw))
		copy(payload, raw)
	} else {
		payload = json.RawMessage("null")
	}
	var interval time.Duration
	if hasInterval {
		interval = time.Duration(intervalMs) * time.Millisecond
	}
	return &parsedJob{
		record: JobRecord{
			ID:          doc.ID,
			Name:        name,
			Payload:     payload,
			Status:      JobStatus(status),
			RunAt:       time.UnixMilli(runAtMs).UTC(),
			SlotAt:      time.UnixMilli(slotAtMs).UTC(),
			DueAt:       msPtrTime(dueAtMs, hasDueAt),
			Interval:    interval,
			Attempt:     int(attempt),
			MaxAttempts: int(maxAttempts),
			RetryDelay:  time.Duration(retryDelayMs) * time.Millisecond,
			Backoff:     JobBackoff(backoff),
			LeaseUntil:  msPtrTime(leaseUntilMs, hasLeaseUntil),
			WorkerID:    workerID,
			Runs:        int(runs),
			LastError:   lastError,
			LastRunAt:   msPtrTime(lastRunAtMs, hasLastRunAt),
			CompletedAt: msPtrTime(completedAtMs, hasCompletedAt),
			CreatedAt:   doc.CreatedAt,
			UpdatedAt:   doc.UpdatedAt,
		},
		runAtMs:       runAtMs,
		slotAtMs:      slotAtMs,
		intervalMs:    intervalMs,
		retryDelayMs:  retryDelayMs,
		leaseToken:    leaseToken,
		finishedToken: finishedToken,
	}, nil
}

func parseJobFromDocument(doc StoredDocument[Document]) (*parsedJob, error) {
	fields := make(jobFields, len(doc.Data))
	for k, v := range doc.Data {
		b, err := marshalJSON(v)
		if err != nil {
			return nil, jobsInvalidRecordError("Job document '" + doc.ID + "' does not match the jobs schema.")
		}
		fields[k] = json.RawMessage(b)
	}
	return parseJob(StoredDocument[jobFields]{
		ID:        doc.ID,
		CreatedAt: doc.CreatedAt,
		UpdatedAt: doc.UpdatedAt,
		Data:      fields,
	})
}

func newJobData(name string, payload json.RawMessage, runAtMs int64, intervalMs *int64, maxAttempts int, retryDelayMs int64, backoff JobBackoff) Document {
	var interval any
	if intervalMs != nil {
		interval = *intervalMs
	}
	return Document{
		"name":           name,
		"payload":        payload,
		"status":         string(JobStatusScheduled),
		"run_at":         runAtMs,
		"slot_at":        runAtMs,
		"due_at":         runAtMs,
		"interval_ms":    interval,
		"attempt":        0,
		"max_attempts":   maxAttempts,
		"retry_delay_ms": retryDelayMs,
		"backoff":        string(backoff),
		"lease_token":    nil,
		"lease_until":    nil,
		"worker_id":      nil,
		"finished_token": nil,
		"runs":           0,
		"last_error":     nil,
		"last_run_at":    nil,
		"completed_at":   nil,
	}
}

func missingJobFields(def *CollectionDefinition) []string {
	have := make(map[string]struct{}, len(def.Fields))
	for _, f := range def.Fields {
		have[f.Name] = struct{}{}
	}
	var missing []string
	for _, name := range requiredJobFields {
		if _, ok := have[name]; !ok {
			missing = append(missing, name)
		}
	}
	return missing
}

func joinRegionList(regions []string) string {
	if len(regions) == 0 {
		return "every region"
	}
	return "[" + strings.Join(regions, ", ") + "]"
}
