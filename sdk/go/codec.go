package terrascale

import (
	"bytes"
	"encoding/json"
	"io"
	"net/http"
	"sync"
	"time"
	"unicode/utf8"
)

const maxPooledBuffer = 1 << 20

var bufferPool = sync.Pool{New: func() any { return new(bytes.Buffer) }}

func getBuffer() *bytes.Buffer {
	buf := bufferPool.Get().(*bytes.Buffer)
	buf.Reset()
	return buf
}

func putBuffer(buf *bytes.Buffer) {
	if buf.Cap() > maxPooledBuffer {
		return
	}
	bufferPool.Put(buf)
}

func marshalJSON(v any) ([]byte, error) {
	if raw, ok := v.(json.RawMessage); ok {
		return raw, nil
	}
	if out, ok := encodeKnownRequest(v); ok {
		return out, nil
	}
	if out, ok := fastMarshal(v); ok {
		return out, nil
	}
	buf := getBuffer()
	enc := json.NewEncoder(buf)
	enc.SetEscapeHTML(false)
	if err := enc.Encode(v); err != nil {
		putBuffer(buf)
		return nil, err
	}
	data := buf.Bytes()
	if n := len(data); n > 0 && data[n-1] == '\n' {
		data = data[:n-1]
	}
	out := make([]byte, len(data))
	copy(out, data)
	putBuffer(buf)
	return out, nil
}

func readAllPooled(r io.Reader, sizeHint int64) (*bytes.Buffer, error) {
	buf := getBuffer()
	if sizeHint > 0 && sizeHint < maxPooledBuffer {
		buf.Grow(int(sizeHint) + bytes.MinRead)
	}
	_, err := buf.ReadFrom(r)
	return buf, err
}

func isBlankJSON(data []byte) bool {
	for i := 0; i < len(data); {
		c := data[i]
		if c < utf8.RuneSelf {
			if c > ' ' {
				return false
			}
			i++
			continue
		}
		r, size := utf8.DecodeRune(data[i:])
		if !isUnicodeSpace(r) {
			return false
		}
		i += size
	}
	return true
}

func isUnicodeSpace(r rune) bool {
	switch {
	case r == 0xa0, r == 0x1680, r >= 0x2000 && r <= 0x200a, r == 0x2028, r == 0x2029, r == 0x202f, r == 0x205f, r == 0x3000, r == 0xfeff:
		return true
	}
	return false
}

func firstJSONByte(data []byte) byte {
	for _, c := range data {
		switch c {
		case ' ', '\t', '\n', '\r':
			continue
		}
		return c
	}
	return 0
}

func encodeDocument(v any, label string) ([]byte, error) {
	data, err := marshalJSON(v)
	if err != nil {
		return nil, invalidDocumentError(label + " could not be encoded as JSON: " + err.Error())
	}
	if firstJSONByte(data) != '{' {
		return nil, invalidDocumentError(label + " must be a JSON object.")
	}
	return data, nil
}

const isoLayout = "2006-01-02T15:04:05.000Z"

func FormatTime(t time.Time) string {
	return t.UTC().Format(isoLayout)
}

func decodeBody(data []byte, status int, out any) error {
	if out == nil {
		if status != http.StatusNoContent {
			return NewSdkError(KindParse, CodeParseError, "Expected HTTP 204 No Content.", status, nil)
		}
		return nil
	}
	if isBlankJSON(data) {
		return NewSdkError(KindParse, CodeEmptyResponse, "Expected a JSON response body but the body was empty.", status, nil)
	}
	if raw, ok := out.(*json.RawMessage); ok {
		if !json.Valid(data) {
			return NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: invalid JSON.", status, nil)
		}
		*raw = append((*raw)[:0], data...)
		return nil
	}
	if fastUnmarshalInto(data, out) {
		return nil
	}
	if err := unmarshalExact(data, out); err != nil {
		return NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON response: "+err.Error(), status, err)
	}
	return nil
}

func decodeUTF8Lossy(b []byte) string {
	if utf8.Valid(b) {
		return string(b)
	}
	out := make([]byte, 0, len(b)+8)
	for i := 0; i < len(b); {
		c := b[i]
		if c < utf8.RuneSelf {
			out = append(out, c)
			i++
			continue
		}
		r, size := utf8.DecodeRune(b[i:])
		if r != utf8.RuneError || size > 1 {
			out = append(out, b[i:i+size]...)
			i += size
			continue
		}
		i += invalidUTF8Len(b[i:])
		out = append(out, "\uFFFD"...)
	}
	return string(out)
}

func invalidUTF8Len(b []byte) int {
	need := 0
	lo, hi := byte(0x80), byte(0xBF)
	switch c := b[0]; {
	case c >= 0xC2 && c <= 0xDF:
		need = 1
	case c >= 0xE0 && c <= 0xEF:
		need = 2
		if c == 0xE0 {
			lo = 0xA0
		} else if c == 0xED {
			hi = 0x9F
		}
	case c >= 0xF0 && c <= 0xF4:
		need = 3
		if c == 0xF0 {
			lo = 0x90
		} else if c == 0xF4 {
			hi = 0x8F
		}
	default:
		return 1
	}
	n := 1
	for n <= need && n < len(b) && b[n] >= lo && b[n] <= hi {
		n++
		lo, hi = 0x80, 0xBF
	}
	return n
}
