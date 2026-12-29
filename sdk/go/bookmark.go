package terrascale

import (
	"math/bits"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	DefaultBookmarkTTL = 10 * time.Second
	maxScopedBookmarks = 1024
)

const (
	BookmarkReached   = "reached"
	BookmarkTimeout   = "timeout"
	BookmarkThrottled = "throttled"
	BookmarkError     = "error"
)

type ParsedBookmark struct {
	OriginNode string
	Seq        uint64
	HLC        uint64
}

const (
	bmHighs = 0x8080808080808080
	bmZeros = 0x3030303030303030
	bmMask  = 0x000000FF000000FF
)

func bmLoad(s string) uint64 {
	_ = s[7]
	return uint64(s[0]) | uint64(s[1])<<8 | uint64(s[2])<<16 | uint64(s[3])<<24 |
		uint64(s[4])<<32 | uint64(s[5])<<40 | uint64(s[6])<<48 | uint64(s[7])<<56
}

func bmNonDigits(a uint64) uint64 {
	return (((a &^ bmHighs) + 0x7676767676767676) | a) & bmHighs
}

func bmHasNonDigit(a uint64) uint64 {
	return ((a + 0x7676767676767676) | a) & bmHighs
}

func bmDigits8(a uint64) uint64 {
	a = (a * 0x0a01) >> 8
	return ((a&bmMask)*(100+1000000<<32) + ((a>>16)&bmMask)*(1+10000<<32)) >> 32
}

func ParseBookmark(text string) (ParsedBookmark, bool) {
	if b, ok := parseBookmarkFast19(text); ok {
		return b, true
	}
	return parseBookmarkSlow(text)
}

func parseBookmarkFast19(text string) (ParsedBookmark, bool) {
	n := len(text)
	if n >= 28 {
		wLo := bmLoad(text[n-8:]) ^ bmZeros
		wHi := bmLoad(text[n-16:]) ^ bmZeros
		wTop := bmLoad(text[n-24:])
		if byte(wTop>>32) != ':' {
			return ParsedBookmark{}, false
		}
		top := (wTop >> 40) ^ 0x303030
		if (bmHasNonDigit(wLo)|bmHasNonDigit(wHi)) != 0 || (((top+0x767676)|top)&0x808080) != 0 {
			return ParsedBookmark{}, false
		}
		q := n - 20
		wSeq := bmLoad(text[q-8:])
		a := wSeq ^ bmZeros
		m := bmNonDigits(a)
		if m == 0 {
			return ParsedBookmark{}, false
		}
		lz := bits.LeadingZeros64(m)
		if lz == 0 || byte(wSeq>>(uint(56-lz)&63)) != ':' {
			return ParsedBookmark{}, false
		}
		p := q - (lz >> 3) - 1
		if p <= 0 || text[0] <= ' ' || text[0] >= 0x80 {
			return ParsedBookmark{}, false
		}
		seq := bmDigits8(a & (^uint64(0) << (uint(64-lz) & 63)))
		dTop := uint64(byte(top))*100 + uint64(byte(top>>8))*10 + uint64(byte(top>>16))
		hlc := dTop*10000000000000000 + bmDigits8(wHi)*100000000 + bmDigits8(wLo)
		return ParsedBookmark{OriginNode: text[:p], Seq: seq, HLC: hlc}, true
	}
	return ParsedBookmark{}, false
}

func parseBookmarkSlow(raw string) (ParsedBookmark, bool) {
	text := strings.TrimSpace(raw)
	hlcSep := strings.LastIndexByte(text, ':')
	if hlcSep <= 0 {
		return ParsedBookmark{}, false
	}
	seqSep := strings.LastIndexByte(text[:hlcSep], ':')
	if seqSep <= 0 {
		return ParsedBookmark{}, false
	}
	origin := text[:seqSep]
	if strings.TrimSpace(origin) == "" {
		return ParsedBookmark{}, false
	}
	seq, ok := parseDigits(text[seqSep+1 : hlcSep])
	if !ok {
		return ParsedBookmark{}, false
	}
	hlc, ok := parseDigits(text[hlcSep+1:])
	if !ok {
		return ParsedBookmark{}, false
	}
	return ParsedBookmark{OriginNode: origin, Seq: seq, HLC: hlc}, true
}

func parseDigits(s string) (uint64, bool) {
	if s == "" {
		return 0, false
	}
	var n uint64
	for i := 0; i < len(s); i++ {
		c := s[i]
		if c < '0' || c > '9' {
			return 0, false
		}
		d := uint64(c - '0')
		if n > (^uint64(0)-d)/10 {
			return 0, false
		}
		n = n*10 + d
	}
	return n, true
}

