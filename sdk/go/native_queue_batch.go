package terrascale

import (
	"context"
	"errors"
	"net/http"
	"sync"
)

const (
	maxAutoBatchInFlight  = 16
	maxAutoBatchBodyBytes = 1_900_000
	batchEnvelopeOverhead = 14
)

var errClientClosed = errors.New("terrascale: client was closed")

type batchLaneKind uint8

const (
	laneSend batchLaneKind = iota
	laneAck
)

type batchLaneKey struct {
	kind batchLaneKind
	path string
	idem bool
	cred string
}

type sendWaiter struct {
	payload   []byte
	sent      bool
	cancelled bool
	done      chan struct{}
	res       *SentMessage
	err       error
}

type ackWaiter struct {
	id        string
	lease     string
	size      int
	sent      bool
	cancelled bool
	done      chan struct{}
	res       *LeaseResult
	err       error
}

type sendLane struct {
	key        batchLaneKey
	singlePath string
	batchPath  string
	inFlight   int
	waiters    []*sendWaiter
}

type ackLane struct {
	key        batchLaneKey
	singlePath string
	batchPath  string
	inFlight   int
	waiters    []*ackWaiter
}

type queueBatchHub struct {
	t         *transport
	mu        sync.Mutex
	closed    bool
	sendLanes map[batchLaneKey]*sendLane
	ackLanes  map[batchLaneKey]*ackLane
	wg        sync.WaitGroup
}

func newQueueBatchHub(t *transport) *queueBatchHub {
	return &queueBatchHub{t: t}
}

func (h *queueBatchHub) close() {
	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		h.wg.Wait()
		return
	}
	h.closed = true
	var failedSends []*sendWaiter
	for k, lane := range h.sendLanes {
		for _, w := range lane.waiters {
			if !w.sent && !w.cancelled {
				w.cancelled = true
				failedSends = append(failedSends, w)
			}
		}
		lane.waiters = nil
		if lane.inFlight == 0 {
			delete(h.sendLanes, k)
		}
	}
	var failedAcks []*ackWaiter
	for k, lane := range h.ackLanes {
		for _, w := range lane.waiters {
			if !w.sent && !w.cancelled {
				w.cancelled = true
				failedAcks = append(failedAcks, w)
			}
		}
		lane.waiters = nil
		if lane.inFlight == 0 {
			delete(h.ackLanes, k)
		}
	}
	h.mu.Unlock()
	for _, w := range failedSends {
		w.err = NewSdkError(KindAborted, CodeAborted, "Client was closed.", 0, errClientClosed)
		close(w.done)
	}
	for _, w := range failedAcks {
		w.err = NewSdkError(KindAborted, CodeAborted, "Client was closed.", 0, errClientClosed)
		close(w.done)
	}
	h.wg.Wait()
}

func (h *queueBatchHub) isClosed() bool {
	h.mu.Lock()
	c := h.closed
	h.mu.Unlock()
	return c
}

func (h *queueBatchHub) credKey(ctx context.Context) (string, error) {
	if h.t.source == nil {
		return h.t.staticToken(), nil
	}
	b, err := h.t.bearer(ctx)
	if err != nil {
		return "", err
	}
	return b.raw, nil
}

func cloneSdkError(err error) error {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return err
	}
	cp := *sdkErr
	if len(sdkErr.Body) > 0 {
		cp.Body = append([]byte(nil), sdkErr.Body...)
	}
	if len(sdkErr.Failover) > 0 {
		cp.Failover = append([]string(nil), sdkErr.Failover...)
	}
	return &cp
}

func isBatchContentError(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok || sdkErr.Kind != KindHTTP {
		return false
	}
	return sdkErr.Status == http.StatusBadRequest || sdkErr.Status == http.StatusRequestEntityTooLarge
}

