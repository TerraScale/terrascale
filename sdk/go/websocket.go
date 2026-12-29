package terrascale

import (
	"bufio"
	"context"
	"crypto/rand"
	"crypto/sha1"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"io"
	"net/http"
	"sync"
	"sync/atomic"
	"time"
)

const (
	MaxChannelFrameBytes      = 64 * 1024
	channelWriteCoalesceBytes = 64 * 1024
	wsReadBufferBytes         = 64 * 1024
	wsMaxRetainedReadBuf      = 2 * MaxChannelFrameBytes
	wsMaskPoolBytes           = 256
	wsCloseWriteTimeout       = 250 * time.Millisecond
	maxWSMessageBytes         = 1 << 20
	wsGUID                    = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
	wsOpContinuation          = 0x0
	wsOpText                  = 0x1
	wsOpBinary                = 0x2
	wsOpClose                 = 0x8
	wsOpPing                  = 0x9
	wsOpPong                  = 0xA
)

var errWSClosed = errors.New("websocket closed")

type wsDeadlineWriter interface {
	SetWriteDeadline(time.Time) error
}

type wsConn struct {
	rw        io.ReadWriter
	closer    io.Closer
	br        *bufio.Reader
	wsem      chan struct{}
	maskMu    sync.Mutex
	maskBuf   [wsMaskPoolBytes]byte
	maskPos   int
	rhead     [14]byte
	rctrl     [125]byte
	rbuf      []byte
	readCount uint32
	lastRead  atomic.Int64
	closed    atomic.Bool
	once      sync.Once
}

func newWSConn(rw io.ReadWriter, closer io.Closer) *wsConn {
	c := &wsConn{
		rw:      rw,
		closer:  closer,
		br:      bufio.NewReaderSize(rw, wsReadBufferBytes),
		wsem:    make(chan struct{}, 1),
		maskPos: wsMaskPoolBytes,
	}
	c.lastRead.Store(time.Now().UnixNano())
	return c
}

func dialWebSocket(ctx context.Context, t *transport, path string) (*wsConn, error) {
	var nonce [16]byte
	if _, err := rand.Read(nonce[:]); err != nil {
		return nil, invalidRequestError("Failed to generate a WebSocket key: "+err.Error(), err)
	}
	key := base64.StdEncoding.EncodeToString(nonce[:])
	headers := http.Header{
		"Connection":            {"Upgrade"},
		"Upgrade":               {"websocket"},
		"Sec-Websocket-Version": {"13"},
		"Sec-Websocket-Key":     {key},
	}
	resp, err := t.stream(ctx, &call{method: http.MethodGet, path: path, headers: headers, allow: []int{http.StatusSwitchingProtocols}})
	if err != nil {
		return nil, err
	}
	fail := func(message string) (*wsConn, error) {
		resp.Body.Close()
		return nil, NewSdkError(KindNetwork, CodeNetworkError, message, resp.StatusCode, nil)
	}
	if resp.StatusCode != http.StatusSwitchingProtocols {
		return fail("The server did not upgrade the connection to a WebSocket.")
	}
	if resp.Header.Get("Sec-Websocket-Accept") != wsAccept(key) {
		return fail("The server returned an invalid WebSocket accept key.")
	}
	sb, ok := resp.Body.(*streamBody)
	if !ok {
		return fail("The HTTP client does not support WebSocket upgrades.")
	}
	rw, ok := sb.ReadCloser.(io.ReadWriteCloser)
	if !ok {
		return fail("The HTTP client does not support WebSocket upgrades.")
	}
	return newWSConn(rw, resp.Body), nil
}

func wsAccept(key string) string {
	sum := sha1.Sum([]byte(key + wsGUID))
	return base64.StdEncoding.EncodeToString(sum[:])
}

func wsHeaderLen(size int) int {
	switch {
	case size < 126:
		return 6
	case size <= 0xFFFF:
		return 8
	default:
		return 14
	}
}

func growSlice(b []byte, extra int) []byte {
	need := len(b) + extra
	if cap(b) >= need {
		return b[:need]
	}
	nextCap := max(cap(b)*2, need)
	out := make([]byte, need, nextCap)
	copy(out, b)
	return out
}

func xorMask(dst, src []byte, mask [4]byte) {
	n := len(src)
	i := 0
	if n >= 8 {
		m32 := binary.LittleEndian.Uint32(mask[:])
		m64 := uint64(m32) | uint64(m32)<<32
		for ; i+8 <= n; i += 8 {
			v := binary.LittleEndian.Uint64(src[i:]) ^ m64
			binary.LittleEndian.PutUint64(dst[i:], v)
		}
	}
	for ; i < n; i++ {
		dst[i] = src[i] ^ mask[i&3]
	}
}

