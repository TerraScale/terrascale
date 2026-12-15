package terrascale

import (
	"context"
	"encoding/json"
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
	conn     *wsConn
	channels map[string]*Channel
	status   atomic.Value
	lastRead atomic.Int64
	err      error
	done     chan struct{}
}

type Channel struct {
	s       *ChannelSocket
	name    string
	events  chan ChannelEvent
	joined  chan error
	waiting bool
	tracked json.RawMessage
	members []PresenceMember
	left    bool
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
	s.conn = conn
	s.lastRead.Store(time.Now().UnixNano())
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
	s.mu.Lock()
	conn := s.conn
	s.mu.Unlock()
	if conn != nil {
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
	s.mu.Lock()
	if s.Status() == ChannelSocketClosed {
		s.mu.Unlock()
		return nil, s.closedError()
	}
	if _, exists := s.channels[name]; exists {
		s.mu.Unlock()
		return nil, NewSdkError(KindInvalid, CodeConflict, "Channel "+name+" is already joined on this socket.", 0, nil)
	}
	ch := &Channel{s: s, name: name, events: make(chan ChannelEvent, s.opts.Buffer), joined: make(chan error, 1), waiting: true}
	s.channels[name] = ch
	conn := s.conn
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

func (s *ChannelSocket) write(frame channelFrame) error {
	s.mu.Lock()
	conn := s.conn
	closed := s.Status() == ChannelSocketClosed
	s.mu.Unlock()
	if closed {
		return s.closedError()
	}
	if conn == nil {
		return NewSdkError(KindNetwork, CodeNetworkError, "The channel socket is reconnecting.", 0, nil)
	}
	return s.send(conn, frame)
}

func (s *ChannelSocket) send(conn *wsConn, frame channelFrame) error {
	data, err := marshalJSON(frame)
	if err != nil {
		return invalidDocumentError("Channel message could not be encoded as JSON: " + err.Error())
	}
	if len(data) > MaxChannelFrameBytes {
		return validationError("Channel messages must be at most 64 KiB.")
	}
	if err := conn.writeFrame(wsOpText, data); err != nil {
		return networkError(err)
	}
	return nil
}

func (s *ChannelSocket) run(conn *wsConn) {
	defer close(s.done)
	attempt := 0
	for {
		err := s.serve(conn)
		s.mu.Lock()
		s.conn = nil
		s.mu.Unlock()
		conn.close()
		if s.ctx.Err() != nil {
			s.finish(nil)
			return
		}
		if s.opts.Reconnect != nil && !*s.opts.Reconnect {
			s.finish(networkError(err))
			return
		}
		s.setStatus(ChannelSocketConnecting, networkError(err))
		for {
			attempt++
			delay := min(s.opts.ReconnectDelay<<min(attempt-1, 6), channelMaxReconnectDelay)
			if !sleepContext(s.ctx, delay) {
				s.finish(nil)
				return
			}
			next, dialErr := dialWebSocket(s.ctx, s.t, s.path)
			if dialErr == nil {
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
		s.lastRead.Store(time.Now().UnixNano())
		s.mu.Lock()
		s.conn = conn
		frames := make([]channelFrame, 0, len(s.channels)*2)
		for name, ch := range s.channels {
			frames = append(frames, channelFrame{Op: "subscribe", Channel: name})
			if ch.tracked != nil {
				frames = append(frames, channelFrame{Op: "track", Channel: name, Data: ch.tracked})
			}
		}
		s.mu.Unlock()
		s.setStatus(ChannelSocketOpen, nil)
		for _, frame := range frames {
			_ = s.send(conn, frame)
		}
	}
}

func (s *ChannelSocket) finish(err error) {
	s.mu.Lock()
	s.err = err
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
	for {
		data, err := conn.readMessage()
		if err != nil {
			return err
		}
		s.lastRead.Store(time.Now().UnixNano())
		var event ChannelEvent
		if json.Unmarshal(data, &event) != nil {
			continue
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
			idle := time.Since(time.Unix(0, s.lastRead.Load()))
			if idle > 2*s.opts.PingInterval {
				conn.close()
				return
			}
			if conn.writeFrame(wsOpPing, nil) != nil {
				conn.close()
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
	raw, err := marshalJSON(data)
	if err != nil {
		return invalidDocumentError("Broadcast data could not be encoded as JSON: " + err.Error())
	}
	return c.s.write(channelFrame{Op: "broadcast", Channel: c.name, Event: event, Data: raw})
}

func (c *Channel) Track(data any) error {
	raw, err := marshalJSON(data)
	if err != nil {
		return invalidDocumentError("Presence data could not be encoded as JSON: " + err.Error())
	}
	if len(raw) > MaxChannelFrameBytes {
		return validationError("Channel messages must be at most 64 KiB.")
	}
	c.s.mu.Lock()
	c.tracked = raw
	c.s.mu.Unlock()
	return c.s.write(channelFrame{Op: "track", Channel: c.name, Data: raw})
}

func (c *Channel) Untrack() error {
	c.s.mu.Lock()
	c.tracked = nil
	c.s.mu.Unlock()
	return c.s.write(channelFrame{Op: "untrack", Channel: c.name})
}

func (c *Channel) Leave() error {
	c.s.forget(c)
	return c.s.write(channelFrame{Op: "unsubscribe", Channel: c.name})
}
