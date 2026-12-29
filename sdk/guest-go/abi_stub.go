//go:build !(wasip1 && wasm)

package ts

import "sync"

type HostTransport func(module string, frame []byte) ([]byte, error)

var (
	stubMu        sync.RWMutex
	stubTransport HostTransport
	stubInput     []byte
	stubOutput    []byte
	stubError     string
)

func SetHostTransport(fn HostTransport) {
	stubMu.Lock()
	stubTransport = fn
	stubMu.Unlock()
}

func SetTestInput(frame []byte) {
	stubMu.Lock()
	stubInput = append([]byte(nil), frame...)
	stubOutput = nil
	stubError = ""
	stubMu.Unlock()
}

func TestOutput() ([]byte, string) {
	stubMu.RLock()
	defer stubMu.RUnlock()
	return append([]byte(nil), stubOutput...), stubError
}

func readInput() []byte {
	stubMu.RLock()
	defer stubMu.RUnlock()
	return append([]byte(nil), stubInput...)
}

func writeOutput(data []byte) {
	stubMu.Lock()
	stubOutput = append([]byte(nil), data...)
	stubMu.Unlock()
}

func writeError(msg string) int32 {
	if msg == "" {
		msg = "guest error"
	}
	if len(msg) > MaxErrorBytes {
		msg = msg[:MaxErrorBytes]
	}
	stubMu.Lock()
	stubError = msg
	stubMu.Unlock()
	return 1
}

func invokeHostModule(module string, frame []byte) ([]byte, error) {
	stubMu.RLock()
	fn := stubTransport
	stubMu.RUnlock()
	if fn == nil {
		return nil, &Error{Code: CodeUnavailable, Message: "no host transport configured for " + module}
	}
	return fn(module, frame)
}
