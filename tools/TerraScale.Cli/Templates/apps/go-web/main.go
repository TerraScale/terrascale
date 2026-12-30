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

type WaitlistEntry struct {
	Email string `json:"email"`
	Note  string `json:"note,omitempty"`
}

type FeedbackData struct {
	Title  string `json:"title"`
	Detail string `json:"detail"`
	Status string `json:"status"`
	Votes  int    `json:"votes"`
}

var (
	waitlistCol = ts.CollectionOf[WaitlistEntry]("waitlist")
	feedbackCol = ts.CollectionOf[FeedbackData]("feedback")
	router      = buildRouter()
)

func buildRouter() *ts.Router {
	r := ts.NewRouter()
	r.Use(func(next ts.HandlerFunc) ts.HandlerFunc {
		return func(req *ts.Request) *ts.Response {
			resp := next(req)
			if resp != nil {
				resp.SetHeader("content-security-policy", "default-src 'self'; style-src 'self'; script-src 'self'; img-src 'self' data:; form-action 'self'; frame-ancestors 'none'; base-uri 'none'")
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

	r.Get("/api/stats", func(req *ts.Request) *ts.Response {
		wPage, err := waitlistCol.Query().Limit(1).IncludeTotal(true).Run()
		if err != nil {
			ts.Log.Warn("waitlist stats failed", nil)
			return ts.JSON(503, map[string]string{"error": "database unavailable"})
		}
		fPage, err := feedbackCol.Query().Limit(1).IncludeTotal(true).Run()
		if err != nil {
			ts.Log.Warn("feedback stats failed", nil)
			return ts.JSON(503, map[string]string{"error": "database unavailable"})
		}
		return ts.JSON(200, map[string]any{"waitlist": pageTotal(wPage), "feedback": pageTotal(fPage)})
	})

	r.Post("/waitlist", func(req *ts.Request) *ts.Response {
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
		email := strings.TrimSpace(strings.ToLower(form.Get("email")))
		note := strings.TrimSpace(form.Get("note"))
		if len(email) < 5 || len(email) > 200 || !strings.Contains(email, "@") || !strings.Contains(email[strings.Index(email, "@")+1:], ".") {
			return redirect("/?error=email")
		}
		if len(note) > 240 {
			note = note[:240]
		}
		if _, err := waitlistCol.Insert(WaitlistEntry{Email: email, Note: note}); err != nil {
			ts.Log.Error("waitlist insert failed", nil)
			return redirect("/?error=save")
		}
		ts.Log.Info("waitlist signup recorded", map[string]any{"hasNote": note != ""})
		return redirect("/?joined=1")
	})

	r.Post("/feedback", func(req *ts.Request) *ts.Response {
		if !isSameOrigin(req) {
			return ts.JSON(403, map[string]string{"error": "cross-site request blocked"})
		}
		if len(req.Body) > 16384 {
			return redirect("/?error=invalid")
		}
		form, err := url.ParseQuery(string(req.Body))
		if err != nil {
			return redirect("/?error=invalid")
		}
		title := strings.TrimSpace(form.Get("title"))
		detail := strings.TrimSpace(form.Get("detail"))
		if len(title) < 3 || len(title) > 100 {
			return redirect("/?error=title")
		}
		if len(detail) > 500 {
			detail = detail[:500]
		}
		if _, err := feedbackCol.Insert(FeedbackData{Title: title, Detail: detail, Status: "planned", Votes: 1}); err != nil {
			ts.Log.Error("feedback insert failed", nil)
			return redirect("/?error=save")
		}
		return redirect("/?posted=1")
	})

	r.Post("/feedback/vote", func(req *ts.Request) *ts.Response {
		if !isSameOrigin(req) {
			return ts.JSON(403, map[string]string{"error": "cross-site request blocked"})
		}
		form, err := url.ParseQuery(string(req.Body))
		if err != nil {
			return redirect("/")
		}
		id := strings.TrimSpace(form.Get("id"))
		if id == "" || len(id) > 128 {
			return redirect("/")
		}
		doc, err := feedbackCol.Get(id, nil)
		if err != nil || doc == nil {
			return redirect("/")
		}
		data := doc.Data
		if data.Votes < 1_000_000 {
			data.Votes++
		}
		_, _ = feedbackCol.Update(id, ts.Patch{"votes": data.Votes}, &ts.UpdateOptions{ExpectedUpdatedAt: doc.UpdatedAt})
		return redirect("/")
	})

	r.Get("/", renderHome)

	r.NotFound(func(req *ts.Request) *ts.Response {
		return ts.HTML(404, layout(req, appLabel(req), "<section class=\"card empty\"><h1>Page not found</h1><p class=\"muted\">The route you requested does not exist.</p><a class=\"btn\" href=\"/\">Back home</a></section>"))
	})

	return r
}

func pageTotal[T any](p *ts.Page[T]) int {
	if p == nil {
		return 0
	}
	if p.Total != nil {
		return int(*p.Total)
	}
	return len(p.Items)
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

func renderHome(req *ts.Request) *ts.Response {
	var notice string
	switch {
	case req.QueryParam("joined") == "1":
		notice = "<div class=\"notice ok\" role=\"status\">You are on the early access list.</div>"
	case req.QueryParam("posted") == "1":
		notice = "<div class=\"notice ok\" role=\"status\">Request added to the roadmap.</div>"
	case req.QueryParam("error") == "email":
		notice = "<div class=\"notice err\" role=\"alert\">Enter a valid email address.</div>"
	case req.QueryParam("error") == "title":
		notice = "<div class=\"notice err\" role=\"alert\">Give your request a short title (3 to 100 characters).</div>"
	case req.QueryParam("error") != "":
		notice = "<div class=\"notice err\" role=\"alert\">Could not save your submission. Try again.</div>"
	}

	waitlistCount := 0
	if wPage, err := waitlistCol.Query().Limit(1).IncludeTotal(true).Run(); err == nil {
		waitlistCount = pageTotal(wPage)
	}

	var items []ts.Doc[FeedbackData]
	totalVotes := 0
	if fPage, err := feedbackCol.Query().Limit(50).Run(); err == nil {
		for _, doc := range fPage.Items {
			if doc.Data.Title == "" {
				continue
			}
			if doc.Data.Status == "" {
				doc.Data.Status = "planned"
			}
			totalVotes += doc.Data.Votes
			items = append(items, doc)
		}
	}
	sort.Slice(items, func(i, j int) bool {
		if items[i].Data.Votes != items[j].Data.Votes {
			return items[i].Data.Votes > items[j].Data.Votes
		}
		return items[i].Data.Title < items[j].Data.Title
	})

	var rows strings.Builder
	if len(items) == 0 {
		rows.WriteString("<div class=\"empty\"><p class=\"muted\">No feature requests yet. Be the first to suggest what to build next.</p></div>")
	} else {
		for _, item := range items {
			statusClass := "pill"
			if item.Data.Status == "shipping" {
				statusClass = "pill shipping"
			}
			detail := ""
			if item.Data.Detail != "" {
				detail = "<p class=\"muted\">" + html.EscapeString(item.Data.Detail) + "</p>"
			}
			rows.WriteString(fmt.Sprintf(
				"<article class=\"row\"><form method=\"post\" action=\"/feedback/vote\"><input type=\"hidden\" name=\"id\" value=\"%s\"><button class=\"vote\" type=\"submit\" aria-label=\"Upvote %s\"><span class=\"chev\">&#9650;</span><span>%s</span></button></form><div class=\"row-body\"><div class=\"row-head\"><h3>%s</h3><span class=\"%s\">%s</span></div>%s</div></article>",
				html.EscapeString(item.ID),
				html.EscapeString(item.Data.Title),
				strconv.Itoa(item.Data.Votes),
				html.EscapeString(item.Data.Title),
				statusClass,
				html.EscapeString(item.Data.Status),
				detail,
			))
		}
	}

	label := appLabel(req)
	var b strings.Builder
	b.WriteString(notice)
	b.WriteString("<section class=\"hero\">")
	b.WriteString("<div class=\"hero-copy\"><span class=\"eyebrow\">Early access</span><h1>Ship faster with ")
	b.WriteString(html.EscapeString(label))
	b.WriteString("</h1><p class=\"lead\">Collect waitlist signups and let early customers upvote your roadmap from one small Go WebAssembly app.</p>")
	b.WriteString("<dl class=\"stats\"><div><dt>Waitlist</dt><dd>")
	b.WriteString(strconv.Itoa(waitlistCount))
	b.WriteString("</dd></div><div><dt>Requests</dt><dd>")
	b.WriteString(strconv.Itoa(len(items)))
	b.WriteString("</dd></div><div><dt>Votes</dt><dd>")
	b.WriteString(strconv.Itoa(totalVotes))
	b.WriteString("</dd></div></dl></div>")
	b.WriteString("<form class=\"card form\" method=\"post\" action=\"/waitlist\"><h2>Join the waitlist</h2><label><span>Work email</span><input name=\"email\" type=\"email\" required maxlength=\"200\" autocomplete=\"email\" placeholder=\"you@company.com\"></label><label><span>What are you building? <span class=\"opt\">Optional</span></span><input name=\"note\" type=\"text\" maxlength=\"240\" placeholder=\"Team size or main use case\"></label><button class=\"btn primary\" type=\"submit\">Request invite</button><p class=\"fine\">Stored securely in your project database.</p></form>")
	b.WriteString("</section>")
	b.WriteString("<section class=\"board\"><div class=\"section-head\"><div><h2>Public roadmap</h2><p class=\"muted\">Top-voted requests rise automatically.</p></div><a class=\"link\" href=\"/api/stats\">JSON stats</a></div>")
	b.WriteString("<div class=\"board-grid\"><div class=\"card list\">")
	b.WriteString(rows.String())
	b.WriteString("</div><form class=\"card form\" method=\"post\" action=\"/feedback\"><h2>Suggest a feature</h2><label><span>Title</span><input name=\"title\" type=\"text\" required minlength=\"3\" maxlength=\"100\" placeholder=\"Webhooks for signups\"></label><label><span>Details <span class=\"opt\">Optional</span></span><textarea name=\"detail\" rows=\"3\" maxlength=\"500\" placeholder=\"Why would this help your team?\"></textarea></label><button class=\"btn\" type=\"submit\">Post request</button></form></div></section>")
	return ts.HTML(200, layout(req, label, b.String()))
}

func layout(req *ts.Request, title string, body string) string {
	safe := html.EscapeString(title)
	return "<!doctype html><html lang=\"en\"><head>" + ts.AutoUpdateScript(req) + "<meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width,initial-scale=1\"><meta name=\"color-scheme\" content=\"light dark\"><title>" + safe + "</title><link rel=\"stylesheet\" href=\"/assets/styles.css\"></head><body><header class=\"top\"><div class=\"wrap nav\"><a class=\"brand\" href=\"/\"><span class=\"mark\" aria-hidden=\"true\"></span><span>" + safe + "</span></a><a class=\"link\" href=\"/health\">Health</a></div></header><main class=\"wrap\">" + body + "</main><footer class=\"wrap foot\"><span>Built on TerraScale · Go WebAssembly</span><a class=\"link\" href=\"/api/stats\">API</a></footer></body></html>"
}

//go:wasmexport handle
func handle() int32 {
	return ts.HandleRequest(router)
}

func main() {}
