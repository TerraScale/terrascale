package main

import (
	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

const source = "https://earthquake.usgs.gov/earthquakes/feed/v1.0/summary/significant_week.geojson"
const changes = "https://stream.wikimedia.org/v2/stream/recentchange"

func inspiration(report *Report) error {
	label, err := ts.Secrets.Get("WALL_AGENT")
	if err != nil {
		return err
	}
	if label == "" {
		return &ts.Error{Code: ts.CodeNotFound, Message: "Missing agent label"}
	}
	response, err := ts.Fetch.Do(ts.FetchRequest{URL: source, TimeoutMs: 4000, ClientCertificate: certificate, SecretHeaders: []ts.Header{{"user-agent", "{{WALL_AGENT}}"}}})
	if err != nil {
		report.Results["Secrets and fetch"] = "Agent loaded · " + ts.ErrorCode(err)
		return nil
	}
	report.Results["Secrets and fetch"] = "USGS " + number(response.Status) + " · " + number(len(response.Body)) + " bytes"
	return nil
}

func mayStream(req *ts.Request) error {
	visitor := req.CookieValue(cookieName)
	if len(visitor) != 32 {
		return &ts.Error{Code: ts.CodeForbidden, Message: "Open the studio first"}
	}
	return allow(visitor)
}

func stream(req *ts.Request) *ts.Response {
	if err := mayStream(req); err != nil {
		return failure(err)
	}
	return ts.Proxy(changes).SecretHeader("user-agent", "{{WALL_AGENT}}").IdleTimeoutMs(5000).Transform("transform").Response()
}

//go:wasmexport transform
func transform() int32 {
	return ts.HandleProxyTransform(func(event *ts.ProxyEvent) (*ts.ProxyOutput, error) {
		digest, err := ts.Crypto.Hash("sha256", []byte(event.Data))
		if err != nil {
			return nil, err
		}
		return &ts.ProxyOutput{Events: []ts.ProxyChunk{{Event: "colour", Data: number(int(digest[0] % 16))}}, Done: true}, nil
	})
}

func feed(req *ts.Request) *ts.Response {
	if err := mayStream(req); err != nil {
		return failure(err)
	}
	return ts.Live("render_live").Room("gallery").Watch("areas").Selector("#gallery").Response()
}

func edition(*ts.Request) *ts.Response {
	tile, err := areas.Query().Where(ts.Gt("Expires", now())).Sort("Expires", ts.Desc).First()
	if err != nil {
		return failure(err)
	}
	title := "No recent tiles"
	if tile != nil {
		title = tile.Data.Title
	}
	return ts.HTML(200, ts.EscapeHTML(title)).CachePublic(60, "palette")
}

//go:wasmexport render_live
func live() int32 {
	return ts.HandleLive(func(event *ts.LiveEvent) (*ts.LiveOutput, error) {
		page, err := areas.Query().Where(ts.Gt("Expires", now())).IncludeTotal(true).Limit(1).Run()
		if err != nil {
			return nil, err
		}
		total := len(page.Items)
		if page.Total != nil {
			total = int(*page.Total)
		}
		return ts.NewLiveOutput().Elements("<span>"+number(total)+" recent tiles</span>", "#gallery", "inner").Signals(struct {
			Tiles int `json:"tiles"`
		}{total}), nil
	})
}
