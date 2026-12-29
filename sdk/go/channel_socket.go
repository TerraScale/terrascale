package terrascale

import (
	"context"
	"crypto/rand"
	"encoding/json"
	"errors"
	randv2 "math/rand/v2"
	"net"
	"sync"
	"sync/atomic"
	"time"
)

const (
	DefaultChannelPingInterval = 25 * time.Second
	DefaultChannelBuffer       = 256
	channelMaxReconnectDelay   = 30 * time.Second
)

type ChannelSocketStatus string

const (
	ChannelSocketConnecting ChannelSocketStatus = "connecting"
	ChannelSocketOpen       ChannelSocketStatus = "open"
	ChannelSocketClosed     ChannelSocketStatus = "closed"
)

type ChannelSocketOptions struct {
	Reconnect      *bool
	ReconnectDelay time.Duration
	PingInterval   time.Duration
	Buffer         int
	OnStatus       func(status ChannelSocketStatus, err error)
}

type ChannelSocket struct {
	t        *transport
	path     string
	ctx      context.Context
	cancel   context.CancelFunc
	opts     ChannelSocketOptions
	mu       sync.Mutex
	conn     atomic.Pointer[wsConn]
	channels map[string]*Channel
	status   atomic.Value
	err      error
	fatalErr error
	retryMs  atomic.Int64
	done     chan struct{}
}

type Channel struct {
	s               *ChannelSocket
	name            string
	broadcastPrefix []byte
	events          chan ChannelEvent
	joined          chan error
	waiting         bool
	tracked         json.RawMessage
	members         []PresenceMember
	left            bool
}

func (db *Database) ConnectChannels(ctx context.Context, opts *ChannelSocketOptions) (*ChannelSocket, error) {
	path, err := db.path("channels", "socket")
	if err != nil {
		return nil, err
	}
	if ctx == nil {
		ctx = context.Background()
	}
	s := &ChannelSocket{t: db.t, path: path, channels: map[string]*Channel{}, done: make(chan struct{})}
	if opts != nil {
		s.opts = *opts
	}
	if s.opts.ReconnectDelay <= 0 {
		s.opts.ReconnectDelay = 500 * time.Millisecond
	}
	if s.opts.PingInterval <= 0 {
		s.opts.PingInterval = DefaultChannelPingInterval
	}
	if s.opts.Buffer <= 0 {
		s.opts.Buffer = DefaultChannelBuffer
	}
	s.ctx, s.cancel = context.WithCancel(ctx)
	s.setStatus(ChannelSocketConnecting, nil)
	conn, err := dialWebSocket(s.ctx, s.t, s.path)
	if err != nil {
		s.cancel()
		s.setStatus(ChannelSocketClosed, err)
		close(s.done)
		return nil, err
	}
	s.conn.Store(conn)
	s.setStatus(ChannelSocketOpen, nil)
	go s.run(conn)
	return s, nil
}

func (s *ChannelSocket) Status() ChannelSocketStatus {
	status, _ := s.status.Load().(ChannelSocketStatus)
	return status
}

func (s *ChannelSocket) Done() <-chan struct{} {
	return s.done
}

func (s *ChannelSocket) Err() error {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.err
}

func (s *ChannelSocket) Close() error {
	s.cancel()
	if conn := s.conn.Load(); conn != nil {
		conn.close()
	}
	<-s.done
	return nil
}

func (s *ChannelSocket) setStatus(status ChannelSocketStatus, err error) {
	s.status.Store(status)
	if fn := s.opts.OnStatus; fn != nil {
		func() {
			defer func() { _ = recover() }()
			fn(status, err)
		}()
	}
}

