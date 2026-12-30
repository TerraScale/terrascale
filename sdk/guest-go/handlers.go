package ts

import (
	"encoding/json"
	"runtime/debug"
)

type CronEvent struct {
	Tenant      *Tenant       `json:"tenant,omitempty"`
	Instance    *InstanceInfo `json:"instance,omitempty"`
	Name        string        `json:"name"`
	ScheduledAt string        `json:"scheduledAt"`
	Attempt     int           `json:"attempt"`
}

type QueueEvent[T any] struct {
	Tenant   *Tenant       `json:"tenant,omitempty"`
	Instance *InstanceInfo `json:"instance,omitempty"`
	Queue    string        `json:"queue"`
	ID       string        `json:"id"`
	Attempt  int           `json:"attempt"`
	Payload  T             `json:"payload"`
}

type JobEvent[T any] struct {
	Tenant   *Tenant       `json:"tenant,omitempty"`
	DueAt    string        `json:"dueAt,omitempty"`
	Instance *InstanceInfo `json:"instance,omitempty"`
	ID       string        `json:"id"`
	Export   string        `json:"export"`
	Attempt  int           `json:"attempt"`
	Payload  T             `json:"payload"`
}

type PaymentQuoteRequest struct {
	Instance  *InstanceInfo `json:"instance,omitempty"`
	Reference string        `json:"reference"`
	Page      string        `json:"page"`
	User      *User         `json:"user"`
	Tenant    *Tenant       `json:"tenant,omitempty"`
}

type PaymentQuote struct {
	Reference string `json:"reference"`
	Amount    int    `json:"amount"`
	Currency  string `json:"currency"`
	Title     string `json:"title"`
	Language  string `json:"language,omitempty"`
}

type PaymentConfirmEvent struct {
	Tenant       *Tenant       `json:"tenant,omitempty"`
	Instance     *InstanceInfo `json:"instance,omitempty"`
	Reference    string        `json:"reference"`
	Receipt      string        `json:"receipt"`
	Amount       int           `json:"amount"`
	Currency     string        `json:"currency"`
	Mode         string        `json:"mode"`
	UserID       string        `json:"userId"`
	Page         string        `json:"page"`
	InvocationID string        `json:"invocationId"`
}

type PaymentConfirmResult struct {
	Accepted bool
	Reason   string
}

func HandlePaymentQuote(fn func(*PaymentQuoteRequest) (*PaymentQuote, error)) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var req PaymentQuoteRequest
		if err := DecodeMeta(frame, &req); err != nil {
			return nil, nil, err
		}
		quote, err := fn(&req)
		if err != nil {
			return nil, nil, err
		}
		if quote == nil {
			return nil, nil, &Error{Code: CodeInvalidRequest, Message: "payment quote is required"}
		}
		ref := quote.Reference
		if ref == "" {
			ref = req.Reference
		}
		out := map[string]any{
			"status":    200,
			"reference": ref,
			"amount":    quote.Amount,
			"currency":  quote.Currency,
			"title":     quote.Title,
		}
		if quote.Language != "" {
			out["language"] = quote.Language
		}
		return out, nil, nil
	})
}

func HandlePaymentConfirm(fn func(*PaymentConfirmEvent) (*PaymentConfirmResult, error)) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev PaymentConfirmEvent
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		res, err := fn(&ev)
		if err != nil {
			return nil, nil, err
		}
		if res == nil || !res.Accepted {
			reason := "payment rejected"
			if res != nil && res.Reason != "" {
				reason = res.Reason
			}
			return &Response{Status: 409, Headers: []Header{{"content-type", "text/plain; charset=utf-8"}}}, []byte(reason), nil
		}
		return map[string]any{
			"status":    200,
			"reference": ev.Reference,
			"receipt":   ev.Receipt,
			"amount":    ev.Amount,
			"currency":  ev.Currency,
		}, nil, nil
	})
}

func HandleRequest(router *Router) int32 {
	if router == nil {
		return writeError("nil router")
	}
	return DispatchHandle(router.Dispatch)
}

