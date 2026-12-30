package page_test

import (
	"html/template"
	"testing"

	"github.com/TerraScale/terrascale/sdk/guest-go/page"
)

func TestTemplateHelpers(t *testing.T) {
	tmpl := template.Must(template.New("t").Parse("<p>{{.Name}}</p>"))
	resp := page.Template(200, tmpl, struct{ Name string }{Name: "<shop>"})
	if resp.Status != 200 || string(resp.Body) != "<p>&lt;shop&gt;</p>" {
		t.Fatalf("template failed: %d %q", resp.Status, resp.Body)
	}
	s, err := page.Render(tmpl, "t", struct{ Name string }{Name: "ok"})
	if err != nil || s != "<p>ok</p>" {
		t.Fatalf("render failed: %v %q", err, s)
	}
}
