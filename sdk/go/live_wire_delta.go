package terrascale

import (
	"bytes"
	"encoding/json"
	"errors"
	"math"
	"strconv"
)

func fieldOpFromAny(v any) (liveWireFieldOp, bool) {
	arr, ok := v.([]any)
	if !ok || len(arr) < 2 {
		return liveWireFieldOp{}, false
	}
	kind, ok := arr[0].(string)
	if !ok || (kind != string(liveFieldSet) && kind != string(liveFieldUnset)) {
		return liveWireFieldOp{}, false
	}
	segments, ok := arr[1].([]any)
	if !ok || len(segments) == 0 || len(segments) > 64 {
		return liveWireFieldOp{}, false
	}
	path := make([]string, len(segments))
	for i, segment := range segments {
		switch s := segment.(type) {
		case string:
			path[i] = s
		case float64:
			if math.IsNaN(s) || math.IsInf(s, 0) || s < 0 || s != math.Trunc(s) || s > math.MaxInt32 {
				return liveWireFieldOp{}, false
			}
			path[i] = strconv.Itoa(int(s))
		case json.Number:
			idx, ok := parseNonNegIntBytes([]byte(s))
			if !ok {
				return liveWireFieldOp{}, false
			}
			path[i] = strconv.Itoa(idx)
		case int:
			if s < 0 || s > math.MaxInt32 {
				return liveWireFieldOp{}, false
			}
			path[i] = strconv.Itoa(s)
		case int64:
			if s < 0 || s > math.MaxInt32 {
				return liveWireFieldOp{}, false
			}
			path[i] = strconv.Itoa(int(s))
		default:
			return liveWireFieldOp{}, false
		}
	}
	op := liveWireFieldOp{Op: liveFieldOpKind(kind), Path: path}
	if op.Op == liveFieldSet {
		if len(arr) < 3 {
			return liveWireFieldOp{}, false
		}
		op.Value = arr[2]
	}
	return op, true
}

func changeFromAny(v any) (liveWireChange, bool) {
	arr, ok := v.([]any)
	if !ok || len(arr) < 3 {
		return liveWireChange{}, false
	}
	id, ok := arr[0].(string)
	if !ok {
		return liveWireChange{}, false
	}
	hash, ok := arr[1].(string)
	if !ok {
		return liveWireChange{}, false
	}
	rawOps, ok := arr[2].([]any)
	if !ok {
		return liveWireChange{}, false
	}
	ops := make([]liveWireFieldOp, len(rawOps))
	for i, raw := range rawOps {
		if ops[i], ok = fieldOpFromAny(raw); !ok {
			return liveWireChange{}, false
		}
	}
	return liveWireChange{ID: id, Hash: hash, Ops: ops}, true
}

func moveFromAny(v any) (liveWireMove, bool) {
	arr, ok := v.([]any)
	if !ok || len(arr) < 2 {
		return liveWireMove{}, false
	}
	id, ok := arr[0].(string)
	if !ok {
		return liveWireMove{}, false
	}
	switch after := arr[1].(type) {
	case nil:
		return liveWireMove{ID: id}, true
	case string:
		return liveWireMove{ID: id, AfterID: &after}, true
	}
	return liveWireMove{}, false
}

func decodeAny(b []byte) (any, bool) {
	if v, ok := decodeJSONAny(b); ok {
		return v, true
	}
	var v any
	if unmarshalExact(b, &v) != nil {
		return nil, false
	}
	return v, true
}

func (op *liveWireFieldOp) UnmarshalJSON(b []byte) error {
	v, ok := decodeAny(b)
	if ok {
		*op, ok = fieldOpFromAny(v)
	}
	if !ok {
		return invalidLiveWire("field operation")
	}
	return nil
}

func (op liveWireFieldOp) MarshalJSON() ([]byte, error) {
	return op.appendJSON(make([]byte, 0, 32))
}

func (op *liveWireFieldOp) appendJSON(b []byte) ([]byte, error) {
	b = append(b, '[')
	b = appendJSONString(b, string(op.Op))
	b = append(b, ',')
	b, _ = appendJSONValue(b, op.Path)
	if op.Op == liveFieldSet {
		b = append(b, ',')
		var err error
		if b, err = appendJSONValue(b, op.Value); err != nil {
			return nil, err
		}
	}
	return append(b, ']'), nil
}

func (c *liveWireChange) UnmarshalJSON(b []byte) error {
	v, ok := decodeAny(b)
	if ok {
		*c, ok = changeFromAny(v)
	}
	if !ok {
		return invalidLiveWire("change")
	}
	return nil
}

