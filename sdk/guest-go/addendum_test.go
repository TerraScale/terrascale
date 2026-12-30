package ts_test

import (
	"bytes"
	"encoding/json"
	"testing"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
	"github.com/TerraScale/terrascale/sdk/guest-go/apps"
)

func TestAppCallsDescribeAndSharedAssets(t *testing.T) {
	req := &ts.Request{
		SharedAssets: map[string]string{"theme": "/assets/v/0123456789abcdef/"},
	}
	if got := req.SharedAsset("theme", "/app.css"); got != "/assets/v/0123456789abcdef/app.css" {
		t.Fatalf("unexpected shared asset url: %q", got)
	}
	if got := req.SharedAsset("missing", "app.css"); got != "" {
		t.Fatalf("expected empty url for missing bundle, got %q", got)
	}

	type CalcOut struct {
		Total int `json:"total"`
	}
	ts.SetHostTransport(func(module string, raw []byte) ([]byte, error) {
		if module != ts.ModuleAppCall {
			t.Fatalf("unexpected module: %s", module)
		}
		frame, err := ts.ReadFrame(raw)
		if err != nil {
			return nil, err
		}
		var meta map[string]any
		if err := ts.DecodeMeta(frame, &meta); err != nil {
			return nil, err
		}
		switch meta["op"] {
		case "call":
			return ts.EncodeFrame(frame.Format, map[string]any{
				"ok":     true,
				"result": map[string]any{"result": map[string]any{"total": 420}},
			}, nil)
		case "registry":
			return ts.EncodeFrame(frame.Format, map[string]any{
				"ok": true,
				"result": map[string]any{
					"apps": []any{
						map[string]any{"app": "billing", "mount": "/billing", "version": "v1"},
					},
				},
			}, nil)
		default:
			return ts.EncodeFrame(frame.Format, map[string]any{"ok": false, "error": map[string]any{"code": ts.CodeInvalidRequest, "message": "bad op"}}, nil)
		}
	})

	calc, err := apps.Call[CalcOut]("billing", "calc_total", map[string]any{"cents": 400})
	if err != nil || calc.Total != 420 {
		t.Fatalf("apps.Call failed: %v %#v", err, calc)
	}
	reg, err := apps.Registry()
	if err != nil || len(reg.Apps) != 1 || reg.Apps[0].App != "billing" {
		t.Fatalf("apps.Registry failed: %v %#v", err, reg)
	}

	in, _ := ts.EncodeFrame(ts.FormatJSON, map[string]any{"payload": map[string]any{"n": 7}, "caller": map[string]any{"app": "shop"}}, nil)
	ts.SetTestInput(in)
	rc := ts.HandleTool(func(in *ts.AppCallInput[struct{ N int }]) (map[string]int, error) {
		return map[string]int{"double": in.Payload.N * 2}, nil
	})
	if rc != 0 {
		_, emsg := ts.TestOutput()
		t.Fatalf("HandleTool failed: %s", emsg)
	}
	outBytes, _ := ts.TestOutput()
	outFrame, _ := ts.ReadFrame(outBytes)
	if !bytes.Contains(outFrame.Meta, []byte(`"double":14`)) {
		t.Fatalf("unexpected tool output: %s", outFrame.Meta)
	}

	inDesc, _ := ts.EncodeFrame(ts.FormatJSON, map[string]any{}, nil)
	ts.SetTestInput(inDesc)
	rc = ts.HandleDescribe(func() (*ts.DescribeBuilder, error) {
		return ts.Describe().
			Menu(ts.MenuItem{ID: "m1", Path: "/", Label: ts.TextI18n("Inicio", "Home")}).
			Permission("p.read", "Ler", "Read").
			Tool(ts.ToolDef{Name: "t1", Export: "tool_t1", Description: ts.TextI18n("Desc", "Desc"), Input: map[string]any{"type": "object"}}), nil
	})
	if rc != 0 {
		_, emsg := ts.TestOutput()
		t.Fatalf("HandleDescribe failed: %s", emsg)
	}
	descBytes, _ := ts.TestOutput()
	descFrame, _ := ts.ReadFrame(descBytes)
	var desc ts.AppDescription
	if err := json.Unmarshal(descFrame.Meta, &desc); err != nil {
		t.Fatalf("decode describe: %v", err)
	}
	if len(desc.Menu) != 1 || desc.Menu[0].Label.PtBR != "Inicio" || len(desc.Permissions) != 1 || len(desc.Tools) != 1 {
		t.Fatalf("unexpected description: %#v", desc)
	}

	pqIn, _ := ts.EncodeFrame(ts.FormatJSON, map[string]any{"reference": "p1", "page": "/buy", "user": map[string]any{"id": "u1"}}, nil)
	ts.SetTestInput(pqIn)
	rc = ts.HandlePaymentQuote(func(req *ts.PaymentQuoteRequest) (*ts.PaymentQuote, error) {
		return &ts.PaymentQuote{Reference: req.Reference, Amount: 1200, Currency: "brl", Title: "Plan", Language: "pt-BR"}, nil
	})
	if rc != 0 {
		_, emsg := ts.TestOutput()
		t.Fatalf("HandlePaymentQuote failed: %s", emsg)
	}
	pqBytes, _ := ts.TestOutput()
	pqFrame, _ := ts.ReadFrame(pqBytes)
	if !bytes.Contains(pqFrame.Meta, []byte(`"amount":1200`)) || !bytes.Contains(pqFrame.Meta, []byte(`"status":200`)) {
		t.Fatalf("unexpected quote output: %s", pqFrame.Meta)
	}

	pcIn, _ := ts.EncodeFrame(ts.FormatJSON, map[string]any{"reference": "p1", "receipt": "rc1", "amount": 1200, "currency": "brl", "mode": "live", "userId": "u1", "page": "/buy", "invocationId": "i1"}, nil)
	ts.SetTestInput(pcIn)
	rc = ts.HandlePaymentConfirm(func(ev *ts.PaymentConfirmEvent) (*ts.PaymentConfirmResult, error) {
		return &ts.PaymentConfirmResult{Accepted: ev.Receipt == "rc1"}, nil
	})
	if rc != 0 {
		_, emsg := ts.TestOutput()
		t.Fatalf("HandlePaymentConfirm failed: %s", emsg)
	}
	pcBytes, _ := ts.TestOutput()
	pcFrame, _ := ts.ReadFrame(pcBytes)
	if !bytes.Contains(pcFrame.Meta, []byte(`"receipt":"rc1"`)) || !bytes.Contains(pcFrame.Meta, []byte(`"status":200`)) {
		t.Fatalf("unexpected confirm output: %s", pcFrame.Meta)
	}
}
