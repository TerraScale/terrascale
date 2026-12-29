package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
	"time"
)

type liveLayer struct {
	s       *LiveSession
	pending []*LiveMutation
	closed  bool
}

type LiveMutator struct {
	s *LiveSession
}

func (mu *LiveMutator) Insert(ctx context.Context, collection string, data Document, opts *LiveInsertOptions) *LiveMutation {
	return mu.s.insert(ctx, collection, data, opts, nil)
}

func (mu *LiveMutator) Update(ctx context.Context, collection, id string, patch Patch, opts *LiveUpdateOptions) *LiveMutation {
	return mu.s.update(ctx, collection, id, patch, opts, nil)
}

func (mu *LiveMutator) Upsert(ctx context.Context, collection, id string, data Document, opts *LiveUpsertOptions) *LiveMutation {
	return mu.s.upsert(ctx, collection, id, data, opts, nil)
}

func (mu *LiveMutator) Delete(ctx context.Context, collection, id string) *LiveMutation {
	return mu.s.remove(ctx, collection, id, nil)
}

func (s *LiveSession) insert(ctx context.Context, collection string, data Document, opts *LiveInsertOptions, hooks *liveHooks) *LiveMutation {
	id := ""
	if opts != nil {
		id = opts.ID
	}
	if id == "" {
		id = NewULID()
	}
	m := newLiveMutation(LiveMutationInsert, collection, id, hooks)
	payload := liveClone(data, "id", true, 1)
	payload["id"] = id
	path, err := s.path("collections", collection, "documents")
	return s.begin(ctx, m, &call{method: http.MethodPost, path: path, json: payload}, err)
}

func (s *LiveSession) update(ctx context.Context, collection, id string, patch Patch, opts *LiveUpdateOptions, hooks *liveHooks) *LiveMutation {
	rawUnset, present := patch["$unset"]
	changes := liveClone(patch, "$unset", true, 0)
	m := newLiveMutation(LiveMutationUpdate, collection, id, hooks)
	var optUnset []string
	if opts != nil {
		optUnset = opts.Unset
	}
	unset, uerr := mergeUnsetLive(rawUnset, present, optUnset)
	if uerr != nil {
		return s.begin(ctx, m, nil, uerr)
	}
	payload := liveClone(changes, "", false, 1)
	if len(unset) > 0 {
		payload["$unset"] = append([]string(nil), unset...)
	}
	path, err := s.path("collections", collection, "documents", id)
	return s.begin(ctx, m, &call{method: http.MethodPatch, path: path, json: payload}, err)
}

func (s *LiveSession) upsert(ctx context.Context, collection, id string, data Document, opts *LiveUpsertOptions, hooks *liveHooks) *LiveMutation {
	m := newLiveMutation(LiveMutationUpsert, collection, id, hooks)
	payload := liveClone(data, "", false, 0)
	path, err := s.path("collections", collection, "documents", id)
	return s.begin(ctx, m, &call{method: http.MethodPut, path: path, json: payload, idem: true}, err)
}

func (s *LiveSession) remove(ctx context.Context, collection, id string, hooks *liveHooks) *LiveMutation {
	m := newLiveMutation(LiveMutationDelete, collection, id, hooks)
	path, err := s.path("collections", collection, "documents", id)
	return s.begin(ctx, m, &call{method: http.MethodDelete, path: path, idem: true}, err)
}

func (s *LiveSession) begin(ctx context.Context, m *LiveMutation, c *call, err error) *LiveMutation {
	if ctx == nil {
		ctx = context.Background()
	}
	if err == nil && c != nil {
		c.contain = true
		if c.json != nil {
			if encoded, encErr := marshalJSON(c.json); encErr != nil {
				err = invalidRequestError("Failed to encode request body: "+encErr.Error(), encErr)
			} else {
				c.json = json.RawMessage(encoded)
			}
		}
	}
	s.mu.Lock()
	switch {
	case err != nil:
		s.layer.rejectLocked(m, rtSdkError(err))
	case s.layer.closed:
		s.layer.rejectLocked(m, NewSdkError(KindAborted, CodeAborted, "The live session is closed.", 0, nil))
	default:
		if s.sid != "" {
			c.headers = http.Header{canonLiveStream: {s.sid}}
		}
		s.layer.startLocked(ctx, m, c)
	}
	s.unlockAndDispatch()
	return m
}

func (l *liveLayer) rejectLocked(m *LiveMutation, err *SdkError) {
	m.mu.Lock()
	m.writeErr = err
	m.hasResult = true
	m.mu.Unlock()
	l.resolveWrittenLocked(m)
	l.finishLocked(m, LiveMutationFailed, err)
}

func (l *liveLayer) resolveWrittenLocked(m *LiveMutation) {
	close(m.written)
	if m.hooks != nil && m.hooks.onWritten != nil {
		fn := m.hooks.onWritten
		l.s.fired = append(l.s.fired, func() { fn(m) })
	}
}

func (l *liveLayer) finishLocked(m *LiveMutation, status LiveMutationStatus, err *SdkError) {
	if m.timer != nil {
		m.timer.Stop()
		m.timer = nil
	}
	m.mu.Lock()
	m.status = status
	m.settleErr = err
	m.mu.Unlock()
	close(m.settled)
	if m.hooks != nil && m.hooks.onSettled != nil {
		fn := m.hooks.onSettled
		l.s.fired = append(l.s.fired, func() { fn(m) })
	}
}

