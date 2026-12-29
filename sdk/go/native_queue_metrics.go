package terrascale

import (
	"context"
	"net/http"
	"strconv"
)

type AnalyticsNodeCoverage struct {
	Node   string `json:"node"`
	Region string `json:"region"`
}

type AnalyticsMissingNode struct {
	Node   string `json:"node"`
	Region string `json:"region"`
	Since  string `json:"since"`
	Reason string `json:"reason"`
}

type AnalyticsCoverage struct {
	Complete bool                    `json:"complete"`
	Nodes    []AnalyticsNodeCoverage `json:"nodes"`
	Missing  []AnalyticsMissingNode  `json:"missing"`
}

type ProjectQueuesOptions struct {
	Limit    *int
	Cursor   string
	Database string
	Search   string
	Sort     string
}

type ProjectQueueEntry struct {
	Database         string   `json:"database"`
	Name             string   `json:"name"`
	Ready            int64    `json:"ready"`
	Delayed          int64    `json:"delayed"`
	InFlight         int64    `json:"inFlight"`
	Dead             int64    `json:"dead"`
	OldestReadyAgeMs *int64   `json:"oldestReadyAgeMs,omitempty"`
	LastReceivedAt   string   `json:"lastReceivedAt,omitempty"`
	Sent24h          int64    `json:"sent24h"`
	Received24h      int64    `json:"received24h"`
	Acknowledged24h  int64    `json:"acknowledged24h"`
	Retried24h       int64    `json:"retried24h"`
	LeasesExpired24h int64    `json:"leasesExpired24h"`
	DeadLettered24h  int64    `json:"deadLettered24h"`
	Replayed24h      int64    `json:"replayed24h"`
	Purged24h        int64    `json:"purged24h"`
	BytesSent24h     int64    `json:"bytesSent24h"`
	WaitP95Ms        *float64 `json:"waitP95Ms,omitempty"`
	ProcessP95Ms     *float64 `json:"processP95Ms,omitempty"`
	ObservedAt       string   `json:"observedAt"`
	SentHourly24h    []int64  `json:"sentHourly24h,omitempty"`
}

type ProjectQueueOther struct {
	Sent24h         int64 `json:"sent24h"`
	Acknowledged24h int64 `json:"acknowledged24h"`
	DeadLettered24h int64 `json:"deadLettered24h"`
	Ready           int64 `json:"ready"`
	Delayed         int64 `json:"delayed"`
	InFlight        int64 `json:"inFlight"`
	Dead            int64 `json:"dead"`
}

type ProjectQueuesPage struct {
	ProjectID  string              `json:"projectId"`
	Queues     []ProjectQueueEntry `json:"queues"`
	NextCursor string              `json:"nextCursor,omitempty"`
	ObservedAt string              `json:"observedAt,omitempty"`
	Coverage   *AnalyticsCoverage  `json:"coverage,omitempty"`
	Other      *ProjectQueueOther  `json:"other,omitempty"`
}

type QueuePercentiles struct {
	P50Ms   *float64 `json:"p50Ms,omitempty"`
	P95Ms   *float64 `json:"p95Ms,omitempty"`
	P99Ms   *float64 `json:"p99Ms,omitempty"`
	Samples int64    `json:"samples"`
}

type QueueMetricTotals struct {
	Sent          int64            `json:"sent"`
	Received      int64            `json:"received"`
	Acknowledged  int64            `json:"acknowledged"`
	Retried       int64            `json:"retried"`
	LeasesExpired int64            `json:"leasesExpired"`
	DeadLettered  int64            `json:"deadLettered"`
	Replayed      int64            `json:"replayed"`
	Purged        int64            `json:"purged"`
	BytesSent     int64            `json:"bytesSent"`
	WaitMs        QueuePercentiles `json:"waitMs"`
	ProcessMs     QueuePercentiles `json:"processMs"`
}

type QueueMetricsSeriesPoint struct {
	BucketStart      string           `json:"bucketStart"`
	Sent             int64            `json:"sent"`
	Received         int64            `json:"received"`
	Acknowledged     int64            `json:"acknowledged"`
	Retried          int64            `json:"retried"`
	LeasesExpired    int64            `json:"leasesExpired"`
	DeadLettered     int64            `json:"deadLettered"`
	Replayed         int64            `json:"replayed"`
	Purged           int64            `json:"purged"`
	BytesSent        int64            `json:"bytesSent"`
	Ready            int64            `json:"ready"`
	Delayed          int64            `json:"delayed"`
	InFlight         int64            `json:"inFlight"`
	Dead             int64            `json:"dead"`
	OldestReadyAgeMs *int64           `json:"oldestReadyAgeMs,omitempty"`
	LastReceivedAt   string           `json:"lastReceivedAt,omitempty"`
	WaitMs           QueuePercentiles `json:"waitMs"`
	ProcessMs        QueuePercentiles `json:"processMs"`
}

type QueueRankingItem struct {
	Database      string   `json:"database"`
	Name          string   `json:"name"`
	Sent          int64    `json:"sent"`
	Acknowledged  int64    `json:"acknowledged"`
	Retried       int64    `json:"retried"`
	LeasesExpired int64    `json:"leasesExpired"`
	DeadLettered  int64    `json:"deadLettered"`
	BytesSent     int64    `json:"bytesSent"`
	WaitP95Ms     *float64 `json:"waitP95Ms,omitempty"`
	ProcessP95Ms  *float64 `json:"processP95Ms,omitempty"`
	Ready         int64    `json:"ready"`
	Dead          int64    `json:"dead"`
}

type ProjectQueueMetricsOptions struct {
	Range    string
	Database string
}

