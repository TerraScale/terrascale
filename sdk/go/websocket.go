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
)

const (
	MaxChannelFrameBytes = 64 * 1024
	maxWSMessageBytes    = 1 << 20
	wsGUID               = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
	wsOpContinuation     = 0x0
	wsOpText             = 0x1
	wsOpBinary           = 0x2
	wsOpClose            = 0x8
	wsOpPing             = 0x9
	wsOpPong             = 0xA
)

var errWSClosed = errors.New("websocket closed")

type wsConn struct {
	rw     io.ReadWriter
	closer io.Closer
	br     *bufio.Reader
	wmu    sync.Mutex
	closed atomic.Bool
	once   sync.Once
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
	return &wsConn{rw: rw, closer: resp.Body, br: bufio.NewReaderSize(rw, 16*1024)}, nil
}

func wsAccept(key string) string {
	sum := sha1.Sum([]byte(key + wsGUID))
	return base64.StdEncoding.EncodeToString(sum[:])
}

func (c *wsConn) writeFrame(op byte, payload []byte) error {
	if c.closed.Load() {
		return errWSClosed
	}
	var header [14]byte
	header[0] = 0x80 | op
	n := 2
	switch size := len(payload); {
	case size < 126:
		header[1] = 0x80 | byte(size)
	case size <= 0xFFFF:
		header[1] = 0x80 | 126
		binary.BigEndian.PutUint16(header[2:], uint16(size))
		n = 4
	default:
		header[1] = 0x80 | 127
		binary.BigEndian.PutUint64(header[2:], uint64(size))
		n = 10
	}
	if _, err := rand.Read(header[n : n+4]); err != nil {
		return err
	}
	mask := header[n : n+4]
	n += 4
	frame := make([]byte, n+len(payload))
	copy(frame, header[:n])
	for i, b := range payload {
		frame[n+i] = b ^ mask[i&3]
	}
	c.wmu.Lock()
	defer c.wmu.Unlock()
	_, err := c.rw.Write(frame)
	return err
}

func (c *wsConn) readMessage() ([]byte, error) {
	var message []byte
	fragmented := false
	for {
		fin, op, payload, err := c.readFrame()
		if err != nil {
			return nil, err
		}
		switch op {
		case wsOpPing:
			if err := c.writeFrame(wsOpPong, payload); err != nil {
				return nil, err
			}
			continue
		case wsOpPong:
			continue
		case wsOpClose:
			_ = c.writeFrame(wsOpClose, closePayload(payload))
			return nil, io.EOF
		case wsOpText, wsOpBinary:
			if fragmented {
				return nil, errors.New("websocket protocol error: unexpected data frame")
			}
			message = payload
			fragmented = !fin
		case wsOpContinuation:
			if !fragmented {
				return nil, errors.New("websocket protocol error: unexpected continuation frame")
			}
			if len(message)+len(payload) > maxWSMessageBytes {
				return nil, errors.New("websocket message too large")
			}
			message = append(message, payload...)
			fragmented = !fin
		default:
			return nil, errors.New("websocket protocol error: unknown opcode")
		}
		if !fragmented {
			return message, nil
		}
	}
}

func closePayload(payload []byte) []byte {
	if len(payload) >= 2 {
		return payload[:2]
	}
	return nil
}

func (c *wsConn) readFrame() (bool, byte, []byte, error) {
	var head [2]byte
	if _, err := io.ReadFull(c.br, head[:]); err != nil {
		return false, 0, nil, err
	}
	fin := head[0]&0x80 != 0
	op := head[0] & 0x0F
	if head[0]&0x70 != 0 {
		return false, 0, nil, errors.New("websocket protocol error: reserved bits set")
	}
	masked := head[1]&0x80 != 0
	size := uint64(head[1] & 0x7F)
	switch size {
	case 126:
		var ext [2]byte
		if _, err := io.ReadFull(c.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		size = uint64(binary.BigEndian.Uint16(ext[:]))
	case 127:
		var ext [8]byte
		if _, err := io.ReadFull(c.br, ext[:]); err != nil {
			return false, 0, nil, err
		}
		size = binary.BigEndian.Uint64(ext[:])
	}
	if size > maxWSMessageBytes {
		return false, 0, nil, errors.New("websocket message too large")
	}
	var mask [4]byte
	if masked {
		if _, err := io.ReadFull(c.br, mask[:]); err != nil {
			return false, 0, nil, err
		}
	}
	payload := make([]byte, size)
	if _, err := io.ReadFull(c.br, payload); err != nil {
		return false, 0, nil, err
	}
	if masked {
		for i := range payload {
			payload[i] ^= mask[i&3]
		}
	}
	return fin, op, payload, nil
}

func (c *wsConn) close() {
	c.once.Do(func() {
		_ = c.writeFrame(wsOpClose, []byte{0x03, 0xE8})
		c.closed.Store(true)
		_ = c.closer.Close()
	})
}
