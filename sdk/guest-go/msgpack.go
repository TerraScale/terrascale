package ts

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"errors"
	"io"
	"math"
	"strconv"
	"unicode/utf8"
)

func jsonToMsgPack(src []byte) ([]byte, error) {
	dec := json.NewDecoder(bytes.NewReader(src))
	dec.UseNumber()
	var buf bytes.Buffer
	enc := msgPackEncoder{dec: dec, out: &buf}
	if err := enc.writeValue(0); err != nil {
		return nil, err
	}
	if _, err := dec.Token(); err != io.EOF {
		return nil, errors.New("trailing data after JSON value")
	}
	return buf.Bytes(), nil
}

type msgPackEncoder struct {
	dec *json.Decoder
	out *bytes.Buffer
}

func (e *msgPackEncoder) writeValue(depth int) error {
	tok, err := e.dec.Token()
	if err != nil {
		return err
	}
	switch v := tok.(type) {
	case nil:
		e.out.WriteByte(0xc0)
		return nil
	case bool:
		if v {
			e.out.WriteByte(0xc3)
		} else {
			e.out.WriteByte(0xc2)
		}
		return nil
	case json.Number:
		return e.writeNumber(v.String())
	case string:
		return writeMPString(e.out, v)
	case json.Delim:
		if v == '{' {
			return e.writeObject(depth)
		}
		if v == '[' {
			return e.writeArray(depth)
		}
		return errors.New("unexpected JSON delimiter")
	default:
		return errors.New("unsupported JSON token")
	}
}

func (e *msgPackEncoder) writeNumber(raw string) error {
	if !bytes.ContainsAny([]byte(raw), ".eE") {
		if len(raw) > 0 && raw[0] == '-' {
			if i, err := strconv.ParseInt(raw, 10, 64); err == nil {
				writeMPNegativeInt(e.out, i)
				return nil
			}
		} else {
			if u, err := strconv.ParseUint(raw, 10, 64); err == nil {
				writeMPUint(e.out, u)
				return nil
			}
		}
	}
	f, err := strconv.ParseFloat(raw, 64)
	if err != nil || math.IsNaN(f) || math.IsInf(f, 0) {
		return errors.New("invalid or non-finite JSON number")
	}
	var tmp [9]byte
	tmp[0] = 0xcb
	binary.BigEndian.PutUint64(tmp[1:], math.Float64bits(f))
	e.out.Write(tmp[:])
	return nil
}

func (e *msgPackEncoder) writeArray(depth int) error {
	if depth >= MaxFrameDepth {
		return errors.New("MessagePack nesting exceeds maximum depth")
	}
	var elems bytes.Buffer
	sub := msgPackEncoder{dec: e.dec, out: &elems}
	count := uint32(0)
	for e.dec.More() {
		if err := sub.writeValue(depth + 1); err != nil {
			return err
		}
		count++
	}
	end, err := e.dec.Token()
	if err != nil || end != json.Delim(']') {
		return errors.New("expected closing bracket")
	}
	writeMPArrayHeader(e.out, count)
	e.out.Write(elems.Bytes())
	return nil
}

func (e *msgPackEncoder) writeObject(depth int) error {
	if depth >= MaxFrameDepth {
		return errors.New("MessagePack nesting exceeds maximum depth")
	}
	var pairs bytes.Buffer
	sub := msgPackEncoder{dec: e.dec, out: &pairs}
	seen := make(map[string]struct{})
	count := uint32(0)
	for e.dec.More() {
		kt, err := e.dec.Token()
		if err != nil {
			return err
		}
		key, ok := kt.(string)
		if !ok {
			return errors.New("map key must be a string")
		}
		if _, dup := seen[key]; dup {
			return errors.New("duplicate key in object")
		}
		seen[key] = struct{}{}
		if err := writeMPString(&pairs, key); err != nil {
			return err
		}
		if err := sub.writeValue(depth + 1); err != nil {
			return err
		}
		count++
	}
	end, err := e.dec.Token()
	if err != nil || end != json.Delim('}') {
		return errors.New("expected closing brace")
	}
	writeMPMapHeader(e.out, count)
	e.out.Write(pairs.Bytes())
	return nil
}

