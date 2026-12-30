package main

import (
	"encoding/hex"
	"strconv"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

type Stamp struct {
	X     int `json:"x"`
	Y     int `json:"y"`
	Color int `json:"color"`
}
type Stamped struct {
	Cells int `json:"cells"`
}

func describe() (*ts.DescribeBuilder, error) {
	label := ts.TextI18n("Mural", "Pixel wall")
	integer := map[string]string{"type": "integer"}
	schema := map[string]any{"type": "object", "properties": map[string]any{"x": integer, "y": integer, "color": integer}, "required": []string{"x", "y", "color"}}
	return ts.Describe().Menu(ts.MenuItem{ID: "wall", Path: "/", Label: label}).
		Permission("paint", "Pintar", "Paint").
		Tool(ts.ToolDef{Name: "stamp", Export: "handle_tool", Permission: "paint", Description: ts.TextI18n("Carimbar", "Paint a plus"), Input: schema}), nil
}

//go:wasmexport describe_manifest
func manifest() int32 { return ts.HandleDescribe(describe) }

//go:wasmexport handle_tool
func tool() int32 {
	return ts.HandleTool(func(input *ts.AppCallInput[Stamp]) (Stamped, error) {
		mark := input.Payload
		if mark.X < 1 || mark.X >= 127 || mark.Y < 1 || mark.Y >= 79 || mark.Color < 0 || mark.Color >= 16 {
			return Stamped{}, &ts.Error{Code: ts.CodeInvalidRequest, Message: "Stamp outside wall"}
		}
		if err := allow("app-" + input.Caller.App); err != nil {
			return Stamped{}, err
		}
		nonce, err := ts.Crypto.Random(8)
		if err != nil {
			return Stamped{}, err
		}
		center := mark.Y*128 + mark.X
		stroke := Stroke{Key: key(now()) + hex.EncodeToString(nonce), Color: mark.Color, Pixels: []int{center - 128, center - 1, center, center + 1, center + 128}}
		if _, err = strokes.Insert(stroke); err != nil {
			return Stamped{}, err
		}
		if _, err = ts.Realtime.Publish(roomName, "stamp", Reply{Visitor: "app", Stroke: &stroke}); err != nil {
			return Stamped{}, err
		}
		return Stamped{Cells: len(stroke.Pixels)}, nil
	})
}

func discovery(report *Report) error {
	builder, err := describe()
	if err != nil {
		return err
	}
	description := builder.Build()
	report.Results["Menu, permissions and tools"] = description.Menu[0].Label.En + " · " + description.Permissions[0].ID + " · " + description.Tools[0].Name
	registry, err := ts.GetAppRegistry()
	if err != nil {
		return err
	}
	status := number(len(registry.Apps)) + " apps"
	quake, err := ts.CallApp[struct {
		Magnitude float64 `json:"magnitude"`
	}]("radar", "handle_tool", struct{}{})
	if err != nil {
		status += " · radar unavailable (" + ts.ErrorCode(err) + ")"
	} else if quake.Magnitude > 0 {
		status += " · magnitude " + strconv.FormatFloat(quake.Magnitude, 'f', 1, 64)
	} else {
		status += " · radar replied"
	}
	report.Results["App calls and discovery"] = status
	return nil
}

func brokenLink(result *Report) error {
	start := now()
	defer ts.Telemetry.Span("wall.check_link")()
	_, _, err := files.Get("proofs/missing.svg")
	if err == nil {
		return &ts.Error{Code: ts.CodeConflict, Message: "Proof exists"}
	}
	id := ts.Telemetry.CaptureError(err)
	ts.Log.Info("Wall link check", map[string]any{"code": ts.ErrorCode(err)})
	ts.Telemetry.Event("wall.link_checked", map[string]any{"error": ts.ErrorCode(err)})
	ts.Telemetry.Count("wall.broken_links", 1, nil)
	result.Results["Log and telemetry"] = ts.ErrorCode(err) + " · " + id
	result.Results["Custom trace spans"] = "wall.check_link · " + key(now()-start) + " ms"
	return nil
}

func quoteTip(request *ts.PaymentQuoteRequest) (*ts.PaymentQuote, error) {
	return &ts.PaymentQuote{Reference: request.Reference, Amount: 125, Currency: "usd", Title: "Wall tip"}, nil
}
func confirmTip(event *ts.PaymentConfirmEvent) (*ts.PaymentConfirmResult, error) {
	return &ts.PaymentConfirmResult{Accepted: event.Receipt != "" && event.Reference != "" && event.Amount == 125 && event.Currency == "usd"}, nil
}

//go:wasmexport payment_quote
func quote() int32 { return ts.HandlePaymentQuote(quoteTip) }

//go:wasmexport payment_confirm
func confirm() int32 { return ts.HandlePaymentConfirm(confirmTip) }