func (b ParsedBookmark) NewerThan(other ParsedBookmark) bool {
	return b.HLC > other.HLC || (b.HLC == other.HLC && b.Seq > other.Seq)
}

type bookmarkEntry struct {
	raw       string
	parsed    ParsedBookmark
	expiresAt time.Time
}

func (e *bookmarkEntry) active(now time.Time) bool {
	return e != nil && (e.expiresAt.IsZero() || now.Before(e.expiresAt))
}

type fastBookmark struct {
	scope    string
	anyScope bool
	entry    *bookmarkEntry
}

type CausalBookmark struct {
	current atomic.Pointer[bookmarkEntry]
	fast    atomic.Pointer[fastBookmark]
	hasAny  atomic.Bool
	mu      sync.RWMutex
	pinned  *bookmarkEntry
	scoped  map[string]*bookmarkEntry
	ttl     time.Duration
	nowFn   func() time.Time
}

func (b *CausalBookmark) empty() bool {
	return b == nil || !b.hasAny.Load()
}

func (b *CausalBookmark) syncFastLocked() {
	n := len(b.scoped)
	if n == 0 {
		if b.pinned == nil {
			b.fast.Store(nil)
			b.hasAny.Store(false)
			return
		}
		b.fast.Store(&fastBookmark{anyScope: true, entry: b.pinned})
		b.hasAny.Store(true)
		return
	}
	if n == 1 {
		for k, v := range b.scoped {
			b.fast.Store(&fastBookmark{scope: k, anyScope: k == "", entry: newerEntry(v, b.pinned)})
			b.hasAny.Store(true)
			return
		}
	}
	b.fast.Store(nil)
	b.hasAny.Store(true)
}

func trimBookmarkSpace(raw string) string {
	if raw == "" || (raw[0] > ' ' && raw[len(raw)-1] > ' ') {
		return raw
	}
	return strings.TrimSpace(raw)
}

func NewCausalBookmark(raw string) *CausalBookmark {
	b := &CausalBookmark{ttl: DefaultBookmarkTTL}
	b.Set(raw)
	return b
}

func newCausalBookmarkWith(raw string, ttl time.Duration, nowFn func() time.Time) *CausalBookmark {
	if ttl <= 0 {
		ttl = DefaultBookmarkTTL
	}
	b := &CausalBookmark{ttl: ttl, nowFn: nowFn}
	b.Set(raw)
	return b
}

func (b *CausalBookmark) now() time.Time {
	if b.nowFn != nil {
		return b.nowFn()
	}
	return time.Now()
}

func (b *CausalBookmark) clone() *CausalBookmark {
	b.mu.RLock()
	out := &CausalBookmark{
		pinned: b.pinned,
		ttl:    b.ttl,
		nowFn:  b.nowFn,
	}
	if len(b.scoped) > 0 {
		out.scoped = make(map[string]*bookmarkEntry, len(b.scoped))
		for k, v := range b.scoped {
			out.scoped[k] = v
		}
	}
	out.current.Store(b.current.Load())
	out.fast.Store(b.fast.Load())
	out.hasAny.Store(b.hasAny.Load())
	b.mu.RUnlock()
	return out
}

func (b *CausalBookmark) effectiveTTL() time.Duration {
	if b.ttl > 0 {
		return b.ttl
	}
	return DefaultBookmarkTTL
}

func (b *CausalBookmark) Get() string {
	now := b.now()
	if e := b.current.Load(); e.active(now) {
		return e.raw
	}
	b.mu.RLock()
	pinned := b.pinned
	b.mu.RUnlock()
	if pinned != nil {
		return pinned.raw
	}
	return ""
}

func (b *CausalBookmark) Parsed() (ParsedBookmark, bool) {
	now := b.now()
	if e := b.current.Load(); e.active(now) {
		return e.parsed, true
	}
	b.mu.RLock()
	pinned := b.pinned
	b.mu.RUnlock()
	if pinned != nil {
		return pinned.parsed, true
	}
	return ParsedBookmark{}, false
}

func (b *CausalBookmark) Set(raw string) {
	parsed, ok := ParseBookmark(raw)
	b.mu.Lock()
	if !ok {
		b.pinned = nil
		b.scoped = nil
		b.current.Store(nil)
		b.syncFastLocked()
		b.mu.Unlock()
		return
	}
	entry := &bookmarkEntry{raw: trimBookmarkSpace(raw), parsed: parsed}
	b.pinned = entry
	b.current.Store(entry)
	b.syncFastLocked()
	b.mu.Unlock()
}

