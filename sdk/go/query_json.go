package terrascale

import (
	"strconv"
	"sync/atomic"
)

type queryExt struct {
	include      []IncludeSpec
	sel          []string
	selExpr      []SelectExpr
	cursor       string
	bigLimit     int
	bigOffset    int
	hasBigLimit  bool
	hasBigOffset bool
}

const (
	queryHasLimit uint8 = 1 << iota
	queryHasOffset
	queryHasTotal
	queryTotal
)

const (
	qSeqShift    = 0
	qSeqMask     = 0xf
	qNWhereShift = 4
	qNWhereMask  = 0x7
	qNSortShift  = 7
	qNSortMask   = 0x3
	qFlagsShift  = 9
	qFlagsMask   = 0xf
	qLimitShift  = 13
	qLimitMask   = (1 << 25) - 1
	qOffsetShift = 38
	qOffsetMask  = (1 << 26) - 1
)

type queryState struct {
	where *filterLink
	sort  *sortLink
	ext   *queryExt
	pack  uint64
}

func (st *queryState) seq() uint32   { return uint32(st.pack & qSeqMask) }
func (st *queryState) nWhere() uint8 { return uint8((st.pack >> qNWhereShift) & qNWhereMask) }
func (st *queryState) nSort() uint8  { return uint8((st.pack >> qNSortShift) & qNSortMask) }
func (st *queryState) flags() uint8  { return uint8((st.pack >> qFlagsShift) & qFlagsMask) }
func (st *queryState) limit() int    { return int((st.pack >> qLimitShift) & qLimitMask) }
func (st *queryState) offset() int   { return int((st.pack >> qOffsetShift) & qOffsetMask) }
func (st *queryState) cursor() string {
	if st.ext != nil {
		return st.ext.cursor
	}
	return ""
}

func (st *queryState) setLimit(n int) {
	st.pack |= uint64(queryHasLimit) << qFlagsShift
	if uint(n) <= qLimitMask {
		st.pack = st.pack&^(uint64(qLimitMask)<<qLimitShift) | (uint64(n) << qLimitShift)
		if st.ext != nil {
			ext := *st.ext
			ext.hasBigLimit = false
			ext.bigLimit = 0
			st.ext = &ext
		}
		return
	}
	ext := &queryExt{}
	if st.ext != nil {
		*ext = *st.ext
	}
	ext.hasBigLimit = true
	ext.bigLimit = n
	st.ext = ext
}

func (st *queryState) setOffset(n int) {
	st.pack |= uint64(queryHasOffset) << qFlagsShift
	if uint(n) <= qOffsetMask {
		st.pack = st.pack&^(uint64(qOffsetMask)<<qOffsetShift) | (uint64(n) << qOffsetShift)
		if st.ext != nil {
			ext := *st.ext
			ext.hasBigOffset = false
			ext.bigOffset = 0
			st.ext = &ext
		}
		return
	}
	ext := &queryExt{}
	if st.ext != nil {
		*ext = *st.ext
	}
	ext.hasBigOffset = true
	ext.bigOffset = n
	st.ext = ext
}

func (st *queryState) clearOffset() {
	st.pack &^= (uint64(queryHasOffset) << qFlagsShift) | (uint64(qOffsetMask) << qOffsetShift)
	if st.ext != nil && st.ext.hasBigOffset {
		ext := *st.ext
		ext.hasBigOffset = false
		ext.bigOffset = 0
		st.ext = &ext
	}
}

func (st *queryState) setTotal(v bool) {
	st.pack = st.pack&^(uint64(queryTotal)<<qFlagsShift) | (uint64(queryHasTotal) << qFlagsShift)
	if v {
		st.pack |= uint64(queryTotal) << qFlagsShift
	}
}

func (st *queryState) applyExt(req *QueryRequest) {
	ext := st.ext
	if len(ext.include) > 0 {
		req.Include = make([]IncludeSpec, len(ext.include))
		for i := range ext.include {
			req.Include[i] = cloneInclude(&ext.include[i], false)
		}
	}
	if ext.sel != nil {
		req.Select = make([]string, len(ext.sel))
		copy(req.Select, ext.sel)
	}
	req.SelectExprs = cloneSelectExprs(ext.selExpr)
	req.Cursor = ext.cursor
}