func xorMaskInPlace(buf []byte, mask [4]byte) {
	xorMask(buf, buf, mask)
}

func appendWSFrame(dst []byte, op byte, payload []byte, mask [4]byte) []byte {
	size := len(payload)
	headLen := wsHeaderLen(size)
	start := len(dst)
	dst = growSlice(dst, headLen+size)
	frame := dst[start:]
	frame[0] = 0x80 | op
	n := 2
	switch {
	case size < 126:
		frame[1] = 0x80 | byte(size)
	case size <= 0xFFFF:
		frame[1] = 0x80 | 126
		binary.BigEndian.PutUint16(frame[2:], uint16(size))
		n = 4
	default:
		frame[1] = 0x80 | 127
		binary.BigEndian.PutUint64(frame[2:], uint64(size))
		n = 10
	}
	copy(frame[n:n+4], mask[:])
	if size > 0 {
		xorMask(frame[n+4:], payload, mask)
	}
	return dst
}

func writeAll(w io.Writer, data []byte) error {
	for len(data) > 0 {
		n, err := w.Write(data)
		if err != nil {
			return err
		}
		if n <= 0 {
			return io.ErrShortWrite
		}
		data = data[n:]
	}
	return nil
}

func (c *wsConn) nextMask() ([4]byte, error) {
	var mask [4]byte
	c.maskMu.Lock()
	if c.maskPos+4 > len(c.maskBuf) {
		if _, err := rand.Read(c.maskBuf[:]); err != nil {
			c.maskMu.Unlock()
			return mask, err
		}
		c.maskPos = 0
	}
	copy(mask[:], c.maskBuf[c.maskPos:c.maskPos+4])
	c.maskPos += 4
	c.maskMu.Unlock()
	return mask, nil
}

func (c *wsConn) acquireWrite(ctx context.Context) error {
	if ctx != nil {
		if err := ctx.Err(); err != nil {
			return contextError(ctx, err)
		}
	}
	if c.closed.Load() {
		return errWSClosed
	}
	if ctx == nil || ctx.Done() == nil {
		c.wsem <- struct{}{}
	} else {
		select {
		case c.wsem <- struct{}{}:
		case <-ctx.Done():
			return contextError(ctx, ctx.Err())
		}
	}
	if c.closed.Load() {
		<-c.wsem
		return errWSClosed
	}
	if ctx != nil {
		if err := ctx.Err(); err != nil {
			<-c.wsem
			return contextError(ctx, err)
		}
	}
	return nil
}

func (c *wsConn) writeRawContext(ctx context.Context, data []byte) error {
	if len(data) == 0 {
		return nil
	}
	if err := c.acquireWrite(ctx); err != nil {
		return err
	}
	var deadlineSet bool
	var dw wsDeadlineWriter
	if ctx != nil {
		if dl, ok := ctx.Deadline(); ok {
			if d, has := c.rw.(wsDeadlineWriter); has {
				if d.SetWriteDeadline(dl) == nil {
					dw = d
					deadlineSet = true
				}
			}
		}
	}
	err := writeAll(c.rw, data)
	if deadlineSet {
		_ = dw.SetWriteDeadline(time.Time{})
	}
	<-c.wsem
	if err != nil {
		c.abort()
		if ctx != nil && ctx.Err() != nil {
			return contextError(ctx, ctx.Err())
		}
		return err
	}
	return nil
}

func (c *wsConn) writeFrame(op byte, payload []byte) error {
	if c.closed.Load() {
		return errWSClosed
	}
	mask, err := c.nextMask()
	if err != nil {
		return err
	}
	buf := getBuffer()
	buf.Grow(wsHeaderLen(len(payload)) + len(payload))
	frame := appendWSFrame(buf.AvailableBuffer(), op, payload, mask)
	err = c.writeRawContext(nil, frame)
	putBuffer(buf)
	return err
}

func (c *wsConn) maybeShrinkReadBuf() {
	if cap(c.rbuf) > wsMaxRetainedReadBuf {
		c.rbuf = nil
	}
}

