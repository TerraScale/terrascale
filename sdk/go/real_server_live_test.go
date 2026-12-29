package terrascale

import (
	"bytes"
	"context"
	"fmt"
	"net/http"
	"slices"
	"sync"
	"sync/atomic"
	"testing"
	"time"
)

func TestRealServerSubscribeSSE(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "sse")
	notes := db.Collection("notes")
	if _, err := db.CreateCollection(ctx, CreateCollectionRequest{Name: "notes", Mode: ModeSchemaless}); err != nil {
		t.Fatalf("CreateCollection: %v", err)
	}

	subCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	var opened atomic.Bool
	sub, err := notes.Subscribe(subCtx, &SubscribeOptions{
		OnOpen: func() { opened.Store(true) },
	})
	if err != nil {
		t.Fatalf("Subscribe: %v", err)
	}

	eventsCh := make(chan CollectionChangeEvent[Document], 16)
	errCh := make(chan error, 1)
	go func() {
		for ev, evErr := range sub.Events() {
			if evErr != nil {
				errCh <- evErr
				return
			}
			eventsCh <- ev
		}
		errCh <- nil
	}()

	select {
	case <-sub.Ready():
	case err := <-errCh:
		t.Fatalf("subscription exited before ready: %v", err)
	case <-time.After(10 * time.Second):
		t.Fatal("timed out waiting for SSE Ready")
	}
	if !opened.Load() {
		t.Fatal("expected OnOpen to have fired before Ready")
	}

	doc, err := notes.Insert(ctx, Document{"text": "first"})
	if err != nil {
		t.Fatalf("Insert: %v", err)
	}
	if _, err := notes.Update(ctx, doc.ID, Patch{"text": "second"}, nil); err != nil {
		t.Fatalf("Update: %v", err)
	}
	if _, err := notes.Delete(ctx, doc.ID, nil); err != nil {
		t.Fatalf("Delete: %v", err)
	}

	var seen []ChangeEventType
	deadline := time.After(10 * time.Second)
	for len(seen) < 3 {
		select {
		case ev := <-eventsCh:
			if ev.DocumentID == doc.ID {
				seen = append(seen, ev.EventType)
			}
		case err := <-errCh:
			t.Fatalf("subscription stopped early after %v: %v", seen, err)
		case <-deadline:
			t.Fatalf("timed out waiting for SSE events, got %v", seen)
		}
	}
	if !slices.Equal(seen, []ChangeEventType{EventInsert, EventUpdate, EventDelete}) {
		t.Fatalf("unexpected SSE event sequence: %v", seen)
	}
	cancel()
}

func TestRealServerWatchTyped(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "watch")

	type taskDoc struct {
		Title string `json:"title"`
		Done  bool   `json:"done"`
	}
	if _, err := db.CreateCollection(ctx, CreateCollectionRequest{Name: "tasks", Mode: ModeSchemaless}); err != nil {
		t.Fatalf("CreateCollection: %v", err)
	}
	tasks := CollectionOf[taskDoc](db, "tasks")
	if _, err := tasks.Upsert(ctx, "t1", taskDoc{Title: "initial", Done: false}, nil); err != nil {
		t.Fatalf("Upsert t1: %v", err)
	}

	watchCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	lq, err := tasks.WatchTyped(watchCtx, tasks.Query().WhereEq("done", false).SortAsc("title"), nil)
	if err != nil {
		t.Fatalf("WatchTyped: %v", err)
	}
	defer lq.Close()

	snapCh := make(chan *LiveSnapshotOf[taskDoc], 32)
	go func() {
		for snap, snapErr := range lq.Snapshots(watchCtx) {
			if snapErr != nil {
				return
			}
			snapCh <- snap
		}
	}()

	waitForSnap := func(label string, pred func(*LiveSnapshotOf[taskDoc]) bool) *LiveSnapshotOf[taskDoc] {
		t.Helper()
		timer := time.NewTimer(10 * time.Second)
		defer timer.Stop()
		for {
			select {
			case snap := <-snapCh:
				if pred(snap) {
					return snap
				}
			case <-timer.C:
				t.Fatalf("timed out waiting for %s; last=%+v", label, lq.Snapshot())
			}
		}
	}

	initSnap := waitForSnap("initial snapshot", func(s *LiveSnapshotOf[taskDoc]) bool {
		return s.Ready && len(s.Items) == 1 && s.Items[0].ID == "t1"
	})
	if initSnap.Items[0].Data.Title != "initial" {
		t.Fatalf("unexpected initial title: %q", initSnap.Items[0].Data.Title)
	}

	if _, err := tasks.Upsert(ctx, "t2", taskDoc{Title: "second", Done: false}, nil); err != nil {
		t.Fatalf("Upsert t2: %v", err)
	}
	waitForSnap("insert t2", func(s *LiveSnapshotOf[taskDoc]) bool {
		return len(s.Items) == 2 && s.Items[1].ID == "t2"
	})

	if _, err := tasks.Update(ctx, "t1", Patch{"done": true}, nil); err != nil {
		t.Fatalf("Update t1: %v", err)
	}
	waitForSnap("remove t1 from filtered view", func(s *LiveSnapshotOf[taskDoc]) bool {
		return len(s.Items) == 1 && s.Items[0].ID == "t2"
	})
}

