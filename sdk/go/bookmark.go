package terrascale

import (
	"math/bits"
	"strings"
	"sync/atomic"
)

type ParsedBookmark struct {
	OriginNode string
	Seq        uint64
	HLC        uint64
}

const (
	bmOnes  = 0x0101010101010101
	bmHighs = 0x8080808080808080
	bmZeros = 0x3030303030303030
)

var bmPow10 = [...]uint64{1, 10, 100, 1000, 10000, 100000, 1000000, 10000000, 100000000}

func bmLoad(s string) uint64 {
	_ = s[7]
	return uint64(s[0]) | uint64(s[1])<<8 | uint64(s[2])<<16 | uint64(s[3])<<24 |
		uint64(s[4])<<32 | uint64(s[5])<<40 | uint64(s[6])<<48 | uint64(s[7])<<56
}

func bmNonDigits(a uint64) uint64 {
	return (((a &^ bmHighs) + 0x7676767676767676) | a) & bmHighs
}

func bmDigits8(a uint64) uint64 {
	a = a*10 + a>>8
	return ((a&0x000000FF000000FF)*(100+1000000<<32) + ((a>>16)&0x000000FF000000FF)*(1+10000<<32)) >> 32
}

func ParseBookmark(text string) (ParsedBookmark, bool) {
	n := len(text)
	if n < 16 || text[0] <= ' ' || text[0] >= 0x80 {
		return parseBookmarkSlow(text)
	}
	p := 0
	x := bmLoad(text) ^ 0x3a3a3a3a3a3a3a3a
	if z := (x - bmOnes) &^ x & bmHighs; z != 0 {
		p = bits.TrailingZeros64(z) >> 3
	} else {
		p = 8
		for p < n && text[p] != ':' {
			p++
		}
	}
	if p == 0 || p+9 > n {
		return parseBookmarkSlow(text)
	}
	a := bmLoad(text[p+1:]) ^ bmZeros
	m := bmNonDigits(a)
	if m == 0 {
		return parseBookmarkSlow(text)
	}
	k := bits.TrailingZeros64(m) >> 3
	q := p + 1 + k
	if k == 0 || text[q] != ':' {
		return parseBookmarkSlow(text)
	}
	seq := bmDigits8(a << (64 - 8*k))
	i := q + 1
	if n-i > 19 || n-i < 1 {
		return parseBookmarkSlow(text)
	}
	var hlc uint64
	for n-i >= 8 {
		a := bmLoad(text[i:]) ^ bmZeros
		if bmNonDigits(a) != 0 {
			return parseBookmarkSlow(text)
		}
		hlc = hlc*100000000 + bmDigits8(a)
		i += 8
	}
	if r := n - i; r > 0 {
		a := (bmLoad(text[n-8:]) ^ bmZeros) &^ (1<<(64-8*r) - 1)
		if bmNonDigits(a) != 0 {
			return parseBookmarkSlow(text)
		}
		hlc = hlc*bmPow10[r] + bmDigits8(a)
	}
	return ParsedBookmark{OriginNode: text[:p], Seq: seq, HLC: hlc}, true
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
	raw    string
	parsed ParsedBookmark
}

type CausalBookmark struct {
	current atomic.Pointer[bookmarkEntry]
}

func NewCausalBookmark(raw string) *CausalBookmark {
	b := &CausalBookmark{}
	b.Set(raw)
	return b
}

func (b *CausalBookmark) Get() string {
	if e := b.current.Load(); e != nil {
		return e.raw
	}
	return ""
}

func (b *CausalBookmark) Parsed() (ParsedBookmark, bool) {
	if e := b.current.Load(); e != nil {
		return e.parsed, true
	}
	return ParsedBookmark{}, false
}

func (b *CausalBookmark) Set(raw string) {
	parsed, ok := ParseBookmark(raw)
	if !ok {
		b.current.Store(nil)
		return
	}
	b.current.Store(&bookmarkEntry{raw: strings.TrimSpace(raw), parsed: parsed})
}

func (b *CausalBookmark) Observe(raw string) bool {
	if raw == "" {
		return false
	}
	cur := b.current.Load()
	if cur != nil && cur.raw == raw {
		return false
	}
	candidate, ok := ParseBookmark(raw)
	if !ok {
		return false
	}
	var next *bookmarkEntry
	for {
		if cur != nil && !candidate.NewerThan(cur.parsed) {
			return false
		}
		if next == nil {
			next = &bookmarkEntry{raw: strings.TrimSpace(raw), parsed: candidate}
		}
		if b.current.CompareAndSwap(cur, next) {
			return true
		}
		cur = b.current.Load()
	}
}

func (b *CausalBookmark) Reached(target string) bool {
	want, ok := ParseBookmark(target)
	if !ok {
		return true
	}
	cur := b.current.Load()
	if cur == nil {
		return false
	}
	return !want.NewerThan(cur.parsed)
}