func (c *wsConn) readMessage() ([]byte, error) {
	c.rbuf = c.rbuf[:0]
	fragmented := false
	for {
		fin, op, payload, err := c.readFrame(fragmented)
		if err != nil {
			return nil, err
		}
		switch op {
		case wsOpPing:
			c.lastRead.Store(time.Now().UnixNano())
			if err := c.writeFrame(wsOpPong, payload); err != nil {
				return nil, err
			}
			continue
		case wsOpPong:
			c.lastRead.Store(time.Now().UnixNano())
			continue
		case wsOpClose:
			c.lastRead.Store(time.Now().UnixNano())
			_ = c.writeFrame(wsOpClose, closePayload(payload))
			return nil, io.EOF
		case wsOpText, wsOpBinary:
			fragmented = !fin
		case wsOpContinuation:
			fragmented = !fin
		}
		if !fragmented {
			c.readCount++
			if c.readCount&63 == 0 || c.br.Buffered() == 0 {
				c.lastRead.Store(time.Now().UnixNano())
			}
			return c.rbuf, nil
		}
	}
}

func closePayload(payload []byte) []byte {
	if len(payload) >= 2 {
		return payload[:2]
	}
	return nil
}

func (c *wsConn) readFrame(fragmented bool) (bool, byte, []byte, error) {
	if _, err := io.ReadFull(c.br, c.rhead[:2]); err != nil {
		return false, 0, nil, err
	}
	fin := c.rhead[0]&0x80 != 0
	op := c.rhead[0] & 0x0F
	if c.rhead[0]&0x70 != 0 {
		return false, 0, nil, errors.New("websocket protocol error: reserved bits set")
	}
	masked := c.rhead[1]&0x80 != 0
	size := uint64(c.rhead[1] & 0x7F)
	if op&0x08 != 0 {
		if op != wsOpClose && op != wsOpPing && op != wsOpPong {
			return false, 0, nil, errors.New("websocket protocol error: unknown opcode")
		}
		if !fin || size > 125 {
			return false, 0, nil, errors.New("websocket protocol error: invalid control frame")
		}
		var mask [4]byte
		if masked {
			if _, err := io.ReadFull(c.br, c.rhead[2:6]); err != nil {
				return false, 0, nil, err
			}
			copy(mask[:], c.rhead[2:6])
		}
		if size == 0 {
			return fin, op, nil, nil
		}
		payload := c.rctrl[:size]
		if _, err := io.ReadFull(c.br, payload); err != nil {
			return false, 0, nil, err
		}
		if masked {
			xorMaskInPlace(payload, mask)
		}
		return fin, op, payload, nil
	}
	switch op {
	case wsOpText, wsOpBinary:
		if fragmented {
			return false, 0, nil, errors.New("websocket protocol error: unexpected data frame")
		}
	case wsOpContinuation:
		if !fragmented {
			return false, 0, nil, errors.New("websocket protocol error: unexpected continuation frame")
		}
	default:
		return false, 0, nil, errors.New("websocket protocol error: unknown opcode")
	}
	switch size {
	case 126:
		if _, err := io.ReadFull(c.br, c.rhead[2:4]); err != nil {
			return false, 0, nil, err
		}
		size = uint64(binary.BigEndian.Uint16(c.rhead[2:4]))
	case 127:
		if _, err := io.ReadFull(c.br, c.rhead[2:10]); err != nil {
			return false, 0, nil, err
		}
		size = binary.BigEndian.Uint64(c.rhead[2:10])
	}
	if size > maxWSMessageBytes || uint64(len(c.rbuf))+size > maxWSMessageBytes {
		return false, 0, nil, errors.New("websocket message too large")
	}
	var mask [4]byte
	if masked {
		if _, err := io.ReadFull(c.br, c.rhead[10:14]); err != nil {
			return false, 0, nil, err
		}
		copy(mask[:], c.rhead[10:14])
	}
	off := len(c.rbuf)
	c.rbuf = growSlice(c.rbuf, int(size))
	payload := c.rbuf[off : off+int(size)]
	if size > 0 {
		if _, err := io.ReadFull(c.br, payload); err != nil {
			return false, 0, nil, err
		}
		if masked {
			xorMaskInPlace(payload, mask)
		}
	}
	return fin, op, payload, nil
}

func (c *wsConn) close() {
	c.once.Do(func() {
		c.closed.Store(true)
		select {
		case c.wsem <- struct{}{}:
			if mask, err := c.nextMask(); err == nil {
				var frame [8]byte
				out := appendWSFrame(frame[:0], wsOpClose, []byte{0x03, 0xE8}, mask)
				if dw, ok := c.rw.(wsDeadlineWriter); ok {
					_ = dw.SetWriteDeadline(time.Now().Add(wsCloseWriteTimeout))
				}
				_ = writeAll(c.rw, out)
			}
			<-c.wsem
		default:
		}
		_ = c.closer.Close()
	})
}

func (c *wsConn) abort() {
	c.once.Do(func() {
		c.closed.Store(true)
		_ = c.closer.Close()
	})
}
