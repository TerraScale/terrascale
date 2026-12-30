//go:build wasip1 && wasm

package ts

import (
	"math"
	"runtime"
	"unsafe"
)

//go:wasmimport terrascale input_len
func hostInputLen() uint32

//go:wasmimport terrascale input_read
func hostInputRead(ptr unsafe.Pointer)

//go:wasmimport terrascale output_write
func hostOutputWrite(ptr unsafe.Pointer, length uint32)

//go:wasmimport terrascale error_write
func hostErrorWrite(ptr unsafe.Pointer, length uint32)

//go:wasmimport terrascale response_read
func hostResponseRead(ptr unsafe.Pointer)

//go:wasmimport terrascale ts_db
func hostDB(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_files
func hostFiles(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_queues
func hostQueues(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_jobs
func hostJobs(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_auth
func hostAuth(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_secrets
func hostSecrets(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_http_fetch
func hostHTTPFetch(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_crypto
func hostCrypto(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_realtime
func hostRealtime(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_log
func hostLog(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_app_call
func hostAppCall(ptr unsafe.Pointer, length uint32) uint32

//go:wasmimport terrascale ts_telemetry
func hostTelemetry(ptr unsafe.Pointer, length uint32) uint32

func readInput() []byte {
	n := int(hostInputLen())
	if n <= 0 {
		return nil
	}
	buf := make([]byte, n)
	hostInputRead(unsafe.Pointer(unsafe.SliceData(buf)))
	runtime.KeepAlive(buf)
	return buf
}

func writeOutput(data []byte) {
	if len(data) == 0 {
		hostOutputWrite(nil, 0)
		return
	}
	hostOutputWrite(unsafe.Pointer(unsafe.SliceData(data)), uint32(len(data)))
	runtime.KeepAlive(data)
}

func writeError(msg string) int32 {
	if msg == "" {
		msg = "guest error"
	}
	msg = truncateString(msg, MaxErrorBytes)
	hostErrorWrite(unsafe.Pointer(unsafe.StringData(msg)), uint32(len(msg)))
	runtime.KeepAlive(msg)
	return 1
}

func invokeHostModule(module string, frame []byte) ([]byte, error) {
	if uint64(len(frame)) > uint64(math.MaxUint32) {
		return nil, &Error{Code: CodeInvalidRequest, Message: "host request frame exceeds address limit"}
	}
	var ptr unsafe.Pointer
	if len(frame) > 0 {
		ptr = unsafe.Pointer(unsafe.SliceData(frame))
	}
	length := uint32(len(frame))
	var respLen uint32
	switch module {
	case ModuleDB:
		respLen = hostDB(ptr, length)
	case ModuleFiles:
		respLen = hostFiles(ptr, length)
	case ModuleQueues:
		respLen = hostQueues(ptr, length)
	case ModuleJobs:
		respLen = hostJobs(ptr, length)
	case ModuleAuth:
		respLen = hostAuth(ptr, length)
	case ModuleSecrets:
		respLen = hostSecrets(ptr, length)
	case ModuleHTTPFetch:
		respLen = hostHTTPFetch(ptr, length)
	case ModuleCrypto:
		respLen = hostCrypto(ptr, length)
	case ModuleRealtime:
		respLen = hostRealtime(ptr, length)
	case ModuleLog:
		respLen = hostLog(ptr, length)
	case ModuleAppCall:
		respLen = hostAppCall(ptr, length)
	case ModuleTelemetry:
		respLen = hostTelemetry(ptr, length)
	default:
		return nil, &Error{Code: CodeInvalidRequest, Message: "unknown host module: " + module}
	}
	runtime.KeepAlive(frame)
	if respLen == 0 {
		return nil, nil
	}
	if respLen > uint32(math.MaxInt32) {
		return nil, &Error{Code: CodeInternal, Message: "host response frame exceeds address limit"}
	}
	resp := make([]byte, int(respLen))
	hostResponseRead(unsafe.Pointer(unsafe.SliceData(resp)))
	runtime.KeepAlive(resp)
	return resp, nil
}