func (s *ChannelSocket) Join(ctx context.Context, name string) (*Channel, error) {
	if err := checkResourceName("Channel", name); err != nil {
		return nil, err
	}
	if ctx == nil {
		ctx = context.Background()
	}
	if err := ctx.Err(); err != nil {
		return nil, contextError(ctx, err)
	}
	s.mu.Lock()
	if s.Status() == ChannelSocketClosed {
		s.mu.Unlock()
		return nil, s.closedError()
	}
	if _, exists := s.channels[name]; exists {
		s.mu.Unlock()
		return nil, NewSdkError(KindInvalid, CodeConflict, "Channel "+name+" is already joined on this socket.", 0, nil)
	}
	ch := &Channel{
		s:               s,
		name:            name,
		broadcastPrefix: channelBroadcastPrefix(name),
		events:          make(chan ChannelEvent, s.opts.Buffer),
		joined:          make(chan error, 1),
		waiting:         true,
	}
	s.channels[name] = ch
	conn := s.conn.Load()
	s.mu.Unlock()
	if conn != nil {
		_ = s.send(conn, channelFrame{Op: "subscribe", Channel: name})
	}
	select {
	case err := <-ch.joined:
		if err != nil {
			s.forget(ch)
			return nil, err
		}
		return ch, nil
	case <-ctx.Done():
		s.forget(ch)
		_ = s.write(channelFrame{Op: "unsubscribe", Channel: name})
		return nil, contextError(ctx, ctx.Err())
	case <-s.done:
		return nil, s.closedError()
	}
}

func (s *ChannelSocket) closedError() error {
	if err := s.Err(); err != nil {
		return err
	}
	return NewSdkError(KindAborted, CodeAborted, "The channel socket is closed.", 0, nil)
}

func (s *ChannelSocket) forget(ch *Channel) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.channels[ch.name] == ch {
		delete(s.channels, ch.name)
	}
	if !ch.left {
		ch.left = true
		close(ch.events)
	}
}

func (s *ChannelSocket) activeConn() (*wsConn, error) {
	if s.Status() == ChannelSocketClosed {
		return nil, s.closedError()
	}
	conn := s.conn.Load()
	if conn == nil {
		if s.Status() == ChannelSocketClosed {
			return nil, s.closedError()
		}
		return nil, NewSdkError(KindNetwork, CodeNetworkError, "The channel socket is reconnecting.", 0, nil)
	}
	return conn, nil
}

func (s *ChannelSocket) writeError(ctx context.Context, err error) error {
	if sdkErr, ok := AsSdkError(err); ok {
		return sdkErr
	}
	if ctx != nil && ctx.Err() != nil {
		return contextError(ctx, ctx.Err())
	}
	var netErr net.Error
	if errors.As(err, &netErr) && netErr.Timeout() {
		return timeoutError("Channel write timed out.", err)
	}
	if errors.Is(err, errWSClosed) && s.Status() == ChannelSocketClosed {
		return s.closedError()
	}
	return networkError(err)
}

func (s *ChannelSocket) write(frame channelFrame) error {
	conn, err := s.activeConn()
	if err != nil {
		return err
	}
	return s.send(conn, frame)
}

func (s *ChannelSocket) send(conn *wsConn, frame channelFrame) error {
	payloadBuf := getBuffer()
	defer putBuffer(payloadBuf)
	if err := encodeChannelFrame(payloadBuf, frame); err != nil {
		return err
	}
	if payloadBuf.Len() > MaxChannelFrameBytes {
		return validationError("Channel messages must be at most 64 KiB.")
	}
	if err := conn.writeFrame(wsOpText, payloadBuf.Bytes()); err != nil {
		return s.writeError(nil, err)
	}
	return nil
}