type ProjectQueueMetrics struct {
	ProjectID        string                    `json:"projectId"`
	Range            string                    `json:"range"`
	Database         string                    `json:"database,omitempty"`
	ObservedAt       string                    `json:"observedAt,omitempty"`
	Totals           QueueMetricTotals         `json:"totals"`
	PreviousTotals   QueueMetricTotals         `json:"previousTotals"`
	Series           []QueueMetricsSeriesPoint `json:"series"`
	TopByVolume      []QueueRankingItem        `json:"topByVolume"`
	TopByFailures    []QueueRankingItem        `json:"topByFailures"`
	TopByWaitingTime []QueueRankingItem        `json:"topByWaitingTime"`
	Coverage         *AnalyticsCoverage        `json:"coverage,omitempty"`
}

type QueueMetrics struct {
	ProjectID      string                    `json:"projectId"`
	Database       string                    `json:"database"`
	Queue          string                    `json:"queue"`
	Range          string                    `json:"range"`
	ObservedAt     string                    `json:"observedAt,omitempty"`
	Totals         QueueMetricTotals         `json:"totals"`
	PreviousTotals QueueMetricTotals         `json:"previousTotals"`
	Series         []QueueMetricsSeriesPoint `json:"series"`
	Coverage       *AnalyticsCoverage        `json:"coverage,omitempty"`
}

type QueueErrorGroup struct {
	Signature        string `json:"signature"`
	Count            int    `json:"count"`
	FirstSeenAt      string `json:"firstSeenAt"`
	LastSeenAt       string `json:"lastSeenAt"`
	ExampleMessageID string `json:"exampleMessageId"`
	ExampleError     string `json:"exampleError,omitempty"`
}

type QueueErrors struct {
	ProjectID string            `json:"projectId"`
	Database  string            `json:"database"`
	Queue     string            `json:"queue"`
	Scanned   int               `json:"scanned"`
	Truncated bool              `json:"truncated"`
	Groups    []QueueErrorGroup `json:"groups"`
}

func (c *Client) ListProjectQueues(ctx context.Context, opts *ProjectQueuesOptions) (*ProjectQueuesPage, error) {
	return listProjectQueues(ctx, c.t, "/queues", opts)
}

func (p *ProjectsClient) ListQueues(ctx context.Context, projectID string, opts *ProjectQueuesOptions) (*ProjectQueuesPage, error) {
	path, err := scopedPath(projectID, "queues")
	if err != nil {
		return nil, err
	}
	return listProjectQueues(ctx, p.t, path, opts)
}

func listProjectQueues(ctx context.Context, t *transport, path string, opts *ProjectQueuesOptions) (*ProjectQueuesPage, error) {
	var q queryParams
	if opts != nil {
		if opts.Limit != nil {
			if *opts.Limit < 1 || *opts.Limit > 100 {
				return nil, validationError("limit must be between 1 and 100.")
			}
			q.addInt("limit", opts.Limit)
		}
		if opts.Cursor != "" {
			q.add("cursor", opts.Cursor)
		}
		if opts.Database != "" {
			q.add("database", opts.Database)
		}
		if opts.Search != "" {
			q.add("search", opts.Search)
		}
		if opts.Sort != "" {
			switch opts.Sort {
			case "problems", "depth", "throughput", "failures", "name":
				q.add("sort", opts.Sort)
			default:
				return nil, validationError("sort must be one of problems, depth, throughput, failures or name.")
			}
		}
	}
	return fetchJSON[ProjectQueuesPage](ctx, t, &call{method: http.MethodGet, path: path, query: &q})
}

func (c *Client) GetProjectQueueMetrics(ctx context.Context, opts *ProjectQueueMetricsOptions) (*ProjectQueueMetrics, error) {
	return getProjectQueueMetrics(ctx, c.t, "/queue-metrics", opts)
}

func (p *ProjectsClient) GetQueueMetrics(ctx context.Context, projectID string, opts *ProjectQueueMetricsOptions) (*ProjectQueueMetrics, error) {
	path, err := scopedPath(projectID, "queue-metrics")
	if err != nil {
		return nil, err
	}
	return getProjectQueueMetrics(ctx, p.t, path, opts)
}

func getProjectQueueMetrics(ctx context.Context, t *transport, path string, opts *ProjectQueueMetricsOptions) (*ProjectQueueMetrics, error) {
	var q queryParams
	if opts != nil {
		if opts.Range != "" {
			q.add("range", opts.Range)
		}
		if opts.Database != "" {
			q.add("database", opts.Database)
		}
	}
	return fetchJSON[ProjectQueueMetrics](ctx, t, &call{method: http.MethodGet, path: path, query: &q})
}

func (q *NativeQueue) Metrics(ctx context.Context, rangeStr string) (*QueueMetrics, error) {
	path, err := q.path("metrics")
	if err != nil {
		return nil, err
	}
	var params queryParams
	if rangeStr != "" {
		params.add("range", rangeStr)
	}
	return fetchJSON[QueueMetrics](ctx, q.db.t, &call{method: http.MethodGet, path: path, query: &params})
}

func (q *NativeQueue) Errors(ctx context.Context) (*QueueErrors, error) {
	path, err := q.path("errors")
	if err != nil {
		return nil, err
	}
	return fetchJSON[QueueErrors](ctx, q.db.t, &call{method: http.MethodGet, path: path})
}

func validateQueueReplayIDs(ids []string) error {
	if len(ids) == 0 || len(ids) > MaxQueueReplayIDs {
		return validationError("ids must contain 1 to " + strconv.Itoa(MaxQueueReplayIDs) + " message IDs.")
	}
	for i := range ids {
		if ids[i] == "" {
			return validationError("ids must not contain empty message IDs.")
		}
	}
	return nil
}