func (c liveWireChange) MarshalJSON() ([]byte, error) {
	b := make([]byte, 0, 64)
	b = append(b, '[')
	b = appendJSONString(b, c.ID)
	b = append(b, ',')
	b = appendJSONString(b, c.Hash)
	b = append(b, ",["...)
	for i := range c.Ops {
		if i > 0 {
			b = append(b, ',')
		}
		var err error
		if b, err = c.Ops[i].appendJSON(b); err != nil {
			return nil, err
		}
	}
	return append(b, "]]"...), nil
}

func (m *liveWireMove) UnmarshalJSON(b []byte) error {
	v, ok := decodeAny(b)
	if ok {
		*m, ok = moveFromAny(v)
	}
	if !ok {
		return invalidLiveWire("move")
	}
	return nil
}

func (m liveWireMove) MarshalJSON() ([]byte, error) {
	b := make([]byte, 0, 48)
	b = append(b, '[')
	b = appendJSONString(b, m.ID)
	if m.AfterID == nil {
		b = append(b, ",null"...)
	} else {
		b = append(b, ',')
		b = appendJSONString(b, *m.AfterID)
	}
	return append(b, ']'), nil
}

type wireRowAux struct {
	ID        wireString `json:"id"`
	H         wireString `json:"h"`
	CreatedAt wireString `json:"createdAt"`
	UpdatedAt wireString `json:"updatedAt"`
	Data      Document   `json:"data"`
}

func (r *wireRowAux) row() (liveWireRow, bool) {
	if !r.ID.ok || r.ID.s == "" || !r.H.ok || !r.CreatedAt.ok || !r.UpdatedAt.ok || r.Data == nil {
		return liveWireRow{}, false
	}
	return liveWireRow{ID: r.ID.s, H: r.H.s, CreatedAt: r.CreatedAt.s, UpdatedAt: r.UpdatedAt.s, Data: r.Data}, true
}

func (r *liveWireRow) UnmarshalJSON(b []byte) error {
	var aux wireRowAux
	if firstJSONByte(b) == '{' && unmarshalExact(b, &aux) == nil {
		if row, ok := aux.row(); ok {
			*r = row
			return nil
		}
	}
	return invalidLiveWire("row")
}

func validWireRow(r *liveWireRow) bool {
	return r.ID != "" && r.Data != nil
}

type deltaText string

func (d *deltaText) UnmarshalJSON(b []byte) error {
	s, _ := decodeJSONString(b)
	*d = deltaText(s)
	return nil
}

type deltaFlag bool

func (f *deltaFlag) UnmarshalJSON(b []byte) error {
	*f = deltaFlag(string(b) == "true")
	return nil
}

type deltaTotal struct {
	present bool
	has     bool
	v       int64
}

func (t *deltaTotal) UnmarshalJSON(b []byte) error {
	t.present = true
	t.v, t.has = parseWireTotal(b)
	return nil
}

func parseWireTotal(b []byte) (int64, bool) {
	if len(b) == 0 || !isJSONNumberStart(b[0]) {
		return 0, false
	}
	s := string(b)
	if n, err := strconv.ParseInt(s, 10, 64); err == nil {
		return n, true
	}
	f, err := strconv.ParseFloat(s, 64)
	if (err != nil && !errors.Is(err, strconv.ErrRange)) || math.IsInf(f, 0) || math.IsNaN(f) {
		return 0, false
	}
	return clampInt64(math.Trunc(f)), true
}

func clampInt64(f float64) int64 {
	if f >= math.MaxInt64 {
		return math.MaxInt64
	}
	if f <= math.MinInt64 {
		return math.MinInt64
	}
	return int64(f)
}

type deltaIDs struct {
	present, ok bool
	v           []string
}

func (d *deltaIDs) UnmarshalJSON(b []byte) error {
	*d = deltaIDs{present: true}
	if firstJSONByte(b) != '[' {
		return nil
	}
	if ids, ok := fastIDs(b); ok {
		d.v, d.ok = ids, true
		return nil
	}
	items, ok := decodeJSONArray(b)
	if !ok {
		return nil
	}
	ids := make([]string, len(items))
	for i, item := range items {
		s, ok := item.(string)
		if !ok {
			return nil
		}
		ids[i] = s
	}
	d.v, d.ok = ids, true
	return nil
}

type deltaRows struct {
	present, ok bool
	v           []liveWireRow
}