func (b *CausalBookmark) Observe(raw string) bool {
	return b.observeScope("", raw, b.now())
}

func (b *CausalBookmark) activeFor(scope string, now time.Time) string {
	if !b.hasAny.Load() {
		return ""
	}
	if f := b.fast.Load(); f != nil && (f.anyScope || f.scope == scope) && f.entry.active(now) {
		return f.entry.raw
	}
	return b.activeForSlow(scope, now)
}

func (b *CausalBookmark) activeForSlow(scope string, now time.Time) string {
	b.mu.RLock()
	pinned := b.pinned
	var scoped *bookmarkEntry
	var global *bookmarkEntry
	if b.scoped != nil {
		scoped = b.scoped[scope]
		if scope != "" {
			global = b.scoped[""]
		}
	}
	b.mu.RUnlock()
	if (scoped != nil && !scoped.active(now)) || (global != nil && !global.active(now)) {
		b.mu.Lock()
		if scoped != nil && !scoped.active(now) {
			if cur, ok := b.scoped[scope]; ok && !cur.active(now) {
				delete(b.scoped, scope)
			}
			scoped = nil
		}
		if global != nil && !global.active(now) {
			if cur, ok := b.scoped[""]; ok && !cur.active(now) {
				delete(b.scoped, "")
			}
			global = nil
		}
		b.syncFastLocked()
		b.mu.Unlock()
	}
	best := newerEntry(newerEntry(scoped, global), pinned)
	if best != nil {
		return best.raw
	}
	return ""
}

func newerEntry(left, right *bookmarkEntry) *bookmarkEntry {
	if left == nil {
		return right
	}
	if right == nil || !right.parsed.NewerThan(left.parsed) {
		return left
	}
	return right
}

func (b *CausalBookmark) observeScope(scope, raw string, now time.Time) bool {
	if raw == "" {
		return false
	}
	candidate, ok := ParseBookmark(raw)
	if !ok {
		return false
	}
	trimmed := trimBookmarkSpace(raw)
	expiresAt := now.Add(b.effectiveTTL())

	b.mu.Lock()
	if b.scoped == nil {
		b.scoped = make(map[string]*bookmarkEntry)
	}
	existing := b.scoped[scope]
	existingActive := existing != nil && existing.active(now)
	storeScoped := !existingActive || existing.raw == trimmed || candidate.NewerThan(existing.parsed)
	cur := b.current.Load()
	curActive := cur != nil && cur.active(now)
	storeCur := !curActive || candidate.NewerThan(cur.parsed) || (cur.raw == trimmed && !cur.expiresAt.IsZero())
	if !storeScoped && !storeCur {
		b.mu.Unlock()
		return false
	}
	next := &bookmarkEntry{raw: trimmed, parsed: candidate, expiresAt: expiresAt}
	updated := false
	if existingActive && existing.raw == trimmed {
		b.scoped[scope] = next
	} else if !existingActive || candidate.NewerThan(existing.parsed) {
		if existing == nil && len(b.scoped) >= maxScopedBookmarks {
			for k, v := range b.scoped {
				if !v.active(now) {
					delete(b.scoped, k)
				}
			}
			if len(b.scoped) >= maxScopedBookmarks {
				clear(b.scoped)
			}
		}
		b.scoped[scope] = next
		updated = true
	}

	if !curActive || candidate.NewerThan(cur.parsed) {
		b.current.Store(next)
		updated = true
	} else if cur.raw == trimmed && !cur.expiresAt.IsZero() {
		b.current.Store(next)
	}
	if storeScoped {
		b.syncFastLocked()
	}
	b.mu.Unlock()
	return updated
}

func (b *CausalBookmark) Reached(target string) bool {
	want, ok := ParseBookmark(target)
	if !ok {
		return true
	}
	now := b.now()
	cur := b.current.Load()
	if cur.active(now) {
		return !want.NewerThan(cur.parsed)
	}
	b.mu.RLock()
	pinned := b.pinned
	b.mu.RUnlock()
	if pinned != nil {
		return !want.NewerThan(pinned.parsed)
	}
	return false
}

func isGlobalRoute(path string) bool {
	route := path
	if idx := strings.IndexByte(route, '?'); idx >= 0 {
		route = route[:idx]
	}
	switch route {
	case "/discovery", "/health", "/ready", "/regions":
		return true
	}
	return false
}
