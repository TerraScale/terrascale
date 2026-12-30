package main

import (
	"fmt"
	"html"
	"net/url"
	"sort"
	"strconv"
	"strings"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

type PulseData struct {
	Author    string `json:"author"`
	Status    string `json:"status"`
	Message   string `json:"message"`
	CreatedAt string `json:"createdAt"`
}

type PulseEntry struct {
	ID   string
	Time string
	Data PulseData
}

var (
	pulsesCol       = ts.CollectionOf[PulseData]("pulses")
	router          = buildRouter()
	allowedStatuses = map[string]string{
		"shipping":  "Shipping",
		"focused":   "Focused",
		"reviewing": "Reviewing",
		"blocked":   "Blocked",
	}
)

func buildRouter() *ts.Router {
	r := ts.NewRouter()
	r.Use(func(next ts.HandlerFunc) ts.HandlerFunc {
		return func(req *ts.Request) *ts.Response {
			resp := next(req)
			if resp != nil && resp.Directive == nil {
				resp.SetHeader("content-security-policy", "default-src 'self'; style-src 'self'; script-src 'self'; connect-src 'self'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; base-uri 'none'")
				resp.SetHeader("x-content-type-options", "nosniff")
				resp.SetHeader("x-frame-options", "DENY")
				resp.SetHeader("referrer-policy", "strict-origin-when-cross-origin")
				resp.SetHeader("permissions-policy", "camera=(), microphone=(), geolocation=()")
			}
			return resp
		}
	})

	r.Get("/health", func(req *ts.Request) *ts.Response {
		return ts.JSON(200, map[string]any{"ok": true, "app": appLabel(req)})
	})

	r.Get("/live", func(req *ts.Request) *ts.Response {
		entries := loadPulses()
		return ts.Live("render_live").
			Watch("pulses").
			Room("pulse").
			Share("public").
			Selector("#feed").
			HTML(renderFeedHTML(entries)).
			Response()
	})

	r.Post("/pulse", func(req *ts.Request) *ts.Response {
		if !isSameOrigin(req) {
			return ts.JSON(403, map[string]string{"error": "cross-site request blocked"})
		}
		if len(req.Body) > 8192 {
			return redirect("/?error=invalid")
		}
		form, err := url.ParseQuery(string(req.Body))
		if err != nil {
			return redirect("/?error=invalid")
		}
		author := strings.TrimSpace(form.Get("author"))
		status := strings.TrimSpace(strings.ToLower(form.Get("status")))
		message := strings.TrimSpace(form.Get("message"))
		if len(author) < 1 || len(author) > 40 {
			return redirect("/?error=author")
		}
		if _, ok := allowedStatuses[status]; !ok {
			status = "focused"
		}
		if len(message) < 2 || len(message) > 220 {
			return redirect("/?error=message")
		}
		doc, err := pulsesCol.Insert(PulseData{
			Author:    author,
			Status:    status,
			Message:   message,
			CreatedAt: req.Time,
		})
		if err != nil {
			ts.Log.Error("pulse insert failed", nil)
			return redirect("/?error=save")
		}
		_, _ = ts.Realtime.Publish("pulse", "update", map[string]string{"id": doc.ID, "status": status})
		if strings.Contains(strings.ToLower(req.HeaderGet("accept")), "application/json") {
			return ts.JSON(201, map[string]string{"id": doc.ID, "status": status})
		}
		return redirect("/")
	})

	r.Get("/api/pulses", func(req *ts.Request) *ts.Response {
		return ts.JSON(200, map[string]any{"items": loadPulses()})
	})

	r.Get("/", renderHome)

	r.NotFound(func(req *ts.Request) *ts.Response {
		return ts.HTML(404, layout(req, appLabel(req), "<section class=\"card empty\"><h1>Not found</h1><a class=\"btn\" href=\"/\">Back to board</a></section>"))
	})

	return r
}

func appLabel(req *ts.Request) string {
	if req != nil && req.App != "" {
		return req.App
	}
	return "{{APP_NAME}}"
}

func isSameOrigin(req *ts.Request) bool {
	if sfs := req.HeaderGet("sec-fetch-site"); sfs != "" && !strings.EqualFold(sfs, "same-origin") && !strings.EqualFold(sfs, "none") {
		return false
	}
	origin := req.HeaderGet("origin")
	if origin == "" {
		return true
	}
	parsed, err := url.Parse(origin)
	if err != nil || parsed.Host == "" {
		return false
	}
	return strings.EqualFold(parsed.Host, req.Host)
}

func redirect(location string) *ts.Response {
	return ts.NewResponse(303).SetHeader("location", location).SetHeader("cache-control", "no-store")
}

func loadPulses() []PulseEntry {
	page, err := pulsesCol.Query().Limit(40).Run()
	if err != nil || page == nil {
		return nil
	}
	entries := make([]PulseEntry, 0, len(page.Items))
	for _, doc := range page.Items {
		if doc.Data.Message == "" {
			continue
		}
		data := doc.Data
		if _, ok := allowedStatuses[data.Status]; !ok {
			data.Status = "focused"
		}
		tsVal := data.CreatedAt
		if tsVal == "" {
			tsVal = doc.CreatedAt
		}
		entries = append(entries, PulseEntry{ID: doc.ID, Time: tsVal, Data: data})
	}
	sort.Slice(entries, func(i, j int) bool {
		return entries[i].Time > entries[j].Time
	})
	return entries
}

func renderFeedHTML(entries []PulseEntry) string {
	counts := map[string]int{"shipping": 0, "focused": 0, "reviewing": 0, "blocked": 0}
	for _, entry := range entries {
		counts[entry.Data.Status]++
	}
	var b strings.Builder
	b.WriteString("<div id=\"feed\">")
	b.WriteString("<div class=\"meters\">")
	b.WriteString(meter("Shipping", counts["shipping"], "shipping"))
	b.WriteString(meter("Focused", counts["focused"], "focused"))
	b.WriteString(meter("Reviewing", counts["reviewing"], "reviewing"))
	b.WriteString(meter("Blocked", counts["blocked"], "blocked"))
	b.WriteString("</div>")
	b.WriteString("<div class=\"card stream\">")
	if len(entries) == 0 {
		b.WriteString("<div class=\"empty\"><p class=\"muted\">No check-ins yet. Share what you are working on to start the live stream.</p></div>")
	} else {
		for _, e := range entries {
			label := allowedStatuses[e.Data.Status]
			b.WriteString(fmt.Sprintf(
				"<article class=\"pulse-row\"><div class=\"pulse-meta\"><strong>%s</strong><span class=\"badge %s\">%s</span><time>%s</time></div><p>%s</p></article>",
				html.EscapeString(e.Data.Author),
				html.EscapeString(e.Data.Status),
				html.EscapeString(label),
				html.EscapeString(shortTime(e.Time)),
				html.EscapeString(e.Data.Message),
			))
		}
	}
	b.WriteString("</div></div>")
	return b.String()
}

func meter(label string, count int, key string) string {
	return fmt.Sprintf(
		"<div class=\"meter\"><span class=\"dot %s\" aria-hidden=\"true\"></span><span class=\"meter-label\">%s</span><strong>%s</strong></div>",
		html.EscapeString(key),
		html.EscapeString(label),
		strconv.Itoa(count),
	)
}

func shortTime(iso string) string {
	if len(iso) >= 16 && strings.Contains(iso, "T") {
		return iso[11:16] + " UTC"
	}
	return "just now"
}

func renderHome(req *ts.Request) *ts.Response {
	notice := ""
	if code := req.QueryParam("error"); code != "" {
		msg := "Could not post your update. Try again."
		if code == "author" {
			msg = "Enter your name (1 to 40 characters)."
		} else if code == "message" {
			msg = "Enter a short update (2 to 220 characters)."
		}
		notice = "<div class=\"notice err\" role=\"alert\">" + html.EscapeString(msg) + "</div>"
	}
	label := appLabel(req)
	entries := loadPulses()
	var b strings.Builder
	b.WriteString(notice)
	b.WriteString("<section class=\"intro\"><div><h1>Team pulse</h1><p class=\"lead\">Live check-ins streamed directly from ")
	b.WriteString(html.EscapeString(label))
	b.WriteString(" over TerraScale realtime rooms.</p></div><div class=\"live-pill\" id=\"live-state\" data-state=\"connecting\"><span class=\"pulse-dot\" aria-hidden=\"true\"></span><span>Live updates</span></div></section>")
	b.WriteString("<section class=\"grid\"><form class=\"card form\" id=\"pulse-form\" method=\"post\" action=\"/pulse\"><h2>Post a check-in</h2><label>Name<input name=\"author\" type=\"text\" required maxlength=\"40\" placeholder=\"Maya\"></label><label>Status<select name=\"status\"><option value=\"shipping\">Shipping</option><option value=\"focused\">Focused</option><option value=\"reviewing\">Reviewing</option><option value=\"blocked\">Blocked</option></select></label><label>Update<textarea name=\"message\" rows=\"3\" required minlength=\"2\" maxlength=\"220\" placeholder=\"Finishing the billing webhook retry test.\"></textarea></label><button class=\"btn primary\" type=\"submit\">Share live</button></form>")
	b.WriteString(renderFeedHTML(entries))
	b.WriteString("</section>")
	return ts.HTML(200, layout(req, label, b.String()))
}

func layout(req *ts.Request, title string, body string) string {
	safe := html.EscapeString(title)
	return "<!doctype html><html lang=\"en\"><head>" + ts.AutoUpdateScript(req) + "<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><meta name=\"color-scheme\" content=\"light dark\"><title>" + safe + " · Live Pulse</title><link rel=\"stylesheet\" href=\"/assets/styles.css\"></head><body><header class=\"top\"><div class=\"wrap nav\"><a class=\"brand\" href=\"/\"><span class=\"mark\" aria-hidden=\"true\"></span><span>" + safe + "</span></a><a class=\"link\" href=\"/api/pulses\">JSON feed</a></div></header><main class=\"wrap\">" + body + "</main><footer class=\"wrap foot\"><span>Built on TerraScale · Go Live Directive</span><a class=\"link\" href=\"/health\">Health</a></footer><script src=\"/assets/app.js\" defer></script></body></html>"
}

//go:wasmexport handle
func handle() int32 {
	return ts.HandleRequest(router)
}

//go:wasmexport render_live
func renderLive() int32 {
	return ts.HandleLive(func(ev *ts.LiveEvent) (*ts.LiveOutput, error) {
		return ts.NewLiveOutput().Elements(renderFeedHTML(loadPulses()), "#feed", "outer"), nil
	})
}

func main() {}
