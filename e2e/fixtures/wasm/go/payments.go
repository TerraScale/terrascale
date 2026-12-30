package main

import (
	"encoding/json"
	"fmt"
	"net/url"
)

func handlePaymentRoute(method, path string, q url.Values, meta map[string]any) (int32, bool) {
	switch {
	case method == "GET" && path == "/shop":
		ref := q.Get("ref")
		if ref == "" {
			ref = "ord_pix"
		}
		currency := q.Get("currency")
		if currency == "" {
			currency = "brl"
		}
		return writeJSON(200, map[string]any{
			"page":     "shop",
			"ref":      ref,
			"currency": currency,
			"amount":   2500,
			"version":  strField(meta, "version"),
		}), true

	case method == "GET" && path == "/api/paid":
		reply, _ := callHost(hostTsDb, map[string]any{
			"op":         "get",
			"database":   "main",
			"collection": "payments",
			"id":         "latest",
		}, nil)
		if !reply.OK || len(reply.Result) == 0 || string(reply.Result) == "null" {
			return writeOutput(map[string]any{
				"status":  200,
				"headers": [][2]string{{"content-type", "text/plain; charset=utf-8"}},
			}, nil), true
		}
		var doc struct {
			Data struct {
				Value string `json:"value"`
			} `json:"data"`
		}
		_ = json.Unmarshal(reply.Result, &doc)
		return writeOutput(map[string]any{
			"status":  200,
			"headers": [][2]string{{"content-type", "text/plain; charset=utf-8"}},
		}, []byte(doc.Data.Value)), true

	default:
		return 0, false
	}
}

//go:wasmexport payment_quote
func paymentQuote() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid payment_quote frame")
	}
	reference := strField(meta, "reference")
	page := strField(meta, "page")
	currency := "brl"
	if parsed, err := url.Parse(page); err == nil {
		if c := parsed.Query().Get("currency"); len(c) == 3 {
			currency = c
		}
	}
	return writeOutput(map[string]any{
		"status":    200,
		"reference": reference,
		"amount":    2500,
		"currency":  currency,
		"title":     "Shop",
		"language":  "pt-BR",
	}, nil)
}

//go:wasmexport payment_confirm
func paymentConfirm() int32 {
	meta, _, ok := decodeFrame(readInput())
	if !ok {
		return failWith("invalid payment_confirm frame")
	}
	reference := strField(meta, "reference")
	receipt := strField(meta, "receipt")
	mode := strField(meta, "mode")
	currency := strField(meta, "currency")
	amount := 0
	if raw, ok := meta["amount"].(float64); ok {
		amount = int(raw)
	}
	value := fmt.Sprintf("%s:%s:%d:%s", reference, mode, amount, currency)
	reply, _ := callHost(hostTsDb, map[string]any{
		"op":         "upsert",
		"database":   "main",
		"collection": "payments",
		"id":         "latest",
		"data":       map[string]any{"value": value},
	}, nil)
	if !reply.OK {
		return failWith("payment receipt upsert failed")
	}
	return writeOutput(map[string]any{
		"status":    200,
		"reference": reference,
		"receipt":   receipt,
		"amount":    amount,
		"currency":  currency,
	}, nil)
}