func (st *queryState) applyFlags(req *QueryRequest) {
	flags := st.flags()
	lim := st.limit()
	off := st.offset()
	if st.ext != nil {
		if st.ext.hasBigLimit {
			lim = st.ext.bigLimit
		}
		if st.ext.hasBigOffset {
			off = st.ext.bigOffset
		}
	}
	if flags&(queryHasLimit|queryHasOffset) == queryHasLimit|queryHasOffset {
		pair := new([2]int)
		pair[0], pair[1] = lim, off
		req.Limit, req.Offset = &pair[0], &pair[1]
	} else if flags&queryHasLimit != 0 {
		v := lim
		req.Limit = &v
	} else if flags&queryHasOffset != 0 {
		v := off
		req.Offset = &v
	}
	if flags&queryHasTotal != 0 {
		v := flags&queryTotal != 0
		req.IncludeTotal = &v
	}
}

const (
	tapeMaxWhere   = 4
	tapeMaxSort    = 2
	tapeMaxBuilder = 9
)

const (
	qOpEq uint8 = iota + 1
	qOpNeq
	qOpGt
	qOpGte
	qOpLt
	qOpLte
	qOpContains
	qOpIContains
	qOpStartsWith
	qOpEndsWith
	qOpArrayContains
	qOpExists
	qOpIsNull
	qOpIsNotNull
)

var qOpTable = [15]FilterOp{
	qOpEq:            OpEq,
	qOpNeq:           OpNeq,
	qOpGt:            OpGt,
	qOpGte:           OpGte,
	qOpLt:            OpLt,
	qOpLte:           OpLte,
	qOpContains:      OpContains,
	qOpIContains:     OpIContains,
	qOpStartsWith:    OpStartsWith,
	qOpEndsWith:      OpEndsWith,
	qOpArrayContains: OpArrayContains,
	qOpExists:        OpExists,
	qOpIsNull:        OpIsNull,
	qOpIsNotNull:     OpIsNull,
}

type qKV struct {
	field string
	value any
}

func (l qKV) writeFilterNode(op uint8, dst *FilterNode) {
	dst.Field = l.field
	if op == qOpIsNull {
		dst.Op = OpIsNull
		return
	}
	if op == qOpIsNotNull {
		dst.Op = OpIsNull
		dst.Value = false
		dst.HasValue = true
		return
	}
	dst.Op = qOpTable[op]
	dst.Value = l.value
	dst.HasValue = true
}

func (l qKV) toFilterNode(op uint8) FilterNode {
	var n FilterNode
	l.writeFilterNode(op, &n)
	return n
}

func writeSortSpecDir(field string, dirCode uint8, dst *SortSpec) {
	dst.Field = field
	if dirCode == 0 {
		dst.Direction = Asc
	} else {
		dst.Direction = Desc
	}
}

type queryTape[T any] struct {
	builders [tapeMaxBuilder]QueryBuilder[T]
	where    [tapeMaxWhere]qKV
	sort     [tapeMaxSort]string
	seq      atomic.Uint32
	whereOps [tapeMaxWhere]uint8
	sortDirs [tapeMaxSort]uint8
}

type reqSlab1 struct {
	filter FilterNode
	sorts  [2]SortSpec
	limit  int
	offset int
	total  bool
}

type reqSlab4 struct {
	filters [5]FilterNode
	sorts   [2]SortSpec
	limit   int
	offset  int
	total   bool
}

