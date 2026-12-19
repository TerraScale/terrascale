package terrascale

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"errors"
	"math"
	"strconv"
	"sync"
	"unicode/utf8"
)

type LiveWatermark struct {
	E  json.Number            `json:"e"`
	N  string                 `json:"n"`
	S  json.Number            `json:"s"`
	VV map[string]json.Number `json:"vv"`
}

type liveFieldOpKind string

const (
	liveFieldSet   liveFieldOpKind = "="
	liveFieldUnset liveFieldOpKind = "-"
)

type liveWireFieldOp struct {
	Op    liveFieldOpKind
	Path  []string
	Value any
}

type liveWireChange struct {
	ID   string
	Hash string
	Ops  []liveWireFieldOp
}

type liveWireMove struct {
	ID      string
	AfterID *string
}

type liveWireRow struct {
	ID        string   `json:"id"`
	H         string   `json:"h"`
	CreatedAt string   `json:"createdAt"`
	UpdatedAt string   `json:"updatedAt"`
	Data      Document `json:"data"`
}

type LiveAggregateRow = map[string]any

type liveWireQueryDelta struct {
	D        string
	Reset    bool
	HasTotal bool
	Total    *int64
	Rm       []string
	Put      []liveWireRow
	Chg      []liveWireChange
	Mv       []liveWireMove
	Agg      []LiveAggregateRow
}

type liveWireFrame struct {
	W   LiveWatermark
	C   json.RawMessage
	Sid json.RawMessage
	Q   map[string]json.RawMessage
}

type liveWireFailure struct {
	Q         string `json:"q,omitempty"`
	Code      string `json:"code"`
	Message   string `json:"message"`
	Retryable bool   `json:"retryable"`
}

type liveWireReason struct {
	Reason string `json:"reason"`
}

type LiveQueryInput struct {
	Collection string            `json:"collection"`
	Where      *FilterNode       `json:"where,omitempty"`
	Sort       []SortSpec        `json:"sort,omitempty"`
	Include    []IncludeSpec     `json:"include,omitempty"`
	Select     []string          `json:"select,omitempty"`
	Limit      *int              `json:"limit,omitempty"`
	Total      *bool             `json:"total,omitempty"`
	ID         string            `json:"id,omitempty"`
	Aggregate  *AggregateRequest `json:"aggregate,omitempty"`
	Search     *SearchRequest    `json:"search,omitempty"`
}

type LiveResumeEntry struct {
	D    string            `json:"d"`
	Rows map[string]string `json:"rows"`
}

type LiveRequest struct {
	Queries       map[string]LiveQueryInput  `json:"queries"`
	Resume        map[string]LiveResumeEntry `json:"resume,omitempty"`
	MaxEventBytes int                        `json:"maxEventBytes,omitempty"`
}

const (
	liveErrorCode    = "live_error"
	liveErrorMessage = "The live query failed."
)

func invalidLiveWire(what string) error {
	return parseError("Invalid live "+what+".", 0, nil)
}

func isJSONNumberStart(c byte) bool {
	return c == '-' || (c >= '0' && c <= '9')
}

func decodeJSONString(b []byte) (string, bool) {
	if len(b) < 2 || b[0] != '"' {
		return "", false
	}
	inner := b[1 : len(b)-1]
	if bytes.IndexByte(inner, '\\') < 0 && utf8.Valid(inner) {
		return string(inner), true
	}
	var s string
	if json.Unmarshal(b, &s) != nil {
		return "", false
	}
	return s, true
}

type wireString struct {
	s  string
	ok bool
}

func (w *wireString) UnmarshalJSON(b []byte) error {
	s, ok := decodeJSONString(b)
	if !ok {
		return invalidLiveWire("string")
	}
	w.s, w.ok = s, true
	return nil
}

type wireNumber struct {
	n  json.Number
	ok bool
}

func (w *wireNumber) UnmarshalJSON(b []byte) error {
	if len(b) == 0 || !isJSONNumberStart(b[0]) {
		return invalidLiveWire("number")
	}
	w.n, w.ok = json.Number(b), true
	return nil
}

type vectorValue struct {
	n  json.Number
	ok bool
}

func (v *vectorValue) UnmarshalJSON(b []byte) error {
	if len(b) > 0 && isJSONNumberStart(b[0]) {
		v.n, v.ok = json.Number(b), true
	}
	return nil
}

type watermarkWire struct {
	E  wireNumber             `json:"e"`
	N  wireString             `json:"n"`
	S  wireNumber             `json:"s"`
	VV map[string]vectorValue `json:"vv"`
}

func (w *watermarkWire) valid() bool {
	return w.E.ok && w.N.ok && w.S.ok && w.VV != nil
}

func (w *watermarkWire) watermark() LiveWatermark {
	vv := make(map[string]json.Number, len(w.VV))
	for key, value := range w.VV {
		if value.ok {
			vv[key] = value.n
		}
	}
	return LiveWatermark{E: w.E.n, N: w.N.s, S: w.S.n, VV: vv}
}

func (w *LiveWatermark) UnmarshalJSON(b []byte) error {
	if parsed, ok := fastWatermark(b); ok {
		*w = *parsed
		return nil
	}
	var aux watermarkWire
	if firstJSONByte(b) != '{' || unmarshalExact(b, &aux) != nil || !aux.valid() {
		return invalidLiveWire("watermark")
	}
	*w = aux.watermark()
	return nil
}

type frameWire struct {
	W   watermarkWire              `json:"w"`
	C   json.RawMessage            `json:"c"`
	Sid json.RawMessage            `json:"sid"`
	Q   map[string]json.RawMessage `json:"q"`
}

