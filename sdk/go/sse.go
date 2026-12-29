package terrascale

import (
	"bytes"
	"context"
	"errors"
	"io"
	"math"
	"sync"
	"time"
	"unicode/utf8"
)

type sseEvent struct {
	ID       string
	HasID    bool
	Event    string
	Data     string
	Retry    time.Duration
	HasRetry bool
}

const (
	DefaultMaxEventBytes = 8 << 20
	MinEventBytes        = 64 << 10
)

const (
	sseReadBufferSize = 32 << 10
	sseMaxRetained    = 1 << 20
	sseBOM            = "\xEF\xBB\xBF"
)

var sseReadPool = sync.Pool{New: func() any {
	b := make([]byte, sseReadBufferSize)
	return &b
}}

var (
	errSSEIdle     = errors.New("terrascale: event stream idle")
	errSSEOverflow = errors.New("terrascale: event stream line or event too large")
)

type sseParser struct {
	carry      []byte
	data       []byte
	id         string
	event      string
	eventCache string
	retry      time.Duration
	bom        int
	dataLen    int
	maxLength  int
	hasID      bool
	hasData    bool
	hasRetry   bool
	pendingCR  bool
	started    bool
	overflowed bool
	lazy       bool
	raw        []byte
}

func (p *sseParser) limit() int {
	if p.maxLength > 0 {
		return p.maxLength
	}
	return DefaultMaxEventBytes
}

func (p *sseParser) overflow() {
	p.overflowed = true
	p.carry = nil
	p.data = nil
	p.dataLen = 0
	p.hasData = false
}

func (p *sseParser) Reset() {
	if cap(p.carry) > sseMaxRetained {
		p.carry = nil
	} else {
		p.carry = p.carry[:0]
	}
	if cap(p.data) > sseMaxRetained {
		p.data = nil
	} else {
		p.data = p.data[:0]
	}
	p.id = ""
	p.event = ""
	p.retry = 0
	p.bom = 0
	p.dataLen = 0
	p.overflowed = false
	p.hasID = false
	p.hasData = false
	p.hasRetry = false
	p.pendingCR = false
	p.started = false
	p.raw = nil
}

func (p *sseParser) Feed(chunk []byte, emit func(sseEvent)) {
	if len(chunk) == 0 || p.overflowed {
		return
	}
	if !p.started {
		i := 0
		for i < len(chunk) && p.bom < len(sseBOM) {
			if chunk[i] != sseBOM[p.bom] {
				held := p.bom
				p.bom = 0
				p.started = true
				p.scan([]byte(sseBOM[:held]), emit)
				if !p.overflowed {
					p.scan(chunk[i:], emit)
				}
				return
			}
			p.bom++
			i++
		}
		if p.bom < len(sseBOM) {
			return
		}
		p.bom = 0
		p.started = true
		chunk = chunk[i:]
		if len(chunk) == 0 {
			return
		}
	}
	p.scan(chunk, emit)
}

func (p *sseParser) Flush(emit func(sseEvent)) {
	if p.overflowed {
		return
	}
	if !p.started && p.bom > 0 {
		held := p.bom
		p.bom = 0
		p.started = true
		p.scan([]byte(sseBOM[:held]), emit)
	}
	if len(p.carry) > 0 && !p.overflowed {
		p.line(p.carry, emit)
		if !p.overflowed {
			p.releaseCarry()
		}
	}
	p.pendingCR = false
}

func (p *sseParser) releaseCarry() {
	if cap(p.carry) > sseMaxRetained {
		p.carry = nil
		return
	}
	p.carry = p.carry[:0]
}

func (p *sseParser) scan(s []byte, emit func(sseEvent)) {
	if len(s) == 0 {
		return
	}
	pos := 0
	if p.pendingCR {
		p.pendingCR = false
		if s[0] == '\n' {
			pos = 1
		}
	}
	limit := p.limit()
	lf := sseIndex(s, pos, '\n')
	cr := sseIndex(s, pos, '\r')
	for lf >= 0 || cr >= 0 {
		var end, next int
		if cr < 0 || (lf >= 0 && lf < cr) {
			end = lf
			next = lf + 1
		} else {
			end = cr
			next = cr + 1
			if next == len(s) {
				p.pendingCR = true
			} else if s[next] == '\n' {
				next++
			}
		}
		if len(p.carry) > 0 {
			if len(p.carry)+(end-pos) > limit {
				p.overflow()
				return
			}
			p.carry = append(p.carry, s[pos:end]...)
			p.line(p.carry, emit)
			if p.overflowed {
				return
			}
			p.releaseCarry()
		} else if end-pos > limit {
			p.overflow()
			return
		} else {
			p.line(s[pos:end], emit)
			if p.overflowed {
				return
			}
		}
		pos = next
		if lf >= 0 && lf < pos {
			lf = sseIndex(s, pos, '\n')
		}
		if cr >= 0 && cr < pos {
			cr = sseIndex(s, pos, '\r')
		}
	}
	if pos < len(s) {
		if len(p.carry)+len(s)-pos > limit {
			p.overflow()
			return
		}
		p.carry = append(p.carry, s[pos:]...)
	}
}

func sseIndex(s []byte, from int, c byte) int {
	if from >= len(s) {
		return -1
	}
	if i := bytes.IndexByte(s[from:], c); i >= 0 {
		return from + i
	}
	return -1
}