func writeMPUint(out *bytes.Buffer, v uint64) {
	switch {
	case v <= 0x7f:
		out.WriteByte(byte(v))
	case v <= 0xff:
		out.Write([]byte{0xcc, byte(v)})
	case v <= 0xffff:
		var b [3]byte
		b[0] = 0xcd
		binary.BigEndian.PutUint16(b[1:], uint16(v))
		out.Write(b[:])
	case v <= 0xffffffff:
		var b [5]byte
		b[0] = 0xce
		binary.BigEndian.PutUint32(b[1:], uint32(v))
		out.Write(b[:])
	default:
		var b [9]byte
		b[0] = 0xcf
		binary.BigEndian.PutUint64(b[1:], v)
		out.Write(b[:])
	}
}

func writeMPNegativeInt(out *bytes.Buffer, v int64) {
	switch {
	case v >= -32:
		out.WriteByte(byte(int8(v)))
	case v >= -128:
		out.Write([]byte{0xd0, byte(int8(v))})
	case v >= -32768:
		var b [3]byte
		b[0] = 0xd1
		binary.BigEndian.PutUint16(b[1:], uint16(int16(v)))
		out.Write(b[:])
	case v >= -2147483648:
		var b [5]byte
		b[0] = 0xd2
		binary.BigEndian.PutUint32(b[1:], uint32(int32(v)))
		out.Write(b[:])
	default:
		var b [9]byte
		b[0] = 0xd3
		binary.BigEndian.PutUint64(b[1:], uint64(v))
		out.Write(b[:])
	}
}

func writeMPString(out *bytes.Buffer, s string) error {
	if !utf8.ValidString(s) {
		return errors.New("invalid UTF-8 string")
	}
	n := len(s)
	switch {
	case n <= 31:
		out.WriteByte(0xa0 | byte(n))
	case n <= 0xff:
		out.Write([]byte{0xd9, byte(n)})
	case n <= 0xffff:
		var b [3]byte
		b[0] = 0xda
		binary.BigEndian.PutUint16(b[1:], uint16(n))
		out.Write(b[:])
	default:
		var b [5]byte
		b[0] = 0xdb
		binary.BigEndian.PutUint32(b[1:], uint32(n))
		out.Write(b[:])
	}
	out.WriteString(s)
	return nil
}

func writeMPArrayHeader(out *bytes.Buffer, count uint32) {
	switch {
	case count <= 15:
		out.WriteByte(0x90 | byte(count))
	case count <= 0xffff:
		var b [3]byte
		b[0] = 0xdc
		binary.BigEndian.PutUint16(b[1:], uint16(count))
		out.Write(b[:])
	default:
		var b [5]byte
		b[0] = 0xdd
		binary.BigEndian.PutUint32(b[1:], count)
		out.Write(b[:])
	}
}

func writeMPMapHeader(out *bytes.Buffer, count uint32) {
	switch {
	case count <= 15:
		out.WriteByte(0x80 | byte(count))
	case count <= 0xffff:
		var b [3]byte
		b[0] = 0xde
		binary.BigEndian.PutUint16(b[1:], uint16(count))
		out.Write(b[:])
	default:
		var b [5]byte
		b[0] = 0xdf
		binary.BigEndian.PutUint32(b[1:], count)
		out.Write(b[:])
	}
}

func msgPackToJSON(src []byte) ([]byte, error) {
	if len(src) == 0 {
		return nil, errors.New("MessagePack input is empty")
	}
	first := src[0]
	if (first&0xf0) != 0x80 && first != 0xde && first != 0xdf {
		return nil, errors.New("frame meta must be a map")
	}
	var out bytes.Buffer
	out.Grow(len(src) * 2)
	dec := msgPackDecoder{src: src, out: &out}
	if err := dec.readValue(0); err != nil {
		return nil, err
	}
	if dec.pos != len(src) {
		return nil, errors.New("trailing bytes after MessagePack value")
	}
	return out.Bytes(), nil
}

type msgPackDecoder struct {
	src []byte
	pos int
	out *bytes.Buffer
}

func (d *msgPackDecoder) take(n int) ([]byte, error) {
	if n < 0 || n > len(d.src)-d.pos {
		return nil, errors.New("truncated MessagePack input")
	}
	s := d.src[d.pos : d.pos+n]
	d.pos += n
	return s, nil
}