func parseFrame(data []byte) (*liveWireFrame, bool) {
	if firstJSONByte(data) != '{' {
		return nil, false
	}
	if frame, ok := fastFrameWire(data); ok {
		return frame, true
	}
	var aux frameWire
	if unmarshalExact(data, &aux) != nil || !aux.W.valid() {
		return nil, false
	}
	return &liveWireFrame{W: aux.W.watermark(), C: aux.C, Sid: aux.Sid, Q: aux.Q}, true
}

func fastFrameWire(data []byte) (*liveWireFrame, bool) {
	var frame liveWireFrame
	seenW, seenQ, seenC, seenSid := false, false, false, false
	ok := scanJSONObject(data, func(key string, raw []byte) bool {
		name, ok := knownJSONKey(key, "w", "q", "c", "sid")
		switch {
		case !ok:
			return false
		case name == "c":
			if !seenC {
				seenC = true
				frame.C = raw
			}
			return true
		case name == "sid":
			if !seenSid {
				seenSid = true
				frame.Sid = raw
			}
			return true
		case name == "w":
			if seenW {
				return false
			}
			seenW = true
			w, ok := fastWatermark(raw)
			if !ok {
				return false
			}
			frame.W = *w
			return true
		case name == "q":
			if seenQ || raw[0] != '{' {
				return false
			}
			seenQ = true
			frame.Q = make(map[string]json.RawMessage, 2)
			return scanJSONObject(raw, func(query string, delta []byte) bool {
				if _, dup := frame.Q[query]; dup {
					return false
				}
				frame.Q[query] = delta
				return true
			})
		}
		return true
	})
	if !ok || !seenW {
		return nil, false
	}
	return &frame, true
}

type looseObject struct {
	Q         json.RawMessage `json:"q"`
	Code      json.RawMessage `json:"code"`
	Message   json.RawMessage `json:"message"`
	Retryable json.RawMessage `json:"retryable"`
	Reason    json.RawMessage `json:"reason"`
}

func parseLooseObject(data []byte) looseObject {
	var aux looseObject
	if firstJSONByte(data) != '{' || unmarshalExact(data, &aux) != nil {
		return looseObject{}
	}
	return aux
}

func nonEmptyString(raw []byte, fallback string) string {
	if s, ok := decodeJSONString(raw); ok && s != "" {
		return s
	}
	return fallback
}

func parseWireError(data []byte) liveWireFailure {
	aux := parseLooseObject(data)
	return liveWireFailure{
		Q:         nonEmptyString(aux.Q, ""),
		Code:      nonEmptyString(aux.Code, liveErrorCode),
		Message:   nonEmptyString(aux.Message, liveErrorMessage),
		Retryable: string(aux.Retryable) == "true",
	}
}

func parseWireReason(data []byte, fallback string) liveWireReason {
	return liveWireReason{Reason: nonEmptyString(parseLooseObject(data).Reason, fallback)}
}

func vectorCovers(watermark *LiveWatermark, originNode string, seq uint64) bool {
	if watermark == nil {
		return false
	}
	reached, ok := watermark.VV[originNode]
	return ok && numberCovers(string(reached), seq)
}

func numberCovers(s string, seq uint64) bool {
	if s == "" {
		return false
	}
	integer := true
	for i := 0; i < len(s); i++ {
		c := s[i]
		if (c < '0' || c > '9') && !(i == 0 && c == '-') {
			integer = false
			break
		}
	}
	if integer && s[0] != '-' {
		if n, err := strconv.ParseUint(s, 10, 64); err == nil {
			return n >= seq
		}
	}
	f, err := strconv.ParseFloat(s, 64)
	if (err != nil && !errors.Is(err, strconv.ErrRange)) || math.IsInf(f, 0) || math.IsNaN(f) {
		return false
	}
	t := math.Trunc(f)
	if t < 0 {
		return false
	}
	if t >= 18446744073709551616.0 {
		return true
	}
	return uint64(t) >= seq
}

func appendDigestInt(b []byte, v int64) []byte {
	return binary.LittleEndian.AppendUint64(b, uint64(v))
}

func appendDigestHeader(b []byte, total *int64, count int) []byte {
	b = append(b, 0x71)
	if total == nil {
		b = append(b, 0)
	} else {
		b = append(b, 1)
		b = appendDigestInt(b, *total)
	}
	return appendDigestInt(b, int64(count))
}

func appendDigestText(b []byte, s string) []byte {
	b = append(b, 1)
	b = appendDigestInt(b, int64(len(s)))
	return append(b, s...)
}

var digestPool = sync.Pool{New: func() any {
	b := make([]byte, 0, 4096)
	return &b
}}

func getDigestScratch() *[]byte {
	return digestPool.Get().(*[]byte)
}

func putDigestScratch(p *[]byte, b []byte) {
	if cap(b) > maxPooledBuffer {
		return
	}
	*p = b[:0]
	digestPool.Put(p)
}

const liveDigestLen = 11

func encodeLiveDigest(input []byte, out *[liveDigestLen]byte) {
	sum := sha256.Sum256(input)
	base64.RawURLEncoding.Encode(out[:], sum[:8])
}

func verifyDigest(total *int64, order []string, hashes map[string]string, expected string) bool {
	var out [liveDigestLen]byte
	digestInto(total, order, hashes, &out)
	return string(out[:]) == expected
}

func digestInto(total *int64, order []string, hashes map[string]string, out *[liveDigestLen]byte) {
	p := getDigestScratch()
	b := appendDigestHeader((*p)[:0], total, len(order))
	for _, id := range order {
		b = appendDigestText(b, id)
		b = appendDigestText(b, hashes[id])
	}
	encodeLiveDigest(b, out)
	putDigestScratch(p, b)
}