func (s *ChannelSocket) sendFrames(conn *wsConn, frames []channelFrame) error {
	if len(frames) == 0 {
		return nil
	}
	payloadBuf := getBuffer()
	defer putBuffer(payloadBuf)
	wireBuf := getBuffer()
	defer putBuffer(wireBuf)
	wireBuf.Grow(min(len(frames)*96, channelWriteCoalesceBytes))
	wire := wireBuf.AvailableBuffer()
	var stackEnds [8]int
	ends := stackEnds[:0]
	chunkStart := 0
	var masks [wsMaskPoolBytes]byte
	maskPos := len(masks)
	maskEnd := len(masks)
	for i := range frames {
		if err := encodeChannelFrame(payloadBuf, frames[i]); err != nil {
			return err
		}
		payload := payloadBuf.Bytes()
		if len(payload) > MaxChannelFrameBytes {
			return validationError("Channel messages must be at most 64 KiB.")
		}
		if maskPos+4 > maskEnd {
			n := min((len(frames)-i)*4, len(masks))
			if _, err := rand.Read(masks[:n]); err != nil {
				return invalidRequestError("Failed to generate a WebSocket mask: "+err.Error(), err)
			}
			maskPos = 0
			maskEnd = n
		}
		var mask [4]byte
		copy(mask[:], masks[maskPos:maskPos+4])
		maskPos += 4
		wireLen := wsHeaderLen(len(payload)) + len(payload)
		if len(wire) > chunkStart && (len(wire)-chunkStart)+wireLen > channelWriteCoalesceBytes {
			ends = append(ends, len(wire))
			chunkStart = len(wire)
		}
		wire = appendWSFrame(wire, wsOpText, payload, mask)
	}
	if len(wire) > chunkStart {
		ends = append(ends, len(wire))
	}
	start := 0
	for _, end := range ends {
		if err := conn.writeRawContext(s.ctx, wire[start:end]); err != nil {
			return s.writeError(s.ctx, err)
		}
		start = end
	}
	return nil
}

func (s *ChannelSocket) run(conn *wsConn) {
	defer close(s.done)
	attempt := 0
	for {
		err := s.serve(conn)
		s.mu.Lock()
		s.conn.Store(nil)
		s.mu.Unlock()
		conn.close()
		if s.ctx.Err() != nil {
			s.finish(nil)
			return
		}
		s.mu.Lock()
		fatal := s.fatalErr
		s.fatalErr = nil
		s.mu.Unlock()
		if fatal != nil {
			s.finish(fatal)
			return
		}
		if s.opts.Reconnect != nil && !*s.opts.Reconnect {
			s.finish(networkError(err))
			return
		}
		s.setStatus(ChannelSocketConnecting, networkError(err))
		for {
			attempt++
			var delay time.Duration
			if hinted := s.retryMs.Swap(0); hinted > 0 {
				delay = min(time.Duration(hinted)*time.Millisecond, 60*time.Second)
			} else {
				base := min(s.opts.ReconnectDelay<<min(attempt-1, 6), channelMaxReconnectDelay)
				delay = base/2 + time.Duration(randv2.Int64N(int64(max(base/2, time.Millisecond))))
			}
			if !sleepContext(s.ctx, delay) {
				s.finish(nil)
				return
			}
			next, dialErr := dialWebSocket(s.ctx, s.t, s.path)
			if dialErr == nil {
				if s.ctx.Err() != nil {
					next.abort()
					s.finish(nil)
					return
				}
				conn = next
				break
			}
			if s.ctx.Err() != nil {
				s.finish(nil)
				return
			}
			if !IsRetryable(dialErr) {
				s.finish(dialErr)
				return
			}
			s.setStatus(ChannelSocketConnecting, dialErr)
		}
		attempt = 0
		s.mu.Lock()
		s.conn.Store(conn)
		frames := make([]channelFrame, 0, len(s.channels)*2)
		for name, ch := range s.channels {
			frames = append(frames, channelFrame{Op: "subscribe", Channel: name})
			if ch.tracked != nil {
				frames = append(frames, channelFrame{Op: "track", Channel: name, Data: ch.tracked})
			}
		}
		s.mu.Unlock()
		s.setStatus(ChannelSocketOpen, nil)
		_ = s.sendFrames(conn, frames)
	}
}