func (l *liveLayer) startLocked(ctx context.Context, m *LiveMutation, c *call) {
	s := l.s
	l.pending = append(l.pending, m)
	if s.cfg.settleTimeout > 0 {
		m.timer = time.AfterFunc(s.cfg.settleTimeout, func() {
			s.mu.Lock()
			l.expireLocked(m)
			s.unlockAndDispatch()
		})
	}
	s.active++
	go l.write(ctx, m, c)
}

func (l *liveLayer) write(ctx context.Context, m *LiveMutation, c *call) {
	s := l.s
	var res LiveWriteResult
	var out any
	if m.kind == LiveMutationDelete {
		res.Deleted = new(DeletedResponse)
		out = res.Deleted
	} else {
		res.Document = new(StoredDocument[Document])
		out = res.Document
	}
	header, _, err := s.t.doWithHeaders(ctx, c, out)
	bookmark := ""
	var sdkErr *SdkError
	if err != nil {
		sdkErr = rtSdkError(err)
		res = LiveWriteResult{}
	} else if values := header[canonBookmark]; len(values) > 0 {
		bookmark = values[0]
	}
	s.mu.Lock()
	l.writtenLocked(m, res, bookmark, sdkErr)
	s.active--
	s.maybeDoneLocked()
	s.unlockAndDispatch()
}

func (l *liveLayer) writtenLocked(m *LiveMutation, res LiveWriteResult, bookmark string, err *SdkError) {
	s := l.s
	m.mu.Lock()
	m.result = res
	m.hasResult = true
	m.writeErr = err
	m.bookmark = bookmark
	if bookmark != "" {
		m.parsed, m.parsedOK = ParseBookmark(bookmark)
	}
	status := m.status
	m.mu.Unlock()
	l.resolveWrittenLocked(m)
	if status == LiveMutationFailed || status == LiveMutationSettled || status == LiveMutationStale {
		return
	}
	if err != nil {
		l.dropLocked(m)
		l.finishLocked(m, LiveMutationFailed, err)
		return
	}
	m.mu.Lock()
	if m.status == LiveMutationPending {
		m.status = LiveMutationWritten
	}
	m.mu.Unlock()
	if !s.watchesLocked(m.collection) {
		l.dropLocked(m)
		l.settleLocked(m)
		return
	}
	if m.parsedOK {
		l.observeLocked()
	}
}

func (l *liveLayer) settleLocked(m *LiveMutation) {
	l.finishLocked(m, LiveMutationSettled, nil)
}

func (l *liveLayer) expireLocked(m *LiveMutation) {
	m.mu.Lock()
	open := m.status == LiveMutationPending || m.status == LiveMutationWritten
	m.mu.Unlock()
	if !open {
		return
	}
	l.dropLocked(m)
	l.finishLocked(m, LiveMutationStale, liveSettleError(l.s.cfg.settleTimeout))
}

func liveCovered(m *LiveMutation, w *LiveWatermark) bool {
	return !m.parsedOK || vectorCovers(w, m.parsed.OriginNode, m.parsed.Seq)
}

func (l *liveLayer) dropLocked(m *LiveMutation) {
	for i, p := range l.pending {
		if p == m {
			copy(l.pending[i:], l.pending[i+1:])
			l.pending[len(l.pending)-1] = nil
			l.pending = l.pending[:len(l.pending)-1]
			return
		}
	}
}

func (l *liveLayer) observeLocked() {
	if len(l.pending) == 0 {
		l.s.refreshTouchedLocked()
		return
	}
	var settled []*LiveMutation
	kept := l.pending[:0]
	for _, m := range l.pending {
		if !m.writtenOK() || !l.coveredLocked(m) {
			kept = append(kept, m)
			continue
		}
		settled = append(settled, m)
	}
	for i := len(kept); i < len(l.pending); i++ {
		l.pending[i] = nil
	}
	l.pending = kept
	l.s.refreshTouchedLocked()
	for _, m := range settled {
		l.finishLocked(m, LiveMutationSettled, nil)
	}
}

func (l *liveLayer) coveredLocked(m *LiveMutation) bool {
	for _, e := range l.s.entries {
		if e.invalid != nil || e.failed != nil || e.excluded {
			continue
		}
		if e.pos == nil || !liveCovered(m, e.pos) {
			return false
		}
	}
	return true
}

func (l *liveLayer) releaseLocked(collection string) {
	if l.closed {
		return
	}
	if l.s.watchesLocked(collection) {
		l.observeLocked()
		return
	}
	kept := l.pending[:0]
	var done []*LiveMutation
	for _, m := range l.pending {
		if m.collection == collection && m.writtenOK() {
			done = append(done, m)
			continue
		}
		kept = append(kept, m)
	}
	for i := len(kept); i < len(l.pending); i++ {
		l.pending[i] = nil
	}
	l.pending = kept
	for _, m := range done {
		l.settleLocked(m)
	}
	l.observeLocked()
}

func (l *liveLayer) closeLocked(err *SdkError) {
	if l.closed {
		return
	}
	l.closed = true
	pending := l.pending
	l.pending = nil
	for _, m := range pending {
		l.finishLocked(m, LiveMutationFailed, err)
	}
}