func buildTapeRequest[T any](t *queryTape[T], st *queryState) QueryRequest {
	pack := st.pack
	nw := int((pack >> qNWhereShift) & qNWhereMask)
	ns := int((pack >> qNSortShift) & qNSortMask)
	flags := uint8((pack >> qFlagsShift) & qFlagsMask)
	var req QueryRequest
	if nw == 1 {
		slab := new(reqSlab1)
		t.where[0].writeFilterNode(t.whereOps[0], &slab.filter)
		req.Where = &slab.filter
		if ns > 0 {
			for i := 0; i < ns; i++ {
				writeSortSpecDir(t.sort[i], t.sortDirs[i], &slab.sorts[i])
			}
			req.Sort = slab.sorts[:ns:ns]
		}
		if flags&queryHasLimit != 0 {
			slab.limit = int((pack >> qLimitShift) & qLimitMask)
			req.Limit = &slab.limit
		}
		if flags&queryHasOffset != 0 {
			slab.offset = int((pack >> qOffsetShift) & qOffsetMask)
			req.Offset = &slab.offset
		}
		if flags&queryHasTotal != 0 {
			slab.total = flags&queryTotal != 0
			req.IncludeTotal = &slab.total
		}
		return req
	}
	slab := new(reqSlab4)
	for i := 0; i < nw; i++ {
		t.where[i].writeFilterNode(t.whereOps[i], &slab.filters[i])
	}
	root := &slab.filters[nw]
	root.Op = OpAnd
	root.Children = slab.filters[:nw:nw]
	req.Where = root
	if ns > 0 {
		for i := 0; i < ns; i++ {
			writeSortSpecDir(t.sort[i], t.sortDirs[i], &slab.sorts[i])
		}
		req.Sort = slab.sorts[:ns:ns]
	}
	if flags&queryHasLimit != 0 {
		slab.limit = int((pack >> qLimitShift) & qLimitMask)
		req.Limit = &slab.limit
	}
	if flags&queryHasOffset != 0 {
		slab.offset = int((pack >> qOffsetShift) & qOffsetMask)
		req.Offset = &slab.offset
	}
	if flags&queryHasTotal != 0 {
		slab.total = flags&queryTotal != 0
		req.IncludeTotal = &slab.total
	}
	return req
}

func flushTapeWhere(leaves []qKV, ops []uint8, existing *filterLink) *filterLink {
	var prev *filterLink
	for i := range leaves {
		prev = &filterLink{prev: prev, op: OpAnd, node: leaves[i].toFilterNode(ops[i])}
	}
	if existing != nil {
		var stack [16]*filterLink
		links := stack[:0]
		for x := existing; x != nil; x = x.prev {
			links = append(links, x)
		}
		for i := len(links) - 1; i >= 0; i-- {
			prev = &filterLink{prev: prev, op: links[i].op, node: cloneFilter(&links[i].node)}
		}
	}
	return prev
}

func flushTapeSort(sorts []string, dirs []uint8, existing *sortLink) *sortLink {
	var prev *sortLink
	for i := range sorts {
		var spec SortSpec
		writeSortSpecDir(sorts[i], dirs[i], &spec)
		prev = &sortLink{prev: prev, spec: spec}
	}
	if existing != nil {
		var stack [16]*sortLink
		links := stack[:0]
		for x := existing; x != nil; x = x.prev {
			links = append(links, x)
		}
		for i := len(links) - 1; i >= 0; i-- {
			s := links[i].spec
			s.Expr = cloneExprPtr(s.Expr)
			prev = &sortLink{prev: prev, spec: s}
		}
	}
	return prev
}

func appendSortSpecs(b []byte, sorts []SortSpec) ([]byte, error) {
	b = append(b, '[')
	for i := range sorts {
		if i > 0 {
			b = append(b, ',')
		}
		s := &sorts[i]
		if s.Expr != nil {
			var err error
			if b, err = appendSortSpec(b, s); err != nil {
				return nil, err
			}
			continue
		}
		b = append(b, `{"field":`...)
		b = appendJSONString(b, s.Field)
		switch s.Direction {
		case "":
		case Asc:
			b = append(b, `,"direction":"asc"`...)
		case Desc:
			b = append(b, `,"direction":"desc"`...)
		default:
			b = append(b, `,"direction":`...)
			b = appendJSONString(b, string(s.Direction))
		}
		b = append(b, '}')
	}
	return append(b, ']'), nil
}