func TestRealServerLiveSessionAndCache(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "livesess")

	if _, err := db.CreateCollection(ctx, CreateCollectionRequest{
		Name: "notes",
		Mode: ModeHybrid,
		Fields: []FieldDefinition{
			ToFieldDefinition("text", Text().Searchable()),
			ToFieldDefinition("group", Text()),
			ToFieldDefinition("score", Whole()),
		},
	}); err != nil {
		t.Fatalf("CreateCollection: %v", err)
	}

	sessCtx, cancel := context.WithCancel(ctx)
	defer cancel()
	sess := db.Live(&LiveSessionOptions{Context: sessCtx})
	defer sess.Close()

	qHandle, err := sess.Query("notes", &LiveQueryOptions{Sort: []SortSpec{{Field: "score", Direction: Asc}}})
	if err != nil {
		t.Fatalf("sess.Query: %v", err)
	}
	docHandle, err := sess.Doc("notes", "d1", nil)
	if err != nil {
		t.Fatalf("sess.Doc: %v", err)
	}
	aggHandle, err := sess.Aggregate("notes", LiveAggregateOptions{
		GroupBy: []string{"group"},
		Metrics: []AggregateMetric{Metric("cnt", AggCount, "")},
	})
	if err != nil {
		t.Fatalf("sess.Aggregate: %v", err)
	}
	searchHandle, err := sess.Search("notes", "hello", nil)
	if err != nil {
		t.Fatalf("sess.Search: %v", err)
	}

	waitHandle := func(label string, h *LiveQuery, pred func(*LiveSnapshot) bool) {
		t.Helper()
		ch, stop := h.Changes()
		defer stop()
		timer := time.NewTimer(10 * time.Second)
		defer timer.Stop()
		for {
			if pred(h.Get()) {
				return
			}
			select {
			case <-ch:
			case <-timer.C:
				t.Fatalf("timed out waiting for %s; snap=%+v", label, h.Get())
			}
		}
	}

	waitHandle("initial query live", qHandle, func(s *LiveSnapshot) bool {
		return s.Status == LiveStatusLive
	})

	ins := sess.Mutate().Insert(ctx, "notes", Document{"text": "hello world", "group": "g1", "score": 5}, &LiveInsertOptions{ID: "d1"})
	if _, err := ins.WaitSettled(ctx); err != nil {
		t.Fatalf("WaitSettled insert: %v", err)
	}
	waitHandle("doc d1 loaded", docHandle, func(s *LiveSnapshot) bool {
		_, ok := s.Row("d1")
		return ok
	})
	waitHandle("search sees hello", searchHandle, func(s *LiveSnapshot) bool {
		_, ok := s.Row("d1")
		return ok
	})
	waitHandle("agg sees g1", aggHandle, func(s *LiveSnapshot) bool {
		return len(s.AggregateRows) == 1 && s.AggregateRows[0]["group"] == "g1"
	})

	upd := sess.Mutate().Update(ctx, "notes", "d1", Patch{"score": 10}, nil)
	if _, err := upd.WaitSettled(ctx); err != nil {
		t.Fatalf("WaitSettled update: %v", err)
	}
	waitHandle("doc d1 updated", docHandle, func(s *LiveSnapshot) bool {
		r, ok := s.Row("d1")
		return ok && fmt.Sprint(r.Data["score"]) == "10"
	})

	del := sess.Mutate().Delete(ctx, "notes", "d1")
	if _, err := del.WaitSettled(ctx); err != nil {
		t.Fatalf("WaitSettled delete: %v", err)
	}
	waitHandle("query empty after delete", qHandle, func(s *LiveSnapshot) bool {
		return len(s.Items) == 0
	})

	cache := NewLiveQueryCache(db, &LiveCacheOptions{
		LiveSessionOptions: LiveSessionOptions{Context: sessCtx},
		Grace:              500 * time.Millisecond,
	})
	defer cache.Close()
	sub1 := cache.AcquireQuery("notes", &LiveQueryOptions{Limit: Int(10)}, "")
	release1 := sub1.Retain()
	defer release1()
	sub2 := cache.AcquireQuery("notes", &LiveQueryOptions{Limit: Int(10)}, "")
	if sub1.Key() != sub2.Key() || sub1.Handle() != sub2.Handle() {
		t.Fatalf("expected cache dedup for identical query")
	}
	if handles := cache.QueryHandles("notes"); len(handles) != 1 {
		t.Fatalf("expected 1 cached handle, got %d", len(handles))
	}
	cache.Close()
	if !cache.Closed() {
		t.Fatal("expected cache closed")
	}
}