func (d *msgPackDecoder) readValue(depth int) error {
	if d.pos >= len(d.src) {
		return errors.New("unexpected end of MessagePack input")
	}
	m := d.src[d.pos]
	d.pos++
	switch {
	case m <= 0x7f:
		d.out.WriteString(strconv.FormatUint(uint64(m), 10))
		return nil
	case m >= 0xe0:
		d.out.WriteString(strconv.FormatInt(int64(int8(m)), 10))
		return nil
	case (m & 0xe0) == 0xa0:
		return d.readString(int(m & 0x1f))
	case (m & 0xf0) == 0x90:
		return d.readArray(uint32(m&0x0f), depth)
	case (m & 0xf0) == 0x80:
		return d.readMap(uint32(m&0x0f), depth)
	}
	switch m {
	case 0xc0:
		d.out.WriteString("null")
		return nil
	case 0xc1:
		return errors.New("invalid MessagePack format byte 0xc1")
	case 0xc2:
		d.out.WriteString("false")
		return nil
	case 0xc3:
		d.out.WriteString("true")
		return nil
	case 0xc4, 0xc5, 0xc6:
		return errors.New("binary values are not allowed in meta")
	case 0xc7, 0xc8, 0xc9, 0xd4, 0xd5, 0xd6, 0xd7, 0xd8:
		return errors.New("extension values are not allowed in meta")
	case 0xca:
		b, err := d.take(4)
		if err != nil {
			return err
		}
		f := float64(math.Float32frombits(binary.BigEndian.Uint32(b)))
		if math.IsNaN(f) || math.IsInf(f, 0) {
			return errors.New("non-finite float32 not allowed")
		}
		d.out.WriteString(strconv.FormatFloat(f, 'g', -1, 32))
		return nil
	case 0xcb:
		b, err := d.take(8)
		if err != nil {
			return err
		}
		f := math.Float64frombits(binary.BigEndian.Uint64(b))
		if math.IsNaN(f) || math.IsInf(f, 0) {
			return errors.New("non-finite float64 not allowed")
		}
		d.out.WriteString(strconv.FormatFloat(f, 'g', -1, 64))
		return nil
	case 0xcc:
		b, err := d.take(1)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatUint(uint64(b[0]), 10))
		return nil
	case 0xcd:
		b, err := d.take(2)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatUint(uint64(binary.BigEndian.Uint16(b)), 10))
		return nil
	case 0xce:
		b, err := d.take(4)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatUint(uint64(binary.BigEndian.Uint32(b)), 10))
		return nil
	case 0xcf:
		b, err := d.take(8)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatUint(binary.BigEndian.Uint64(b), 10))
		return nil
	case 0xd0:
		b, err := d.take(1)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatInt(int64(int8(b[0])), 10))
		return nil
	case 0xd1:
		b, err := d.take(2)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatInt(int64(int16(binary.BigEndian.Uint16(b))), 10))
		return nil
	case 0xd2:
		b, err := d.take(4)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatInt(int64(int32(binary.BigEndian.Uint32(b))), 10))
		return nil
	case 0xd3:
		b, err := d.take(8)
		if err != nil {
			return err
		}
		d.out.WriteString(strconv.FormatInt(int64(binary.BigEndian.Uint64(b)), 10))
		return nil
	case 0xd9:
		b, err := d.take(1)
		if err != nil {
			return err
		}
		return d.readString(int(b[0]))
	case 0xda:
		b, err := d.take(2)
		if err != nil {
			return err
		}
		return d.readString(int(binary.BigEndian.Uint16(b)))
	case 0xdb:
		b, err := d.take(4)
		if err != nil {
			return err
		}
		n := binary.BigEndian.Uint32(b)
		if uint64(n) > uint64(len(d.src)-d.pos) {
			return errors.New("truncated MessagePack string")
		}
		return d.readString(int(n))
	case 0xdc:
		b, err := d.take(2)
		if err != nil {
			return err
		}
		return d.readArray(uint32(binary.BigEndian.Uint16(b)), depth)
	case 0xdd:
		b, err := d.take(4)
		if err != nil {
			return err
		}
		return d.readArray(binary.BigEndian.Uint32(b), depth)
	case 0xde:
		b, err := d.take(2)
		if err != nil {
			return err
		}
		return d.readMap(uint32(binary.BigEndian.Uint16(b)), depth)
	case 0xdf:
		b, err := d.take(4)
		if err != nil {
			return err
		}
		return d.readMap(binary.BigEndian.Uint32(b), depth)
	default:
		return errors.New("unsupported MessagePack format byte")
	}
}