func (p *sseParser) line(b []byte, emit func(sseEvent)) {
	if len(b) == 0 {
		p.dispatch(emit)
		return
	}
	if b[0] == ':' {
		return
	}
	name := b
	var value []byte
	if c := bytes.IndexByte(b, ':'); c >= 0 {
		name = b[:c]
		value = b[c+1:]
		if len(value) > 0 && value[0] == ' ' {
			value = value[1:]
		}
	}
	switch string(name) {
	case "data":
		p.dataLen += len(value) + 1
		if p.dataLen > p.limit() {
			p.overflow()
			return
		}
		if p.hasData {
			p.data = append(p.data, '\n')
		}
		p.data = append(p.data, value...)
		p.hasData = true
	case "id":
		if bytes.IndexByte(value, 0) >= 0 {
			return
		}
		if !p.hasID || p.id != string(value) {
			p.id = sseText(value)
		}
		p.hasID = true
	case "event":
		if p.eventCache != string(value) {
			p.eventCache = sseText(value)
		}
		p.event = p.eventCache
	case "retry":
		if d, ok := sseRetry(value); ok {
			p.retry = d
			p.hasRetry = true
		}
	}
}

func (p *sseParser) dispatch(emit func(sseEvent)) {
	if p.hasData {
		event := p.event
		if event == "" {
			event = "message"
		}
		var data string
		if p.lazy {
			p.raw = p.data
		} else {
			data = sseText(p.data)
		}
		p.hasData = false
		if cap(p.data) > sseMaxRetained {
			p.data = nil
		} else {
			p.data = p.data[:0]
		}
		p.event = ""
		p.dataLen = 0
		emit(sseEvent{ID: p.id, HasID: p.hasID, Event: event, Data: data, Retry: p.retry, HasRetry: p.hasRetry})
		p.raw = nil
		return
	}
	p.dataLen = 0
	p.event = ""
}

func (p *sseParser) eventData(ev *sseEvent) []byte {
	if !p.lazy {
		return []byte(ev.Data)
	}
	if utf8.Valid(p.raw) {
		return p.raw
	}
	return []byte(decodeUTF8Lossy(p.raw))
}

func (p *sseParser) eventText(ev *sseEvent) string {
	if !p.lazy {
		return ev.Data
	}
	return sseText(p.raw)
}

func sseText(b []byte) string {
	return decodeUTF8Lossy(b)
}

func sseRetry(b []byte) (time.Duration, bool) {
	if len(b) == 0 {
		return 0, false
	}
	const limit = math.MaxInt64 / int64(time.Millisecond)
	var n int64
	saturated := false
	for _, c := range b {
		if c < '0' || c > '9' {
			return 0, false
		}
		if !saturated {
			n = n*10 + int64(c-'0')
			if n > limit {
				saturated = true
			}
		}
	}
	if saturated {
		return time.Duration(math.MaxInt64), true
	}
	return time.Duration(n) * time.Millisecond, true
}

type sseIdleGuard struct {
	mu     sync.Mutex
	timer  *time.Timer
	d      time.Duration
	gen    uint64
	armed  bool
	fired  bool
	onIdle func()
}

func newSSEIdleGuard(d time.Duration, onIdle func()) *sseIdleGuard {
	if d <= 0 {
		return nil
	}
	return &sseIdleGuard{d: d, onIdle: onIdle}
}

func (g *sseIdleGuard) arm() {
	if g == nil {
		return
	}
	g.mu.Lock()
	g.gen++
	gen := g.gen
	g.armed = true
	g.fired = false
	if g.timer != nil {
		g.timer.Stop()
	}
	g.timer = time.AfterFunc(g.d, func() {
		g.mu.Lock()
		if !g.armed || g.gen != gen {
			g.mu.Unlock()
			return
		}
		g.armed = false
		g.fired = true
		cb := g.onIdle
		g.mu.Unlock()
		if cb != nil {
			cb()
		}
	})
	g.mu.Unlock()
}

func (g *sseIdleGuard) disarm() bool {
	if g == nil {
		return false
	}
	g.mu.Lock()
	g.armed = false
	g.gen++
	if g.timer != nil {
		g.timer.Stop()
		g.timer = nil
	}
	fired := g.fired
	g.mu.Unlock()
	return fired
}

func (g *sseIdleGuard) idled() bool {
	if g == nil {
		return false
	}
	g.mu.Lock()
	fired := g.fired
	g.mu.Unlock()
	return fired
}

func pumpSSE(ctx context.Context, r io.Reader, p *sseParser, guard *sseIdleGuard, emit func(sseEvent) bool) error {
	if ctx == nil {
		ctx = context.Background()
	}
	bufp := sseReadPool.Get().(*[]byte)
	defer sseReadPool.Put(bufp)
	buf := *bufp
	stopped := false
	sink := func(ev sseEvent) {
		if !stopped && !emit(ev) {
			stopped = true
		}
	}
	for {
		if err := ctx.Err(); err != nil {
			return contextError(ctx, err)
		}
		guard.arm()
		n, err := r.Read(buf)
		idled := guard.disarm()
		if n > 0 {
			p.Feed(buf[:n], sink)
			if p.overflowed {
				return errSSEOverflow
			}
			if stopped {
				return nil
			}
		}
		if err == io.EOF {
			p.Flush(sink)
			if p.overflowed {
				return errSSEOverflow
			}
			if stopped {
				return nil
			}
			return io.EOF
		}
		if idled {
			return errSSEIdle
		}
		if err != nil {
			if cerr := ctx.Err(); cerr != nil {
				return contextError(ctx, err)
			}
			return err
		}
	}
}