func TestRealServerQueues(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "queues")

	type mailJob struct {
		To string `json:"to"`
	}
	qc, err := db.Queues(&QueueOptions{
		Collection:     "q_msgs",
		MaxAttempts:    3,
		RetryBaseDelay: Ptr(time.Duration(0)),
		ConsumerID:     "go-e2e-worker",
	})
	if err != nil {
		t.Fatalf("db.Queues: %v", err)
	}
	ready, err := qc.Ensure(ctx)
	if err != nil || !ready.Created {
		t.Fatalf("Ensure: (%+v, %v)", ready, err)
	}
	q, err := QueueOf[mailJob](qc, "emails")
	if err != nil {
		t.Fatalf("QueueOf: %v", err)
	}

	e1, err := q.Enqueue(ctx, mailJob{To: "a@example.com"}, &EnqueueOptions{IdempotencyKey: "k1"})
	if err != nil || e1.Duplicate {
		t.Fatalf("Enqueue e1: (%+v, %v)", e1, err)
	}
	dup, err := q.Enqueue(ctx, mailJob{To: "a@example.com"}, &EnqueueOptions{IdempotencyKey: "k1"})
	if err != nil || !dup.Duplicate || dup.ID != e1.ID {
		t.Fatalf("Enqueue duplicate: (%+v, %v)", dup, err)
	}

	if cnt, err := q.Count(ctx, QueueReady); err != nil || cnt != 1 {
		t.Fatalf("Count ready: (%d, %v)", cnt, err)
	}
	lease, err := q.Lease(ctx, 5*time.Second)
	if err != nil || lease == nil || lease.Payload.To != "a@example.com" {
		t.Fatalf("Lease: (%+v, %v)", lease, err)
	}
	extended, err := q.ExtendLease(ctx, lease, 10*time.Second)
	if err != nil || extended.Version == lease.Version {
		t.Fatalf("ExtendLease: (%+v, %v)", extended, err)
	}
	zero := time.Duration(0)
	retried, err := q.Retry(ctx, extended, "transient", &zero)
	if err != nil || retried.DeadLettered {
		t.Fatalf("Retry: (%+v, %v)", retried, err)
	}

	lease2, err := q.Lease(ctx, 5*time.Second)
	if err != nil || lease2 == nil || lease2.Attempt != 2 {
		t.Fatalf("Lease after retry: (%+v, %v)", lease2, err)
	}
	if _, err := q.DeadLetter(ctx, lease2, "bad address"); err != nil {
		t.Fatalf("DeadLetter: %v", err)
	}
	dlq, err := q.ListDeadLetters(ctx, 10, "")
	if err != nil || len(dlq.Items) != 1 || dlq.Items[0].LastError != "bad address" {
		t.Fatalf("ListDeadLetters: (%+v, %v)", dlq, err)
	}
	if _, err := q.Requeue(ctx, &dlq.Items[0], 0); err != nil {
		t.Fatalf("Requeue: %v", err)
	}

	lease3, err := q.Lease(ctx, 5*time.Second)
	if err != nil || lease3 == nil {
		t.Fatalf("Lease after requeue: (%+v, %v)", lease3, err)
	}
	acked, err := q.Ack(ctx, lease3)
	if err != nil || !acked.Retained {
		t.Fatalf("Ack: (%+v, %v)", acked, err)
	}
	if cnt, err := q.Count(ctx, QueueDone); err != nil || cnt != 1 {
		t.Fatalf("Count done: (%d, %v)", cnt, err)
	}
	if _, err := q.PurgeCompleted(ctx, 0); err != nil {
		t.Fatalf("PurgeCompleted: %v", err)
	}
	if cnt, err := q.Count(ctx, QueueDone); err != nil || cnt != 0 {
		t.Fatalf("Count done after purge: (%d, %v)", cnt, err)
	}

	if _, err := q.Enqueue(ctx, mailJob{To: "del@example.com"}, nil); err != nil {
		t.Fatalf("Enqueue for dead-letter delete: %v", err)
	}
	lease4, err := q.Lease(ctx, 5*time.Second)
	if err != nil || lease4 == nil {
		t.Fatalf("Lease4: (%+v, %v)", lease4, err)
	}
	if _, err := q.DeadLetter(ctx, lease4, "drop"); err != nil {
		t.Fatalf("DeadLetter4: %v", err)
	}
	dlq2, err := q.ListDeadLetters(ctx, 10, "")
	if err != nil || len(dlq2.Items) != 1 {
		t.Fatalf("ListDeadLetters2: (%+v, %v)", dlq2, err)
	}
	if err := q.DeleteDeadLetter(ctx, &dlq2.Items[0]); err != nil {
		t.Fatalf("DeleteDeadLetter: %v", err)
	}
}