func DispatchHandle(fn HandlerFunc) (rc int32) {
	ResetTelemetryScope()
	defer func() {
		if rec := recover(); rec != nil {
			CapturePanic(rec, debug.Stack(), "http")
			rc = writeError("internal error")
		}
	}()
	raw := readInput()
	frame, err := ReadFrame(raw)
	if err != nil {
		return writeError("invalid request frame: " + err.Error())
	}
	var req Request
	if err := DecodeMeta(frame, &req); err != nil {
		return writeError("invalid request meta: " + err.Error())
	}
	req.Body = frame.Body
	req.Format = frame.Format
	resp := safeInvoke(fn, &req)
	if resp == nil {
		resp = NoContent()
	}
	return writeResponseFrame(frame.Format, resp)
}

func HandleUploadAuth(fn func(*Request) *Response) int32 {
	return DispatchHandle(fn)
}

func HandleSocketConnect(fn func(*Request) *Response) int32 {
	return DispatchHandle(fn)
}

func HandleLive(fn func(*LiveEvent) (*LiveOutput, error)) (rc int32) {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev LiveEvent
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		out, err := fn(&ev)
		if err != nil {
			return nil, nil, err
		}
		if out == nil {
			out = NewLiveOutput()
		}
		return out, nil, nil
	})
}

func HandleProxyTransform(fn func(*ProxyEvent) (*ProxyOutput, error)) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev ProxyEvent
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		out, err := fn(&ev)
		if err != nil {
			return nil, nil, err
		}
		if out == nil {
			out = &ProxyOutput{Events: []ProxyChunk{}}
		}
		return out, nil, nil
	})
}

func HandleSocketMessage(fn func(*SocketMessage) (*SocketOutput, error)) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var msg SocketMessage
		if err := DecodeMeta(frame, &msg); err != nil {
			return nil, nil, err
		}
		msg.Body = frame.Body
		out, err := fn(&msg)
		if err != nil {
			return nil, nil, err
		}
		if out == nil {
			out = NewSocketOutput()
		}
		return out, out.body, nil
	})
}

func HandleSocketClose(fn func(*SocketClose) (*SocketOutput, error)) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev SocketClose
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		out, err := fn(&ev)
		if err != nil {
			return nil, nil, err
		}
		if out == nil {
			out = NewSocketOutput()
		}
		return out, out.body, nil
	})
}

func HandleCron(fn func(*CronEvent) error) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev CronEvent
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		if err := fn(&ev); err != nil {
			return nil, nil, err
		}
		return map[string]bool{"ok": true}, nil, nil
	})
}

func HandleQueue[T any](fn func(*QueueEvent[T]) error) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev QueueEvent[T]
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		if err := fn(&ev); err != nil {
			return nil, nil, err
		}
		return map[string]bool{"ok": true}, nil, nil
	})
}

func HandleJob[T any](fn func(*JobEvent[T]) error) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		var ev JobEvent[T]
		if err := DecodeMeta(frame, &ev); err != nil {
			return nil, nil, err
		}
		if err := fn(&ev); err != nil {
			return nil, nil, err
		}
		return map[string]bool{"ok": true}, nil, nil
	})
}

func DispatchRaw(fn func(meta json.RawMessage, body []byte, format byte) (any, []byte, error)) int32 {
	return runTypedExport(func(frame Frame) (any, []byte, error) {
		metaJSON, err := FrameMetaJSON(frame)
		if err != nil {
			return nil, nil, err
		}
		return fn(metaJSON, frame.Body, frame.Format)
	})
}

func runTypedExport(fn func(Frame) (any, []byte, error)) (rc int32) {
	ResetTelemetryScope()
	defer func() {
		if rec := recover(); rec != nil {
			CapturePanic(rec, debug.Stack(), "export")
			rc = writeError("internal error")
		}
	}()
	raw := readInput()
	frame, err := ReadFrame(raw)
	if err != nil {
		return writeError("invalid input frame: " + err.Error())
	}
	meta, body, err := fn(frame)
	if err != nil {
		return writeError(err.Error())
	}
	outFrame, err := EncodeFrame(frame.Format, meta, body)
	if err != nil {
		return writeError("failed to encode output frame: " + err.Error())
	}
	writeOutput(outFrame)
	return 0
}

func writeResponseFrame(format byte, resp *Response) int32 {
	if resp.Status == 0 {
		resp.Status = 200
	}
	outFrame, err := EncodeFrame(format, resp, resp.Body)
	if err != nil {
		return writeError("failed to encode response frame: " + err.Error())
	}
	writeOutput(outFrame)
	return 0
}
