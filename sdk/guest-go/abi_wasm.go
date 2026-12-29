//go:build wasip1 && wasm

package ts

import "encoding/binary"

//go:wasmimport extism:host/env input_length
func extismInputLength() uint64

//go:wasmimport extism:host/env input_load_u8
func extismInputLoadU8(offset uint64) uint32

//go:wasmimport extism:host/env input_load_u64
func extismInputLoadU64(offset uint64) uint64

//go:wasmimport extism:host/env output_set
func extismOutputSet(offset uint64, length uint64)

//go:wasmimport extism:host/env error_set
func extismErrorSet(offset uint64)

//go:wasmimport extism:host/env alloc
func extismAlloc(length uint64) uint64

//go:wasmimport extism:host/env free
func extismFree(offset uint64)

//go:wasmimport extism:host/env length
func extismLength(offset uint64) uint64

//go:wasmimport extism:host/env load_u8
func extismLoadU8(offset uint64) uint32

//go:wasmimport extism:host/env load_u64
func extismLoadU64(offset uint64) uint64

//go:wasmimport extism:host/env store_u8
func extismStoreU8(offset uint64, value uint32)

//go:wasmimport extism:host/env store_u64
func extismStoreU64(offset uint64, value uint64)

//go:wasmimport extism:host/user ts_db
func hostDB(ptr uint64) uint64

//go:wasmimport extism:host/user ts_files
func hostFiles(ptr uint64) uint64

//go:wasmimport extism:host/user ts_queues
func hostQueues(ptr uint64) uint64

//go:wasmimport extism:host/user ts_jobs
func hostJobs(ptr uint64) uint64

//go:wasmimport extism:host/user ts_auth
func hostAuth(ptr uint64) uint64

//go:wasmimport extism:host/user ts_secrets
func hostSecrets(ptr uint64) uint64

//go:wasmimport extism:host/user ts_http_fetch
func hostHTTPFetch(ptr uint64) uint64

//go:wasmimport extism:host/user ts_crypto
func hostCrypto(ptr uint64) uint64

//go:wasmimport extism:host/user ts_realtime
func hostRealtime(ptr uint64) uint64

//go:wasmimport extism:host/user ts_log
func hostLog(ptr uint64) uint64

//go:wasmimport extism:host/user ts_app_call
func hostAppCall(ptr uint64) uint64

//go:wasmimport extism:host/user ts_telemetry
func hostTelemetry(ptr uint64) uint64

func readInput() []byte {
	n := int(extismInputLength())
	if n <= 0 {
		return nil
	}
	buf := make([]byte, n)
	i := 0
	for ; i+8 <= n; i += 8 {
		binary.LittleEndian.PutUint64(buf[i:i+8], extismInputLoadU64(uint64(i)))
	}
	for ; i < n; i++ {
		buf[i] = byte(extismInputLoadU8(uint64(i)))
	}
	return buf
}

func allocBytes(data []byte) uint64 {
	n := uint64(len(data))
	off := extismAlloc(n)
	i := 0
	for ; i+8 <= len(data); i += 8 {
		extismStoreU64(off+uint64(i), binary.LittleEndian.Uint64(data[i:i+8]))
	}
	for ; i < len(data); i++ {
		extismStoreU8(off+uint64(i), uint32(data[i]))
	}
	return off
}

func readMemory(off uint64) []byte {
	n := int(extismLength(off))
	if n <= 0 {
		return nil
	}
	buf := make([]byte, n)
	i := 0
	for ; i+8 <= n; i += 8 {
		binary.LittleEndian.PutUint64(buf[i:i+8], extismLoadU64(off+uint64(i)))
	}
	for ; i < n; i++ {
		buf[i] = byte(extismLoadU8(off + uint64(i)))
	}
	return buf
}

func writeOutput(data []byte) {
	if len(data) == 0 {
		extismOutputSet(0, 0)
		return
	}
	off := allocBytes(data)
	extismOutputSet(off, uint64(len(data)))
}

func writeError(msg string) int32 {
	if msg == "" {
		msg = "guest error"
	}
	if len(msg) > MaxErrorBytes {
		msg = msg[:MaxErrorBytes]
	}
	off := allocBytes([]byte(msg))
	extismErrorSet(off)
	return 1
}

func invokeHostModule(module string, frame []byte) ([]byte, error) {
	switch module {
	case ModuleDB, ModuleFiles, ModuleQueues, ModuleJobs, ModuleAuth,
		ModuleSecrets, ModuleHTTPFetch, ModuleCrypto, ModuleRealtime, ModuleLog, ModuleAppCall, ModuleTelemetry:
	default:
		return nil, &Error{Code: CodeInvalidRequest, Message: "unknown host module: " + module}
	}
	reqOff := allocBytes(frame)
	var respOff uint64
	switch module {
	case ModuleDB:
		respOff = hostDB(reqOff)
	case ModuleFiles:
		respOff = hostFiles(reqOff)
	case ModuleQueues:
		respOff = hostQueues(reqOff)
	case ModuleJobs:
		respOff = hostJobs(reqOff)
	case ModuleAuth:
		respOff = hostAuth(reqOff)
	case ModuleSecrets:
		respOff = hostSecrets(reqOff)
	case ModuleHTTPFetch:
		respOff = hostHTTPFetch(reqOff)
	case ModuleCrypto:
		respOff = hostCrypto(reqOff)
	case ModuleRealtime:
		respOff = hostRealtime(reqOff)
	case ModuleLog:
		respOff = hostLog(reqOff)
	case ModuleAppCall:
		respOff = hostAppCall(reqOff)
	case ModuleTelemetry:
		respOff = hostTelemetry(reqOff)
	}
	extismFree(reqOff)
	resp := readMemory(respOff)
	extismFree(respOff)
	return resp, nil
}
