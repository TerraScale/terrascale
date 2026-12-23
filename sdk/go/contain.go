package terrascale

import (
	"fmt"
	"io"
	"log"
	"net/http"
	"runtime/debug"
)

type livePanic struct {
	value any
	stack []byte
}

func callbackPanicked(what string, v any) *SdkError {
	cause, ok := v.(error)
	if !ok {
		cause = fmt.Errorf("panic: %v", v)
	}
	return NewSdkError(KindNetwork, CodeCallbackPanicked, "The "+what+" panicked.", 0, cause)
}

func callListener(fn func()) (caught *livePanic) {
	panicked := true
	defer func() {
		if panicked {
			caught = &livePanic{value: recover(), stack: debug.Stack()}
		}
	}()
	fn()
	panicked = false
	return nil
}

func reportLivePanics(handler func(any), panics []livePanic) {
	if len(panics) == 0 {
		return
	}
	if handler == nil {
		panic(panics[0].value)
	}
	for _, p := range panics {
		handler(p.value)
	}
}

func containLivePanics(handler func(any), panics []livePanic) {
	for _, p := range panics {
		if handler != nil {
			value := p.value
			failed := callListener(func() { handler(value) })
			if failed == nil {
				continue
			}
			log.Printf("terrascale: OnListenerPanic panicked: %v\n%s", failed.value, failed.stack)
		}
		log.Printf("terrascale: a live callback panicked: %v\n%s", p.value, p.stack)
	}
}

func (t *transport) roundTrip(req *http.Request, contain bool) (resp *http.Response, err error) {
	if !contain {
		return t.cfg.guarded.Do(req)
	}
	defer func() {
		if v := recover(); v != nil {
			resp, err = nil, callbackPanicked("HTTP client", v)
		}
	}()
	resp, err = t.cfg.guarded.Do(req)
	if err == nil && resp.Body != nil && resp.Body != http.NoBody {
		resp.Body = &containedBody{body: resp.Body, what: "HTTP response body"}
	}
	return resp, err
}

func containRequestBody(req *http.Request) {
	if req.Body == nil || req.Body == http.NoBody {
		return
	}
	req.Body = &containedBody{body: req.Body, what: "request body reader"}
	if getBody := req.GetBody; getBody != nil {
		req.GetBody = func() (io.ReadCloser, error) {
			body, err := getBody()
			if err != nil || body == nil || body == http.NoBody {
				return body, err
			}
			return &containedBody{body: body, what: "request body reader"}, nil
		}
	}
}

type containedBody struct {
	body io.ReadCloser
	what string
}

func (b *containedBody) Read(p []byte) (n int, err error) {
	defer func() {
		if v := recover(); v != nil {
			n, err = 0, callbackPanicked(b.what, v)
		}
	}()
	return b.body.Read(p)
}

func (b *containedBody) Close() (err error) {
	defer func() {
		if v := recover(); v != nil {
			err = callbackPanicked(b.what, v)
		}
	}()
	return b.body.Close()
}
