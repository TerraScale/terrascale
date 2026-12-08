package terrascale

import (
	"context"
	"crypto/rand"
	"sync"
	"time"
)

type LiveMutationKind string

const (
	LiveMutationInsert LiveMutationKind = "insert"
	LiveMutationUpdate LiveMutationKind = "update"
	LiveMutationUpsert LiveMutationKind = "upsert"
	LiveMutationDelete LiveMutationKind = "delete"
)

type LiveMutationStatus string

const (
	LiveMutationPending LiveMutationStatus = "pending"
	LiveMutationWritten LiveMutationStatus = "written"
	LiveMutationStale   LiveMutationStatus = "stale"
	LiveMutationSettled LiveMutationStatus = "settled"
	LiveMutationFailed  LiveMutationStatus = "failed"
)

type InsertPosition func(items []*LiveRow) int

func InsertAtStart(items []*LiveRow) int { return 0 }

func InsertAtEnd(items []*LiveRow) int { return len(items) }

type LiveInsertOptions struct {
	ID   string
	Into []*LiveQuery
	At   InsertPosition
}

type LiveUpsertOptions struct {
	Into []*LiveQuery
	At   InsertPosition
}

type LiveUpdateOptions struct {
	Unset []string
}

type LiveWriteResult struct {
	Document *StoredDocument[Document]
	Deleted  *DeletedResponse
}

type LiveMutations interface {
	Insert(ctx context.Context, collection string, data Document, opts *LiveInsertOptions) *LiveMutation
	Update(ctx context.Context, collection, id string, patch Patch, opts *LiveUpdateOptions) *LiveMutation
	Upsert(ctx context.Context, collection, id string, data Document, opts *LiveUpsertOptions) *LiveMutation
	Delete(ctx context.Context, collection, id string) *LiveMutation
}

type liveHooks struct {
	onWritten func(*LiveMutation)
	onSettled func(*LiveMutation)
}

type LiveMutation struct {
	id         string
	kind       LiveMutationKind
	collection string
	patch      Patch
	unset      []string
	row        *LiveRow
	body       Document
	into       map[*liveStore]struct{}
	at         InsertPosition
	hooks      *liveHooks
	written    chan struct{}
	settled    chan struct{}
	timer      *time.Timer
	cleared    []*liveStore
	done       bool

	mu        sync.Mutex
	status    LiveMutationStatus
	bookmark  string
	parsed    ParsedBookmark
	parsedOK  bool
	result    LiveWriteResult
	hasResult bool
	writeErr  *SdkError
	settleErr *SdkError
}

func newLiveMutation(kind LiveMutationKind, collection, id string, hooks *liveHooks) *LiveMutation {
	return &LiveMutation{
		id:         id,
		kind:       kind,
		collection: collection,
		hooks:      hooks,
		status:     LiveMutationPending,
		written:    make(chan struct{}),
		settled:    make(chan struct{}),
	}
}

func (m *LiveMutation) ID() string               { return m.id }
func (m *LiveMutation) Kind() LiveMutationKind   { return m.kind }
func (m *LiveMutation) Collection() string       { return m.collection }
func (m *LiveMutation) Written() <-chan struct{} { return m.written }
func (m *LiveMutation) Settled() <-chan struct{} { return m.settled }

func (m *LiveMutation) Status() LiveMutationStatus {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.status
}

func (m *LiveMutation) Bookmark() string {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.bookmark
}

func (m *LiveMutation) WaitWritten(ctx context.Context) (*LiveWriteResult, error) {
	if ctx == nil {
		ctx = context.Background()
	}
	select {
	case <-m.written:
	case <-ctx.Done():
		return nil, contextError(ctx, ctx.Err())
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.writeErr != nil {
		return nil, m.writeErr
	}
	res := m.result
	return &res, nil
}

func (m *LiveMutation) WaitSettled(ctx context.Context) (*LiveWriteResult, error) {
	if ctx == nil {
		ctx = context.Background()
	}
	select {
	case <-m.settled:
	case <-ctx.Done():
		return nil, contextError(ctx, ctx.Err())
	}
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.settleErr != nil {
		return nil, m.settleErr
	}
	res := m.result
	return &res, nil
}

func (m *LiveMutation) writtenOK() bool {
	m.mu.Lock()
	defer m.mu.Unlock()
	return m.hasResult && m.writeErr == nil
}

func (m *LiveMutation) creates(store *liveStore) bool {
	if m.kind != LiveMutationInsert && m.kind != LiveMutationUpsert {
		return false
	}
	_, ok := m.into[store]
	return ok
}

func (m *LiveMutation) clearedFor(store *liveStore) bool {
	for _, c := range m.cleared {
		if c == store {
			return true
		}
	}
	return false
}

func liveIntoSet(into []*LiveQuery) map[*liveStore]struct{} {
	if len(into) == 0 {
		return nil
	}
	set := make(map[*liveStore]struct{}, len(into))
	for _, q := range into {
		if q != nil {
			set[q.store] = struct{}{}
		}
	}
	return set
}

const crockfordAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"

var ulidState = struct {
	mu   sync.Mutex
	last int64
	rnd  [16]byte
}{last: -1}

func NewULID() string {
	return ulidAt(time.Now().UnixMilli())
}

func ulidAt(ms int64) string {
	if ms < 0 {
		ms = 0
	}
	var out [26]byte
	st := &ulidState
	st.mu.Lock()
	if ms == st.last {
		i := 15
		for i >= 0 && st.rnd[i] == 31 {
			st.rnd[i] = 0
			i--
		}
		if i >= 0 {
			st.rnd[i]++
		}
	} else {
		st.last = ms
		_, _ = rand.Read(st.rnd[:])
		for i := range st.rnd {
			st.rnd[i] &= 31
		}
	}
	for i := 0; i < 16; i++ {
		out[10+i] = crockfordAlphabet[st.rnd[i]]
	}
	st.mu.Unlock()
	t := uint64(ms)
	for i := 9; i >= 0; i-- {
		out[i] = crockfordAlphabet[t%32]
		t /= 32
	}
	return string(out[:])
}

func liveClone(src map[string]any, skip string, hasSkip bool, extra int) map[string]any {
	out := make(map[string]any, len(src)+extra)
	for k, v := range src {
		if hasSkip && k == skip {
			continue
		}
		out[k] = v
	}
	return out
}

func liveMergeData(data Document, patch Patch, unset []string) Document {
	next := liveClone(data, "", false, len(patch))
	for k, v := range patch {
		next[k] = v
	}
	for _, k := range unset {
		delete(next, k)
	}
	return next
}
