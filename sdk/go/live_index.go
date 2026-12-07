package terrascale

import (
	"maps"
	"sync"
	"sync/atomic"
	"weak"
)

type liveEdit struct {
	id  string
	row *LiveRow
}

type liveIndex struct {
	items   []*LiveRow
	once    sync.Once
	byID    atomic.Pointer[map[string]*LiveRow]
	parent  weak.Pointer[liveIndex]
	edits   []liveEdit
	depth   int
	pubOnce sync.Once
	pub     map[string]*LiveRow
}

const (
	liveIndexWalk     = 32
	liveIndexMaxDepth = 16
	liveIndexMaxEdits = 64
)

func (x *liveIndex) public() map[string]*LiveRow {
	x.pubOnce.Do(func() {
		x.pub = maps.Clone(x.full())
	})
	return x.pub
}

func (x *liveIndex) full() map[string]*LiveRow {
	if m := x.byID.Load(); m != nil {
		return *m
	}
	x.once.Do(func() {
		var stack [liveIndexMaxDepth + 1]*liveIndex
		chain := stack[:0]
		n := x
		var base *map[string]*LiveRow
		for {
			if base = n.byID.Load(); base != nil {
				break
			}
			p := n.parent.Value()
			if p == nil {
				break
			}
			chain = append(chain, n)
			n = p
		}
		var m map[string]*LiveRow
		switch {
		case base != nil:
			m = maps.Clone(*base)
		case n == x:
			m = buildLiveIndex(x.items)
		default:
			m = maps.Clone(n.full())
		}
		for i := len(chain) - 1; i >= 0; i-- {
			for _, e := range chain[i].edits {
				if e.row == nil {
					delete(m, e.id)
				} else {
					m[e.id] = e.row
				}
			}
		}
		x.byID.Store(&m)
	})
	return *x.byID.Load()
}

func (x *liveIndex) lookup(id string) (*LiveRow, bool) {
	n := x
	for hops := 0; hops < liveIndexWalk; hops++ {
		if m := n.byID.Load(); m != nil {
			row, ok := (*m)[id]
			return row, ok
		}
		p := n.parent.Value()
		if p == nil {
			break
		}
		for i := len(n.edits) - 1; i >= 0; i-- {
			if n.edits[i].id == id {
				row := n.edits[i].row
				return row, row != nil
			}
		}
		n = p
	}
	row, ok := x.full()[id]
	return row, ok
}

func buildLiveIndex(items []*LiveRow) map[string]*LiveRow {
	m := make(map[string]*LiveRow, len(items))
	for _, row := range items {
		m[row.ID] = row
	}
	return m
}

func (s *liveStore) nextCellLocked(items []*LiveRow, fromServer bool) *liveIndex {
	prev := s.cell
	touched := s.touched
	s.touched = touched[:0]
	chain := fromServer && s.cellServer && !s.rebase && prev != nil
	s.rebase = false
	s.cellServer = fromServer
	if !chain {
		return &liveIndex{items: items}
	}
	depth := 1
	if prev.byID.Load() == nil {
		depth = prev.depth + 1
	}
	if depth > liveIndexMaxDepth {
		return &liveIndex{items: items}
	}
	edits := make([]liveEdit, len(touched))
	for i, id := range touched {
		edits[i].id = id
		if n, ok := s.rows[id]; ok && !n.detached {
			edits[i].row = n.row
		}
	}
	return &liveIndex{items: items, edits: edits, depth: depth, parent: weak.Make(prev)}
}