func (d *msgPackDecoder) readStringBytes(n int) ([]byte, error) {
	b, err := d.take(n)
	if err != nil {
		return nil, err
	}
	if !utf8.Valid(b) {
		return nil, errors.New("invalid UTF-8 in MessagePack string")
	}
	return b, nil
}

func (d *msgPackDecoder) readString(n int) error {
	b, err := d.readStringBytes(n)
	if err != nil {
		return err
	}
	writeJSONString(d.out, b)
	return nil
}

func (d *msgPackDecoder) readMapKey() ([]byte, error) {
	if d.pos >= len(d.src) {
		return nil, errors.New("unexpected end of MessagePack map key")
	}
	m := d.src[d.pos]
	d.pos++
	var n uint32
	switch {
	case (m & 0xe0) == 0xa0:
		n = uint32(m & 0x1f)
	case m == 0xd9:
		b, err := d.take(1)
		if err != nil {
			return nil, err
		}
		n = uint32(b[0])
	case m == 0xda:
		b, err := d.take(2)
		if err != nil {
			return nil, err
		}
		n = uint32(binary.BigEndian.Uint16(b))
	case m == 0xdb:
		b, err := d.take(4)
		if err != nil {
			return nil, err
		}
		n = binary.BigEndian.Uint32(b)
	default:
		return nil, errors.New("MessagePack map key must be a string")
	}
	if uint64(n) > uint64(len(d.src)-d.pos) {
		return nil, errors.New("truncated MessagePack map key")
	}
	return d.readStringBytes(int(n))
}

func (d *msgPackDecoder) readArray(count uint32, depth int) error {
	if depth >= MaxFrameDepth {
		return errors.New("MessagePack nesting exceeds maximum depth")
	}
	if uint64(count) > uint64(len(d.src)-d.pos) {
		return errors.New("MessagePack array length exceeds remaining input")
	}
	d.out.WriteByte('[')
	for i := uint32(0); i < count; i++ {
		if i > 0 {
			d.out.WriteByte(',')
		}
		if err := d.readValue(depth + 1); err != nil {
			return err
		}
	}
	d.out.WriteByte(']')
	return nil
}

func (d *msgPackDecoder) readMap(count uint32, depth int) error {
	if depth >= MaxFrameDepth {
		return errors.New("MessagePack nesting exceeds maximum depth")
	}
	if uint64(count) > uint64((len(d.src)-d.pos)/2) {
		return errors.New("MessagePack map length exceeds remaining input")
	}
	seen := make(map[string]struct{}, min(count, 64))
	d.out.WriteByte('{')
	for i := uint32(0); i < count; i++ {
		if i > 0 {
			d.out.WriteByte(',')
		}
		key, err := d.readMapKey()
		if err != nil {
			return err
		}
		ks := string(key)
		if _, dup := seen[ks]; dup {
			return errors.New("duplicate key in MessagePack map")
		}
		seen[ks] = struct{}{}
		writeJSONString(d.out, key)
		d.out.WriteByte(':')
		if err := d.readValue(depth + 1); err != nil {
			return err
		}
	}
	d.out.WriteByte('}')
	return nil
}

func writeJSONString(out *bytes.Buffer, b []byte) {
	out.WriteByte('"')
	const hex = "0123456789abcdef"
	for i := 0; i < len(b); i++ {
		c := b[i]
		switch c {
		case '"':
			out.WriteString(`\"`)
		case '\\':
			out.WriteString(`\\`)
		case '\b':
			out.WriteString(`\b`)
		case '\f':
			out.WriteString(`\f`)
		case '\n':
			out.WriteString(`\n`)
		case '\r':
			out.WriteString(`\r`)
		case '\t':
			out.WriteString(`\t`)
		default:
			if c < 0x20 {
				out.WriteString(`\u00`)
				out.WriteByte(hex[c>>4])
				out.WriteByte(hex[c&0x0f])
			} else {
				out.WriteByte(c)
			}
		}
	}
	out.WriteByte('"')
}