func (s *ChannelSocket) finish(err error) {
	s.mu.Lock()
	s.err = err
	s.conn.Store(nil)
	for name, ch := range s.channels {
		delete(s.channels, name)
		if ch.waiting {
			ch.waiting = false
			ch.joined <- s.closedErrorLocked(err)
		}
		if !ch.left {
			ch.left = true
			close(ch.events)
		}
	}
	s.mu.Unlock()
	s.cancel()
	s.setStatus(ChannelSocketClosed, err)
}

func (s *ChannelSocket) closedErrorLocked(err error) error {
	if err != nil {
		return err
	}
	return NewSdkError(KindAborted, CodeAborted, "The channel socket is closed.", 0, nil)
}

func (s *ChannelSocket) serve(conn *wsConn) error {
	stop := make(chan struct{})
	defer close(stop)
	go s.keepAlive(conn, stop)
	var cache channelEventCache
	for {
		data, err := conn.readMessage()
		if err != nil {
			return err
		}
		event, ok := unmarshalChannelEvent(data, &cache)
		conn.maybeShrinkReadBuf()
		if !ok {
			continue
		}
		if event.Op == ChannelOpError && event.Channel == "" {
			var meta struct {
				RetryAfterMs int64 `json:"retryAfterMs"`
			}
			if json.Unmarshal(data, &meta) == nil && meta.RetryAfterMs > 0 {
				s.retryMs.Store(meta.RetryAfterMs)
			}
			if isFatalChannelClose(event.Code) {
				s.mu.Lock()
				s.fatalErr = event.Err()
				s.mu.Unlock()
				conn.close()
				return nil
			}
		}
		s.dispatch(event)
	}
}

func (s *ChannelSocket) keepAlive(conn *wsConn, stop chan struct{}) {
	ticker := time.NewTicker(s.opts.PingInterval)
	defer ticker.Stop()
	for {
		select {
		case <-stop:
			return
		case <-s.ctx.Done():
			conn.close()
			return
		case <-ticker.C:
			idle := time.Since(time.Unix(0, conn.lastRead.Load()))
			if idle > 2*s.opts.PingInterval {
				conn.abort()
				return
			}
			if conn.writeFrame(wsOpPing, nil) != nil {
				conn.abort()
				return
			}
		}
	}
}

func (s *ChannelSocket) dispatch(event ChannelEvent) {
	s.mu.Lock()
	defer s.mu.Unlock()
	ch := s.channels[event.Channel]
	if ch == nil || ch.left {
		return
	}
	switch event.Op {
	case ChannelOpSubscribed:
		if ch.waiting {
			ch.waiting = false
			ch.joined <- nil
		}
	case ChannelOpError:
		if ch.waiting {
			ch.waiting = false
			ch.joined <- event.Err()
			return
		}
	case ChannelOpPresence:
		if members, err := event.Presence(); err == nil {
			ch.members = members
		}
	}
	select {
	case ch.events <- event:
	default:
		select {
		case <-ch.events:
		default:
		}
		select {
		case ch.events <- event:
		default:
		}
	}
}

func (c *Channel) Name() string {
	return c.name
}

func (c *Channel) Events() <-chan ChannelEvent {
	return c.events
}

func (c *Channel) Presence() []PresenceMember {
	c.s.mu.Lock()
	defer c.s.mu.Unlock()
	out := make([]PresenceMember, len(c.members))
	copy(out, c.members)
	return out
}

func (c *Channel) Broadcast(event string, data any) error {
	if event == "" {
		return validationError("Broadcast requires an event name.")
	}
	payloadBuf := getBuffer()
	defer putBuffer(payloadBuf)
	if err := encodeBroadcastPayload(payloadBuf, nil, c.broadcastPrefix, event, data); err != nil {
		return err
	}
	if payloadBuf.Len() > MaxChannelFrameBytes {
		return validationError("Channel messages must be at most 64 KiB.")
	}
	conn, err := c.s.activeConn()
	if err != nil {
		return err
	}
	if err := conn.writeFrame(wsOpText, payloadBuf.Bytes()); err != nil {
		return c.s.writeError(nil, err)
	}
	return nil
}