func (h *queueBatchHub) send(ctx context.Context, singlePath, batchPath string, idem bool, payload []byte) (*SentMessage, error) {
	if err := ctx.Err(); err != nil {
		return nil, contextError(ctx, err)
	}
	cred, err := h.credKey(ctx)
	if err != nil {
		return nil, err
	}
	key := batchLaneKey{kind: laneSend, path: batchPath, idem: idem, cred: cred}

	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		return nil, NewSdkError(KindAborted, CodeAborted, "Client was closed.", 0, errClientClosed)
	}
	if h.sendLanes == nil {
		h.sendLanes = make(map[batchLaneKey]*sendLane)
	}
	lane := h.sendLanes[key]
	if lane == nil {
		lane = &sendLane{key: key, singlePath: singlePath, batchPath: batchPath}
		h.sendLanes[key] = lane
	}
	if lane.inFlight < maxAutoBatchInFlight {
		lane.inFlight++
		h.mu.Unlock()
		res, sendErr := h.execSingleSend(ctx, singlePath, idem, payload)
		h.finishSendSlot(lane)
		return res, sendErr
	}
	copied := make([]byte, len(payload))
	copy(copied, payload)
	w := &sendWaiter{payload: copied, done: make(chan struct{})}
	lane.waiters = append(lane.waiters, w)
	h.mu.Unlock()

	select {
	case <-w.done:
		if ctx.Err() != nil && w.err != nil {
			return nil, contextError(ctx, ctx.Err())
		}
		return w.res, w.err
	case <-ctx.Done():
		h.mu.Lock()
		if !w.sent {
			w.cancelled = true
		}
		h.mu.Unlock()
		return nil, contextError(ctx, ctx.Err())
	}
}

func (h *queueBatchHub) finishSendSlot(lane *sendLane) {
	for {
		batch := h.claimSendBatch(lane)
		if len(batch) == 0 {
			return
		}
		h.wg.Add(1)
		go func(items []*sendWaiter) {
			defer h.wg.Done()
			h.runSendBatch(lane, items)
			h.finishSendSlot(lane)
		}(batch)
		return
	}
}

func (h *queueBatchHub) claimSendBatch(lane *sendLane) []*sendWaiter {
	h.mu.Lock()
	defer h.mu.Unlock()
	if len(lane.waiters) == 0 {
		lane.inFlight--
		if lane.inFlight == 0 {
			delete(h.sendLanes, lane.key)
		}
		return nil
	}
	var claimed []*sendWaiter
	size := batchEnvelopeOverhead
	i := 0
	for i < len(lane.waiters) && len(claimed) < MaxQueueBatchMessages {
		w := lane.waiters[i]
		i++
		if w.cancelled {
			continue
		}
		added := len(w.payload)
		if len(claimed) > 0 {
			added++
			if size+added > maxAutoBatchBodyBytes {
				i--
				break
			}
		}
		w.sent = true
		size += added
		claimed = append(claimed, w)
		if size >= maxAutoBatchBodyBytes {
			break
		}
	}
	rem := len(lane.waiters) - i
	if rem == 0 {
		lane.waiters = nil
	} else {
		copy(lane.waiters, lane.waiters[i:])
		clear(lane.waiters[rem:])
		lane.waiters = lane.waiters[:rem]
	}
	if len(claimed) == 0 {
		lane.inFlight--
		if lane.inFlight == 0 && len(lane.waiters) == 0 {
			delete(h.sendLanes, lane.key)
		}
		return nil
	}
	return claimed
}

