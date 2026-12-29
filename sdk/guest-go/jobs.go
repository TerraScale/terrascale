package ts

import "encoding/json"

type JobScheduleOptions struct {
	RunAt        string
	DelaySeconds *float64
	DedupeKey    string
	MaxAttempts  int
}

type JobScheduleResult struct {
	ID           string `json:"id"`
	DueAt        string `json:"dueAt"`
	Deduplicated bool   `json:"deduplicated"`
}

type JobCancelResult struct {
	ID               string `json:"id"`
	Cancelled        bool   `json:"cancelled"`
	AlreadyCancelled bool   `json:"alreadyCancelled"`
}

type JobRecord struct {
	ID          string          `json:"id"`
	Export      string          `json:"export"`
	Payload     json.RawMessage `json:"payload"`
	DueAt       string          `json:"dueAt"`
	State       string          `json:"state"`
	Attempts    int             `json:"attempts"`
	MaxAttempts int             `json:"maxAttempts"`
	CreatedAt   string          `json:"createdAt"`
	UpdatedAt   string          `json:"updatedAt"`
	DedupeKey   string          `json:"dedupeKey,omitempty"`
	LastError   string          `json:"lastError,omitempty"`
	FinishedAt  string          `json:"finishedAt,omitempty"`
}

type JobsClient struct{}

var Jobs = JobsClient{}

func (JobsClient) Schedule(export string, payload any, opts *JobScheduleOptions) (*JobScheduleResult, error) {
	fields := map[string]any{
		"export":  export,
		"payload": payload,
	}
	if opts != nil {
		if opts.RunAt != "" {
			fields["runAt"] = opts.RunAt
		}
		if opts.DelaySeconds != nil {
			fields["delaySeconds"] = *opts.DelaySeconds
		}
		if opts.DedupeKey != "" {
			fields["dedupeKey"] = opts.DedupeKey
		}
		if opts.MaxAttempts > 0 {
			fields["maxAttempts"] = opts.MaxAttempts
		}
	}
	res, _, err := callHost[JobScheduleResult](ModuleJobs, withOp("schedule", fields), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (j JobsClient) ScheduleAt(export string, payload any, runAtISO string, dedupeKey string) (*JobScheduleResult, error) {
	return j.Schedule(export, payload, &JobScheduleOptions{RunAt: runAtISO, DedupeKey: dedupeKey})
}

func (j JobsClient) ScheduleAfter(export string, payload any, delaySeconds float64, dedupeKey string) (*JobScheduleResult, error) {
	d := delaySeconds
	return j.Schedule(export, payload, &JobScheduleOptions{DelaySeconds: &d, DedupeKey: dedupeKey})
}

func (JobsClient) Cancel(id string) (*JobCancelResult, error) {
	res, _, err := callHost[JobCancelResult](ModuleJobs, withOp("cancel", map[string]any{"id": id}), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}

func (JobsClient) Get(id string) (*JobRecord, error) {
	res, _, err := callHost[JobRecord](ModuleJobs, withOp("get", map[string]any{"id": id}), nil)
	if err != nil {
		return nil, err
	}
	return &res, nil
}