func (c *Channel) BroadcastBatch(ctx context.Context, messages []ChannelBroadcast) error {
	if ctx == nil {
		ctx = context.Background()
	}
	if err := ctx.Err(); err != nil {
		return contextError(ctx, err)
	}
	if len(messages) == 0 {
		return nil
	}
	for i := range messages {
		if messages[i].Event == "" {
			return validationError("Broadcast requires an event name.")
		}
	}
	conn, err := c.s.activeConn()
	if err != nil {
		return err
	}
	payloadBuf := getBuffer()
	defer putBuffer(payloadBuf)
	var enc *json.Encoder
	wireBuf := getBuffer()
	defer putBuffer(wireBuf)
	wireBuf.Grow(min(len(messages)*128, channelWriteCoalesceBytes))
	wire := wireBuf.AvailableBuffer()
	var stackEnds [8]int
	ends := stackEnds[:0]
	chunkStart := 0
	var masks [wsMaskPoolBytes]byte
	maskPos := len(masks)
	maskEnd := len(masks)
	for i := range messages {
		if err := encodeBroadcastPayload(payloadBuf, &enc, c.broadcastPrefix, messages[i].Event, messages[i].Data); err != nil {
			return err
		}
		payload := payloadBuf.Bytes()
		if len(payload) > MaxChannelFrameBytes {
			return validationError("Channel messages must be at most 64 KiB.")
		}
		if maskPos+4 > maskEnd {
			n := min((len(messages)-i)*4, len(masks))
			if _, err := rand.Read(masks[:n]); err != nil {
				return invalidRequestError("Failed to generate a WebSocket mask: "+err.Error(), err)
			}
			maskPos = 0
			maskEnd = n
		}
		var mask [4]byte
		copy(mask[:], masks[maskPos:maskPos+4])
		maskPos += 4
		wireLen := wsHeaderLen(len(payload)) + len(payload)
		if len(wire) > chunkStart && (len(wire)-chunkStart)+wireLen > channelWriteCoalesceBytes {
			ends = append(ends, len(wire))
			chunkStart = len(wire)
		}
		wire = appendWSFrame(wire, wsOpText, payload, mask)
	}
	if len(wire) > chunkStart {
		ends = append(ends, len(wire))
	}
	start := 0
	for _, end := range ends {
		if err := conn.writeRawContext(ctx, wire[start:end]); err != nil {
			return c.s.writeError(ctx, err)
		}
		start = end
	}
	return nil
}

func (c *Channel) Track(data any) error {
	raw, err := marshalJSON(data)
	if err != nil {
		return invalidDocumentError("Presence data could not be encoded as JSON: " + err.Error())
	}
	payloadBuf := getBuffer()
	defer putBuffer(payloadBuf)
	if err := encodeChannelFrame(payloadBuf, channelFrame{Op: "track", Channel: c.name, Data: raw}); err != nil {
		return err
	}
	if payloadBuf.Len() > MaxChannelFrameBytes {
		return validationError("Channel messages must be at most 64 KiB.")
	}
	c.s.mu.Lock()
	c.tracked = raw
	c.s.mu.Unlock()
	conn, err := c.s.activeConn()
	if err != nil {
		return err
	}
	if err := conn.writeFrame(wsOpText, payloadBuf.Bytes()); err != nil {
		return c.s.writeError(nil, err)
	}
	return nil
}

func (c *Channel) Untrack() error {
	c.s.mu.Lock()
	c.tracked = nil
	c.s.mu.Unlock()
	return c.s.write(channelFrame{Op: "untrack", Channel: c.name})
}

func isFatalChannelClose(code string) bool {
	switch code {
	case "api_key_revoked", "session_revoked", "unauthorized", "forbidden", "insufficient_scope", "insufficient_role", "project_deleted", "database_deleted", "quota_exceeded":
		return true
	default:
		return false
	}
}

func (c *Channel) Leave() error {
	c.s.forget(c)
	return c.s.write(channelFrame{Op: "unsubscribe", Channel: c.name})
}