func (h *queueBatchHub) runSendBatch(lane *sendLane, items []*sendWaiter) {
	ctx := context.Background()
	if len(items) == 1 {
		res, err := h.execSingleSend(ctx, lane.singlePath, lane.key.idem, items[0].payload)
		items[0].res = res
		items[0].err = err
		close(items[0].done)
		return
	}
	buf := getBuffer()
	defer putBuffer(buf)
	b := append(buf.AvailableBuffer(), `{"messages":[`...)
	for i, w := range items {
		if i > 0 {
			b = append(b, ',')
		}
		b = append(b, w.payload...)
	}
	b = append(b, ']', '}')
	var out []SentMessage
	err := h.t.doRaw(ctx, &call{method: http.MethodPost, path: lane.batchPath, rawJSON: b, idem: lane.key.idem}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastSentBatch(data, status, len(items))
		return derr
	})
	if err == nil && len(out) == len(items) {
		for i, w := range items {
			res := out[i]
			w.res = &res
			close(w.done)
		}
		return
	}
	if err != nil && isBatchContentError(err) {
		for _, w := range items {
			res, singleErr := h.execSingleSend(ctx, lane.singlePath, lane.key.idem, w.payload)
			w.res = res
			w.err = singleErr
			close(w.done)
		}
		return
	}
	if err == nil {
		err = parseError("Queue batch response length did not match request.", 0, nil)
	}
	for _, w := range items {
		w.err = cloneSdkError(err)
		close(w.done)
	}
}

func (h *queueBatchHub) execSingleSend(ctx context.Context, path string, idem bool, payload []byte) (*SentMessage, error) {
	var out *SentMessage
	err := h.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: payload, idem: idem}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastSentMessage(data, status)
		return derr
	})
	return out, err
}

func (h *queueBatchHub) ack(ctx context.Context, singlePath, batchPath, id, lease string) (*LeaseResult, error) {
	if err := ctx.Err(); err != nil {
		return nil, contextError(ctx, err)
	}
	cred, err := h.credKey(ctx)
	if err != nil {
		return nil, err
	}
	key := batchLaneKey{kind: laneAck, path: batchPath, cred: cred}

	h.mu.Lock()
	if h.closed {
		h.mu.Unlock()
		return nil, NewSdkError(KindAborted, CodeAborted, "Client was closed.", 0, errClientClosed)
	}
	if h.ackLanes == nil {
		h.ackLanes = make(map[batchLaneKey]*ackLane)
	}
	lane := h.ackLanes[key]
	if lane == nil {
		lane = &ackLane{key: key, singlePath: singlePath, batchPath: batchPath}
		h.ackLanes[key] = lane
	}
	if lane.inFlight < maxAutoBatchInFlight {
		lane.inFlight++
		h.mu.Unlock()
		res, ackErr := h.execSingleAck(ctx, singlePath, id, lease)
		h.finishAckSlot(lane)
		return res, ackErr
	}
	w := &ackWaiter{id: id, lease: lease, size: len(id) + len(lease) + 24, done: make(chan struct{})}
	lane.waiters = append(lane.waiters, w)
	h.mu.Unlock()

	select {
	case <-w.done:
		if ctx.Err() != nil && w.err != nil {
			return nil, contextError(ctx, ctx.Err())
		}
		return w.res, w.err
	case <-ctx.Done():
		h.mu.Lock()
		if !w.sent {
			w.cancelled = true
		}
		h.mu.Unlock()
		return nil, contextError(ctx, ctx.Err())
	}
}

func (h *queueBatchHub) finishAckSlot(lane *ackLane) {
	batch := h.claimAckBatch(lane)
	if len(batch) == 0 {
		return
	}
	h.wg.Add(1)
	go func(items []*ackWaiter) {
		defer h.wg.Done()
		h.runAckBatch(lane, items)
		h.finishAckSlot(lane)
	}(batch)
}