func (d *deltaRows) UnmarshalJSON(b []byte) error {
	*d = deltaRows{present: true}
	if firstJSONByte(b) != '[' {
		return nil
	}
	if rows, ok := fastRows(b); ok {
		d.v, d.ok = rows, true
		return nil
	}
	var items []wireRowAux
	if unmarshalExact(b, &items) != nil {
		return nil
	}
	rows := make([]liveWireRow, len(items))
	for i := range items {
		row, ok := items[i].row()
		if !ok {
			return nil
		}
		rows[i] = row
	}
	d.v, d.ok = rows, true
	return nil
}

type deltaChanges struct {
	present, ok bool
	v           []liveWireChange
}

func (d *deltaChanges) UnmarshalJSON(b []byte) error {
	*d = deltaChanges{present: true}
	if firstJSONByte(b) != '[' {
		return nil
	}
	if changes, ok := fastChanges(b); ok {
		d.v, d.ok = changes, true
		return nil
	}
	items, ok := decodeJSONArray(b)
	if !ok {
		return nil
	}
	changes := make([]liveWireChange, len(items))
	for i, item := range items {
		change, ok := changeFromAny(item)
		if !ok {
			return nil
		}
		changes[i] = change
	}
	d.v, d.ok = changes, true
	return nil
}

type deltaMoves struct {
	present, ok bool
	v           []liveWireMove
}

func (d *deltaMoves) UnmarshalJSON(b []byte) error {
	*d = deltaMoves{present: true}
	if firstJSONByte(b) != '[' {
		return nil
	}
	items, ok := decodeJSONArray(b)
	if !ok {
		return nil
	}
	moves := make([]liveWireMove, len(items))
	for i, item := range items {
		move, ok := moveFromAny(item)
		if !ok {
			return nil
		}
		moves[i] = move
	}
	d.v, d.ok = moves, true
	return nil
}

type deltaAggregates struct {
	ok       bool
	raw      bool
	v        []LiveAggregateRow
	rawBytes []byte
}

func (d *deltaAggregates) UnmarshalJSON(b []byte) error {
	*d = deltaAggregates{}
	if firstJSONByte(b) != '[' {
		return nil
	}
	items, ok := decodeJSONArray(b)
	if !ok {
		return nil
	}
	rows := make([]LiveAggregateRow, 0, len(items))
	for _, item := range items {
		if row, ok := item.(map[string]any); ok {
			rows = append(rows, row)
		}
	}
	d.v, d.ok = rows, true
	return nil
}

type deltaWire struct {
	D     deltaText       `json:"d"`
	Reset deltaFlag       `json:"reset"`
	Total deltaTotal      `json:"total"`
	Rm    deltaIDs        `json:"rm"`
	Put   deltaRows       `json:"put"`
	Chg   deltaChanges    `json:"chg"`
	Mv    deltaMoves      `json:"mv"`
	Agg   deltaAggregates `json:"agg"`
}

func decodeDeltaWire(b []byte) (*deltaWire, bool) {
	if firstJSONByte(b) != '{' {
		return nil, false
	}
	d := new(deltaWire)
	if fastDeltaWire(b, d) {
		return d, true
	}
	*d = deltaWire{}
	if unmarshalExact(b, d) != nil {
		return nil, false
	}
	return d, true
}

func fastDeltaWire(b []byte, d *deltaWire) bool {
	return scanJSONObject(b, func(key string, raw []byte) bool {
		name, ok := knownJSONKey(key, "d", "reset", "total", "rm", "put", "chg", "mv", "agg")
		if !ok {
			return false
		}
		var target json.Unmarshaler
		switch name {
		case "":
			return true
		case "d":
			target = &d.D
		case "reset":
			target = &d.Reset
		case "total":
			target = &d.Total
		case "rm":
			target = &d.Rm
		case "put":
			target = &d.Put
		case "chg":
			target = &d.Chg
		case "mv":
			target = &d.Mv
		case "agg":
			target = &d.Agg
		}
		return target.UnmarshalJSON(raw) == nil
	})
}

func (d *liveWireQueryDelta) wire() *deltaWire {
	w := &deltaWire{D: deltaText(d.D), Reset: deltaFlag(d.Reset)}
	if d.HasTotal || d.Total != nil {
		w.Total.present = true
		if d.Total != nil {
			w.Total.has, w.Total.v = true, *d.Total
		}
	}
	if d.Rm != nil {
		w.Rm = deltaIDs{present: true, ok: true, v: d.Rm}
	}
	if d.Put != nil {
		w.Put = deltaRows{present: true, ok: true, v: d.Put}
		for i := range d.Put {
			if !validWireRow(&d.Put[i]) {
				w.Put.ok = false
				break
			}
		}
	}
	if d.Chg != nil {
		w.Chg = deltaChanges{present: true, ok: true, v: d.Chg}
	}
	if d.Mv != nil {
		w.Mv = deltaMoves{present: true, ok: true, v: d.Mv}
	}
	if d.Agg != nil {
		w.Agg = deltaAggregates{ok: true, v: d.Agg}
	}
	return w
}