func TestRealServerJobs(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "jobs")

	base := time.Now().UTC().Truncate(time.Second)
	var mu sync.Mutex
	now := base
	clock := func() time.Time {
		mu.Lock()
		defer mu.Unlock()
		return now
	}
	advance := func(d time.Duration) {
		mu.Lock()
		now = now.Add(d)
		mu.Unlock()
	}

	jq := db.Jobs(&JobsOptions{Collection: "e2e_jobs", Now: clock})
	setup, err := jq.Setup(ctx)
	if err != nil {
		t.Fatalf("Jobs.Setup: %v", err)
	}
	if !setup.Created || setup.Region == "" {
		t.Fatalf("unexpected setup result: %+v", setup)
	}

	type jobPayload struct {
		Label string `json:"label"`
	}
	zero := time.Duration(0)
	jNow, err := jq.Schedule(ctx, "work", jobPayload{Label: "now"}, &JobScheduleOptions{MaxAttempts: 2, RetryDelay: &zero})
	if err != nil {
		t.Fatalf("Schedule: %v", err)
	}
	jAfter, err := jq.After(ctx, 5*time.Second, "work", jobPayload{Label: "after"}, nil)
	if err != nil {
		t.Fatalf("After: %v", err)
	}
	jAt, err := jq.At(ctx, base.Add(10*time.Second), "work", jobPayload{Label: "at"}, nil)
	if err != nil {
		t.Fatalf("At: %v", err)
	}
	jEvery, err := jq.Every(ctx, 10*time.Second, "tick", jobPayload{Label: "every"}, &JobScheduleOptions{StartAt: Ptr(base)})
	if err != nil {
		t.Fatalf("Every: %v", err)
	}
	jCancel, err := jq.Schedule(ctx, "work", jobPayload{Label: "cancel-me"}, nil)
	if err != nil {
		t.Fatalf("Schedule cancel: %v", err)
	}
	if cancelled, err := jq.Cancel(ctx, jCancel.ID); err != nil || cancelled.Status != JobStatusCancelled {
		t.Fatalf("Cancel: (%+v, %v)", cancelled, err)
	}
	if removed, err := jq.Remove(ctx, jAt.ID); err != nil || !removed {
		t.Fatalf("Remove: (%v, %v)", removed, err)
	}
	if got, err := jq.Get(ctx, jNow.ID); err != nil || got == nil || got.ID != jNow.ID {
		t.Fatalf("Get jNow: (%+v, %v)", got, err)
	}
	page, err := jq.List(ctx, &ListJobsOptions{Limit: 10})
	if err != nil || len(page.Items) < 3 {
		t.Fatalf("List: (%+v, %v)", page, err)
	}

	var failedOnce atomic.Bool
	var workRuns atomic.Int32
	var tickRuns atomic.Int32
	worker := jq.Worker(JobHandlers{
		"work": TypedJobHandler(func(ctx context.Context, p jobPayload, job *JobContext) error {
			if p.Label == "now" && failedOnce.CompareAndSwap(false, true) {
				return fmt.Errorf("retry once")
			}
			workRuns.Add(1)
			return nil
		}),
		"tick": TypedJobHandler(func(ctx context.Context, p jobPayload, job *JobContext) error {
			tickRuns.Add(1)
			return nil
		}),
	}, &JobWorkerOptions{
		WorkerID:    "go-e2e-job-worker",
		Poll:        100 * time.Millisecond,
		Concurrency: 2,
		Now:         clock,
	})

	rep1, err := worker.RunOnce(ctx, clock())
	if err != nil {
		t.Fatalf("RunOnce 1: %v", err)
	}
	if rep1.Claimed < 2 {
		t.Fatalf("expected at least 2 claimed jobs, got %+v", rep1)
	}
	rep2, err := worker.RunOnce(ctx, clock())
	if err != nil {
		t.Fatalf("RunOnce 2: %v", err)
	}
	if rep2.Claimed != 1 || workRuns.Load() != 1 || tickRuns.Load() != 1 {
		t.Fatalf("unexpected after retry: rep2=%+v work=%d tick=%d", rep2, workRuns.Load(), tickRuns.Load())
	}

	afterRec, err := jq.Get(ctx, jAfter.ID)
	if err != nil || afterRec == nil || afterRec.Status != JobStatusScheduled {
		t.Fatalf("expected jAfter still scheduled, got (%+v, %v)", afterRec, err)
	}
	everyRec, err := jq.Get(ctx, jEvery.ID)
	if err != nil || everyRec == nil || everyRec.Status != JobStatusScheduled || everyRec.Runs != 1 {
		t.Fatalf("expected jEvery rescheduled with runs=1, got (%+v, %v)", everyRec, err)
	}

	advance(10 * time.Second)
	runCtx, stopRun := context.WithTimeout(ctx, 2*time.Second)
	defer stopRun()
	done := make(chan *JobRunSummary, 1)
	go func() {
		summary, _ := worker.Run(runCtx)
		done <- summary
	}()
	deadline := time.After(2 * time.Second)
	for workRuns.Load() < 2 || tickRuns.Load() < 2 {
		select {
		case <-deadline:
			t.Fatalf("worker.Run did not complete jobs: work=%d tick=%d", workRuns.Load(), tickRuns.Load())
		default:
			time.Sleep(25 * time.Millisecond)
		}
	}
	stopRun()
	if summary := <-done; summary == nil || summary.Claimed < 2 {
		t.Fatalf("unexpected worker.Run summary: %+v", summary)
	}
}

