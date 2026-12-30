package page

import (
	"bytes"
	"html/template"

	ts "github.com/TerraScale/terrascale/sdk/guest-go"
)

func Template(status int, tmpl *template.Template, data any) *ts.Response {
	if tmpl == nil {
		return ts.JSONError(500, ts.CodeInternal, "nil template")
	}
	var buf bytes.Buffer
	if err := tmpl.Execute(&buf, data); err != nil {
		ts.Log.Error("template render failed", map[string]any{"error": err.Error()})
		return ts.JSONError(500, ts.CodeInternal, "internal error")
	}
	return ts.Bytes(status, "text/html; charset=utf-8", buf.Bytes())
}

func ExecuteTemplate(status int, tmpl *template.Template, name string, data any) *ts.Response {
	if tmpl == nil {
		return ts.JSONError(500, ts.CodeInternal, "nil template")
	}
	var buf bytes.Buffer
	if err := tmpl.ExecuteTemplate(&buf, name, data); err != nil {
		ts.Log.Error("template render failed", map[string]any{"template": name, "error": err.Error()})
		return ts.JSONError(500, ts.CodeInternal, "internal error")
	}
	return ts.Bytes(status, "text/html; charset=utf-8", buf.Bytes())
}

func Render(tmpl *template.Template, name string, data any) (string, error) {
	if tmpl == nil {
		return "", &ts.Error{Code: ts.CodeInternal, Message: "nil template"}
	}
	var buf bytes.Buffer
	var err error
	if name == "" {
		err = tmpl.Execute(&buf, data)
	} else {
		err = tmpl.ExecuteTemplate(&buf, name, data)
	}
	if err != nil {
		return "", err
	}
	return buf.String(), nil
}