func (d *liveWireQueryDelta) UnmarshalJSON(b []byte) error {
	w, ok := decodeDeltaWire(b)
	if !ok || (w.Rm.present && !w.Rm.ok) || (w.Put.present && !w.Put.ok) || (w.Chg.present && !w.Chg.ok) || (w.Mv.present && !w.Mv.ok) {
		return invalidLiveWire("query delta")
	}
	*d = liveWireQueryDelta{D: string(w.D), Reset: bool(w.Reset), HasTotal: w.Total.present, Rm: w.Rm.v, Put: w.Put.v, Chg: w.Chg.v, Mv: w.Mv.v}
	if w.Total.has {
		d.Total = Ptr(w.Total.v)
	}
	if w.Agg.ok {
		d.Agg = w.Agg.v
	}
	return nil
}

func (d liveWireQueryDelta) MarshalJSON() ([]byte, error) {
	b := make([]byte, 0, 128)
	b = append(b, '{')
	sep := func() {
		if len(b) > 1 {
			b = append(b, ',')
		}
	}
	if d.D != "" {
		b = append(b, `"d":`...)
		b = appendJSONString(b, d.D)
	}
	if d.Reset {
		sep()
		b = append(b, `"reset":true`...)
	}
	if d.HasTotal || d.Total != nil {
		sep()
		b = append(b, `"total":`...)
		if d.Total == nil {
			b = append(b, "null"...)
		} else {
			b = strconv.AppendInt(b, *d.Total, 10)
		}
	}
	fields := [...]struct {
		key string
		set bool
		val any
	}{
		{`"rm":`, d.Rm != nil, d.Rm},
		{`"put":`, d.Put != nil, d.Put},
		{`"chg":`, d.Chg != nil, d.Chg},
		{`"mv":`, d.Mv != nil, d.Mv},
		{`"agg":`, d.Agg != nil, d.Agg},
	}
	for i := range fields {
		if !fields[i].set {
			continue
		}
		sep()
		b = append(b, fields[i].key...)
		data, err := marshalJSON(fields[i].val)
		if err != nil {
			return nil, err
		}
		b = append(b, data...)
	}
	return append(b, '}'), nil
}

func fastAggregates(p *fastJSON, agg *deltaAggregates, store *liveStore) bool {
	start := p.i
	if store != nil {
		end, ok := fastSkipAggArray(p.b, start)
		if !ok {
			return false
		}
		p.i = end
		if end-start <= sseMaxRetained {
			*agg = deltaAggregates{ok: true, raw: true, rawBytes: p.b[start:end]}
			return true
		}
		p.i = start
	}
	rows, ok := fastParseAggAt(p, nil)
	if !ok {
		return false
	}
	*agg = deltaAggregates{ok: true, v: rows}
	return true
}

func fastParseAggRows(raw []byte, prev []LiveAggregateRow) []LiveAggregateRow {
	p := fastJSON{b: raw}
	rows, ok := fastParseAggAt(&p, prev)
	if !ok {
		return prev
	}
	return rows
}

func fastParseAggAt(p *fastJSON, prev []LiveAggregateRow) ([]LiveAggregateRow, bool) {
	rows := make([]LiveAggregateRow, 0, max(len(prev), 4))
	ok := p.list(func() bool {
		if p.i >= len(p.b) {
			return false
		}
		if p.b[p.i] != '{' {
			_, ok := p.value(1)
			return ok
		}
		var before map[string]any
		if i := len(rows); i < len(prev) {
			before = prev[i]
		}
		row, same, ok := p.objectSame(1, before)
		if !ok {
			return false
		}
		if same {
			row = before
		}
		rows = append(rows, row)
		return true
	})
	return rows, ok
}

func (s *liveStore) applyAggregatesLocked(agg *deltaAggregates) {
	if !agg.raw {
		s.aggHasRaw = false
		s.aggPending = false
		if next, changed := shareAggregates(s.aggregates, agg.v); changed {
			s.aggregates = next
			s.aggGen++
		}
		return
	}
	if s.aggHasRaw && bytes.Equal(s.aggRawBuf, agg.rawBytes) {
		return
	}
	s.aggRawBuf = append(s.aggRawBuf[:0], agg.rawBytes...)
	s.aggHasRaw = true
	s.aggPending = true
	s.aggGen++
}