func TestRealServerFiles(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	files := client.Files("")
	bucketName := uniqueRealName("go_e2e_bucket")

	if _, err := files.CreateBucket(ctx, bucketName); err != nil {
		if isLocalFeatureUnavailable(err) {
			t.Skipf("files unavailable on local server: %v", err)
		}
		t.Fatalf("CreateBucket: %v", err)
	}
	bucket := files.Bucket(bucketName)
	t.Cleanup(func() {
		cleanCtx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		_, _ = bucket.Drop(cleanCtx)
	})

	payload := []byte("hello terrascale files 0123456789")
	if _, err := bucket.PutBytes(ctx, "dir/hello.txt", payload, &PutObjectOptions{ContentType: "text/plain"}); err != nil {
		t.Fatalf("PutBytes: %v", err)
	}
	var progressCalls int
	streamData := bytes.Repeat([]byte("abcde"), 200)
	if _, err := bucket.Put(ctx, "dir/stream.bin", bytes.NewReader(streamData), &PutObjectOptions{
		ContentType: "application/octet-stream",
		Size:        int64(len(streamData)),
		OnProgress: func(transferred, total int64) {
			if transferred > 0 {
				progressCalls++
			}
		},
	}); err != nil {
		t.Fatalf("Put stream: %v", err)
	}
	if progressCalls == 0 {
		t.Fatal("expected OnProgress callbacks")
	}

	meta, err := bucket.Head(ctx, "dir/hello.txt", nil)
	if err != nil || meta.ContentLength != int64(len(payload)) {
		t.Fatalf("Head: (%+v, %v)", meta, err)
	}
	dl, err := bucket.Get(ctx, "dir/hello.txt", &GetObjectOptions{VerifySHA256: true})
	if err != nil {
		t.Fatalf("Get VerifySHA256: %v", err)
	}
	got, err := dl.Bytes()
	if err != nil || !bytes.Equal(got, payload) {
		t.Fatalf("Get bytes mismatch: len=%d err=%v", len(got), err)
	}

	ranged, err := bucket.Get(ctx, "dir/hello.txt", &GetObjectOptions{Range: RangeBetween(0, 4)})
	if err != nil {
		t.Fatalf("Get range: %v", err)
	}
	rangeBytes, err := ranged.Bytes()
	if err != nil || !ranged.Partial || string(rangeBytes) != "hello" {
		t.Fatalf("Get range got partial=%v text=%q err=%v", ranged.Partial, string(rangeBytes), err)
	}

	if meta.ETag != "" {
		notMod, err := bucket.Get(ctx, "dir/hello.txt", &GetObjectOptions{IfNoneMatch: meta.ETag})
		if err != nil || !notMod.NotModified || notMod.Status != http.StatusNotModified {
			t.Fatalf("IfNoneMatch expected 304, got (%+v, %v)", notMod, err)
		}
	}

	objs, err := bucket.List(ctx, &ListObjectsOptions{Prefix: "dir/"})
	if err != nil || len(objs) != 2 {
		t.Fatalf("List: (%+v, %v)", objs, err)
	}
	if _, err := bucket.Delete(ctx, "dir/hello.txt"); err != nil {
		t.Fatalf("Delete hello.txt: %v", err)
	}
	if _, err := bucket.Delete(ctx, "dir/stream.bin"); err != nil {
		t.Fatalf("Delete stream.bin: %v", err)
	}
}

