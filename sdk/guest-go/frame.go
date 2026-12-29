package ts

import (
	"bytes"
	"encoding/binary"
	"encoding/json"
	"errors"
	"strconv"
	"sync/atomic"
)

const (
	FormatJSON        byte = 1
	FormatMessagePack byte = 2
	FrameHeaderSize        = 8
	MaxMetaBytes           = 1 << 20
	MaxRequestBytes        = 8 << 20
	MaxResponseBytes       = 32 << 20
	MaxHostCallBytes       = 8 << 20
	MaxFileCallBytes       = 32 << 20
	MaxFetchBytes          = 16 << 20
	MaxStateBytes          = 16 << 10
	MaxSocketMsgBytes      = 64 << 10
	MaxDescribeBytes       = 256 << 10
	MaxErrorBytes          = 4096
	MaxFrameDepth          = 40

	ModuleDB        = "ts_db"
	ModuleFiles     = "ts_files"
	ModuleQueues    = "ts_queues"
	ModuleJobs      = "ts_jobs"
	ModuleAuth      = "ts_auth"
	ModuleSecrets   = "ts_secrets"
	ModuleHTTPFetch = "ts_http_fetch"
	ModuleCrypto    = "ts_crypto"
	ModuleRealtime  = "ts_realtime"
	ModuleLog       = "ts_log"
	ModuleAppCall   = "ts_app_call"
	ModuleTelemetry = "ts_telemetry"
)

type Frame struct {
	Format byte
	Meta   []byte
	Body   []byte
}

var defaultFormat atomic.Uint32

func init() {
	defaultFormat.Store(uint32(FormatJSON))
}

func WireFormat() byte {
	f := byte(defaultFormat.Load())
	if f != FormatMessagePack {
		return FormatJSON
	}
	return f
}

func SetWireFormat(format byte) {
	if format == FormatMessagePack {
		defaultFormat.Store(uint32(FormatMessagePack))
		return
	}
	defaultFormat.Store(uint32(FormatJSON))
}

func ReadFrame(raw []byte) (Frame, error) {
	if len(raw) < FrameHeaderSize {
		return Frame{}, errors.New("frame is shorter than 8 bytes")
	}
	format := raw[0]
	if format != FormatJSON && format != FormatMessagePack {
		return Frame{}, errors.New("unsupported frame format: " + strconv.Itoa(int(format)))
	}
	if (raw[1] | raw[2] | raw[3]) != 0 {
		return Frame{}, errors.New("frame reserved header bytes must be zero")
	}
	metaLen := binary.LittleEndian.Uint32(raw[4:8])
	if metaLen == 0 {
		return Frame{}, errors.New("frame meta must not be empty")
	}
	if metaLen > MaxMetaBytes {
		return Frame{}, errors.New("frame meta exceeds 1 MiB limit")
	}
	if uint64(metaLen) > uint64(len(raw)-FrameHeaderSize) {
		return Frame{}, errors.New("frame meta length exceeds frame length")
	}
	meta := raw[FrameHeaderSize : FrameHeaderSize+int(metaLen)]
	body := raw[FrameHeaderSize+int(metaLen):]
	return Frame{Format: format, Meta: meta, Body: body}, nil
}

func WriteFrame(format byte, meta []byte, body []byte) ([]byte, error) {
	if format != FormatJSON && format != FormatMessagePack {
		return nil, errors.New("unsupported frame format: " + strconv.Itoa(int(format)))
	}
	if len(meta) == 0 {
		return nil, errors.New("frame meta must not be empty")
	}
	if len(meta) > MaxMetaBytes {
		return nil, errors.New("frame meta exceeds 1 MiB limit")
	}
	out := make([]byte, FrameHeaderSize+len(meta)+len(body))
	out[0] = format
	binary.LittleEndian.PutUint32(out[4:8], uint32(len(meta)))
	copy(out[FrameHeaderSize:], meta)
	if len(body) > 0 {
		copy(out[FrameHeaderSize+len(meta):], body)
	}
	return out, nil
}

func EncodeFrame(format byte, meta any, body []byte) ([]byte, error) {
	if format != FormatJSON && format != FormatMessagePack {
		format = WireFormat()
	}
	jsonMeta, err := json.Marshal(meta)
	if err != nil {
		return nil, err
	}
	if len(jsonMeta) == 0 || jsonMeta[0] != '{' {
		return nil, errors.New("frame meta must be an object")
	}
	if format == FormatMessagePack {
		mpMeta, err := jsonToMsgPack(jsonMeta)
		if err != nil {
			return nil, err
		}
		return WriteFrame(FormatMessagePack, mpMeta, body)
	}
	return WriteFrame(FormatJSON, jsonMeta, body)
}

func DecodeMeta(frame Frame, dst any) error {
	jsonMeta := frame.Meta
	if frame.Format == FormatMessagePack {
		var err error
		jsonMeta, err = msgPackToJSON(frame.Meta)
		if err != nil {
			return err
		}
	} else {
		trimmed := bytes.TrimSpace(jsonMeta)
		if len(trimmed) == 0 || trimmed[0] != '{' {
			return errors.New("frame meta must be a JSON object")
		}
	}
	return json.Unmarshal(jsonMeta, dst)
}

func FrameMetaJSON(frame Frame) ([]byte, error) {
	if frame.Format == FormatMessagePack {
		return msgPackToJSON(frame.Meta)
	}
	return frame.Meta, nil
}