func (h *queueBatchHub) claimAckBatch(lane *ackLane) []*ackWaiter {
	h.mu.Lock()
	defer h.mu.Unlock()
	if len(lane.waiters) == 0 {
		lane.inFlight--
		if lane.inFlight == 0 {
			delete(h.ackLanes, lane.key)
		}
		return nil
	}
	var claimed []*ackWaiter
	size := batchEnvelopeOverhead
	i := 0
	for i < len(lane.waiters) && len(claimed) < MaxQueueBatchMessages {
		w := lane.waiters[i]
		i++
		if w.cancelled {
			continue
		}
		added := w.size
		if len(claimed) > 0 {
			added++
			if size+added > maxAutoBatchBodyBytes {
				i--
				break
			}
		}
		w.sent = true
		size += added
		claimed = append(claimed, w)
		if size >= maxAutoBatchBodyBytes {
			break
		}
	}
	rem := len(lane.waiters) - i
	if rem == 0 {
		lane.waiters = nil
	} else {
		copy(lane.waiters, lane.waiters[i:])
		clear(lane.waiters[rem:])
		lane.waiters = lane.waiters[:rem]
	}
	if len(claimed) == 0 {
		lane.inFlight--
		if lane.inFlight == 0 && len(lane.waiters) == 0 {
			delete(h.ackLanes, lane.key)
		}
		return nil
	}
	return claimed
}

func (h *queueBatchHub) runAckBatch(lane *ackLane, items []*ackWaiter) {
	ctx := context.Background()
	if len(items) == 1 {
		res, err := h.execSingleAck(ctx, lane.singlePath, items[0].id, items[0].lease)
		items[0].res = res
		items[0].err = err
		close(items[0].done)
		return
	}
	buf := getBuffer()
	defer putBuffer(buf)
	b := append(buf.AvailableBuffer(), `{"messages":[`...)
	for i, w := range items {
		if i > 0 {
			b = append(b, ',')
		}
		b = append(b, `{"id":`...)
		b = appendJSONString(b, w.id)
		b = append(b, `,"lease":`...)
		b = appendJSONString(b, w.lease)
		b = append(b, '}')
	}
	b = append(b, ']', '}')
	var out *AckBatchResult
	err := h.t.doRaw(ctx, &call{method: http.MethodPost, path: lane.batchPath, rawJSON: b}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastAckBatch(data, status)
		return derr
	})
	if err == nil && out != nil {
		if hasDuplicateAckID(items) && len(out.Lost) > 0 {
			for _, w := range items {
				res, singleErr := h.execSingleAck(ctx, lane.singlePath, w.id, w.lease)
				w.res = res
				w.err = singleErr
				close(w.done)
			}
			return
		}
		var lost map[string]struct{}
		if len(out.Lost) > 0 {
			lost = make(map[string]struct{}, len(out.Lost))
			for _, id := range out.Lost {
				lost[id] = struct{}{}
			}
		}
		for _, w := range items {
			if lost != nil {
				if _, isLost := lost[w.id]; isLost {
					w.err = NewSdkError(KindHTTP, CodeLeaseLost, "The message lease is no longer active.", http.StatusConflict, nil)
					close(w.done)
					continue
				}
			}
			w.res = &LeaseResult{ID: w.id}
			close(w.done)
		}
		return
	}
	if err != nil && isBatchContentError(err) {
		for _, w := range items {
			res, singleErr := h.execSingleAck(ctx, lane.singlePath, w.id, w.lease)
			w.res = res
			w.err = singleErr
			close(w.done)
		}
		return
	}
	if err == nil {
		err = parseError("Queue ack batch response was empty.", 0, nil)
	}
	for _, w := range items {
		w.err = cloneSdkError(err)
		close(w.done)
	}
}

func (h *queueBatchHub) execSingleAck(ctx context.Context, path, id, lease string) (*LeaseResult, error) {
	var scratch [160]byte
	raw := appendQueueAck(scratch[:0], id, lease)
	var out *LeaseResult
	err := h.t.doRaw(ctx, &call{method: http.MethodPost, path: path, rawJSON: raw}, func(data []byte, status int) error {
		var derr error
		out, derr = decodeFastLeaseResult(data, status)
		return derr
	})
	return out, err
}

func hasDuplicateAckID(items []*ackWaiter) bool {
	if len(items) < 2 {
		return false
	}
	seen := make(map[string]struct{}, len(items))
	for _, w := range items {
		if _, dup := seen[w.id]; dup {
			return true
		}
		seen[w.id] = struct{}{}
	}
	return false
}
