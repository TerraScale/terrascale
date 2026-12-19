package terrascale

import (
	"strings"
	"sync/atomic"
	"time"
)

type affinityEntry struct {
	value   []string
	expires int64
}

type regionAffinity struct {
	current atomic.Pointer[affinityEntry]
}

func parseAffinity(raw string) (int64, bool) {
	dot := strings.LastIndexByte(raw, '.')
	if dot <= 0 {
		return 0, false
	}
	expires, ok := parseDigits(raw[dot+1:])
	if !ok || expires > 1<<62 {
		return 0, false
	}
	return int64(expires), true
}

func (a *regionAffinity) observe(raw string) {
	cur := a.current.Load()
	if cur != nil && cur.value[0] == raw {
		return
	}
	expires, ok := parseAffinity(raw)
	if !ok {
		return
	}
	next := &affinityEntry{value: []string{raw}, expires: expires}
	for {
		if cur != nil && cur.expires > expires {
			return
		}
		if a.current.CompareAndSwap(cur, next) {
			return
		}
		cur = a.current.Load()
	}
}

func (a *regionAffinity) empty() bool {
	return a.current.Load() == nil
}

func (a *regionAffinity) header(now time.Time) []string {
	cur := a.current.Load()
	if cur == nil {
		return nil
	}
	if cur.expires <= now.Unix() {
		a.current.CompareAndSwap(cur, nil)
		return nil
	}
	return cur.value
}

func (a *regionAffinity) inherit(from *regionAffinity) {
	a.current.Store(from.current.Load())
}