func TestRealServerReadPerfStack(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, func(o *ClientOptions) {
		o.ReadBatching = &ReadBatchingOptions{Window: 15 * time.Millisecond, MaxBatchSize: 10}
		o.ReadCache = &ReadCacheOptions{Enabled: true, DefaultTTL: 5 * time.Second}
		o.Diagnostics = &ReadDiagnosticsOptions{CostPerMillionRequestsCents: 50}
		o.ForwardBookmarks = Bool(false)
	})
	db := createRealDB(t, client, "readperf")
	coll := db.Collection("docs")
	if _, err := db.CreateCollection(ctx, CreateCollectionRequest{Name: "docs", Mode: ModeSchemaless}); err != nil {
		t.Fatalf("CreateCollection: %v", err)
	}
	for i := range 3 {
		if _, err := coll.Upsert(ctx, fmt.Sprintf("d%d", i), Document{"n": i}, nil); err != nil {
			t.Fatalf("Upsert d%d: %v", i, err)
		}
	}
	client.ResetReadDiagnostics()

	var wg sync.WaitGroup
	errs := make(chan error, 4)
	for _, id := range []string{"d0", "d1", "d2", "d0"} {
		wg.Add(1)
		go func(docID string) {
			defer wg.Done()
			doc, err := coll.Get(ctx, docID, nil)
			if err != nil {
				errs <- err
				return
			}
			if doc == nil || doc.ID != docID {
				errs <- fmt.Errorf("unexpected doc for %s: %+v", docID, doc)
			}
		}(id)
	}
	wg.Wait()
	close(errs)
	for err := range errs {
		t.Fatalf("batched get: %v", err)
	}
	client.FlushReadBatches()

	snapAfterBatch := client.ReadDiagnostics()
	if snapAfterBatch.BatchExecutions < 1 {
		t.Fatalf("expected >= 1 client batch execution, got %+v", snapAfterBatch)
	}

	if _, err := coll.Update(ctx, "d0", Patch{"n": 99}, nil); err != nil {
		t.Fatalf("Update d0: %v", err)
	}
	got, err := coll.Get(ctx, "d0", nil)
	if err != nil {
		t.Fatalf("Get d0 after update: %v", err)
	}
	if fmt.Sprint(got.Data["n"]) != "99" {
		t.Fatalf("expected updated n=99 after cache invalidation, got %v", got.Data["n"])
	}
	if err := client.ClearReadCache(ctx); err != nil {
		t.Fatalf("ClearReadCache: %v", err)
	}
}