func appendStrings(b []byte, values []string) []byte {
	b = append(b, '[')
	for i, v := range values {
		if i > 0 {
			b = append(b, ',')
		}
		b = appendJSONString(b, v)
	}
	return append(b, ']')
}

func appendIncludeSpecs(b []byte, specs []IncludeSpec) ([]byte, error) {
	b = append(b, '[')
	for i := range specs {
		if i > 0 {
			b = append(b, ',')
		}
		var err error
		if b, err = specs[i].AppendJSON(b); err != nil {
			return nil, err
		}
	}
	return append(b, ']'), nil
}

func (s *IncludeSpec) AppendJSON(b []byte) ([]byte, error) {
	b = append(b, `{"relation":`...)
	b = appendJSONString(b, s.Relation)
	if s.As != "" {
		b = append(b, `,"as":`...)
		b = appendJSONString(b, s.As)
	}
	var err error
	if s.Where != nil {
		b = append(b, `,"where":`...)
		if b, err = s.Where.AppendJSON(b); err != nil {
			return nil, err
		}
	}
	if len(s.Sort) > 0 {
		b = append(b, `,"sort":`...)
		if b, err = appendSortSpecs(b, s.Sort); err != nil {
			return nil, err
		}
	}
	if s.Limit != nil {
		b = append(b, `,"limit":`...)
		b = strconv.AppendInt(b, int64(*s.Limit), 10)
	}
	if len(s.Include) > 0 {
		b = append(b, `,"include":`...)
		if b, err = appendIncludeSpecs(b, s.Include); err != nil {
			return nil, err
		}
	}
	return append(b, '}'), nil
}

func (r *QueryRequest) AppendJSON(b []byte) ([]byte, error) {
	b = append(b, '{')
	sep := false
	var err error
	if r.Where != nil {
		b = append(b, `"where":`...)
		if b, err = r.Where.AppendJSON(b); err != nil {
			return nil, err
		}
		sep = true
	}
	if len(r.Sort) > 0 {
		if sep {
			b = append(b, `,"sort":`...)
		} else {
			b = append(b, `"sort":`...)
			sep = true
		}
		if b, err = appendSortSpecs(b, r.Sort); err != nil {
			return nil, err
		}
	}
	if len(r.Include) > 0 {
		if sep {
			b = append(b, `,"include":`...)
		} else {
			b = append(b, `"include":`...)
			sep = true
		}
		if b, err = appendIncludeSpecs(b, r.Include); err != nil {
			return nil, err
		}
	}
	if len(r.SelectExprs) > 0 {
		if sep {
			b = append(b, `,"select":`...)
		} else {
			b = append(b, `"select":`...)
			sep = true
		}
		if b, err = appendSelect(b, r.Select, r.SelectExprs); err != nil {
			return nil, err
		}
	} else if len(r.Select) > 0 {
		if sep {
			b = append(b, `,"select":`...)
		} else {
			b = append(b, `"select":`...)
			sep = true
		}
		b = appendStrings(b, r.Select)
	}
	if r.Limit != nil {
		if sep {
			b = append(b, `,"limit":`...)
		} else {
			b = append(b, `"limit":`...)
			sep = true
		}
		b = appendSmallInt(b, int64(*r.Limit))
	}
	if r.Offset != nil {
		if sep {
			b = append(b, `,"offset":`...)
		} else {
			b = append(b, `"offset":`...)
			sep = true
		}
		b = appendSmallInt(b, int64(*r.Offset))
	}
	if r.Cursor != "" {
		if sep {
			b = append(b, `,"cursor":`...)
		} else {
			b = append(b, `"cursor":`...)
			sep = true
		}
		b = appendJSONString(b, r.Cursor)
	}
	if r.IncludeTotal != nil {
		if sep {
			b = append(b, `,"includeTotal":`...)
		} else {
			b = append(b, `"includeTotal":`...)
		}
		b = strconv.AppendBool(b, *r.IncludeTotal)
	}
	return append(b, '}'), nil
}
