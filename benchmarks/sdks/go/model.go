package main

import (
	"encoding/json"
	"fmt"
	"strconv"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type Item struct {
	Title    string   `json:"title"`
	Category string   `json:"category"`
	Score    int64    `json:"score"`
	Active   *bool    `json:"active,omitempty"`
	Views    *int64   `json:"views,omitempty"`
	Tags     []string `json:"tags,omitempty"`
}

type ItemSummary struct {
	Title string `json:"title"`
	Score int64  `json:"score"`
}

var words = []string{"alpha", "bravo", "charlie", "delta", "echo"}

func i64(v int64) *int64 {
	return &v
}

func itemData(n, categories int, category string) Item {
	if category == "" {
		category = "cat-" + strconv.Itoa(n%categories)
	}
	active := n%2 == 0
	return Item{
		Title:    fmt.Sprintf("Item %d %s benchmark document", n, words[n%5]),
		Category: category,
		Score:    int64(n % 100),
		Active:   &active,
		Views:    i64(int64((n * 7) % 1000)),
		Tags:     []string{"t" + strconv.Itoa(n%5), "t" + strconv.Itoa(n%3)},
	}
}

func itemsDef(name string) ts.CollectionDef {
	return ts.DefineCollection(name, ts.ModeSchema).
		Field("title", ts.Text().Required().MaxLength(200).Searchable()).
		Field("category", ts.Text().Required()).
		Field("score", ts.Whole().Required().Min(0)).
		Field("active", ts.BoolField()).
		Field("views", ts.Whole().Min(0)).
		Field("tags", ts.JSONField()).
		Index(ts.IndexSpec{Name: "by_category", Fields: []string{"category"}, Unique: ts.Bool(false)}).
		Index(ts.IndexSpec{Name: "by_score", Fields: []string{"score"}, Unique: ts.Bool(false)})
}

func numOf(v any) (float64, bool) {
	switch x := v.(type) {
	case float64:
		return x, true
	case int64:
		return float64(x), true
	case int:
		return float64(x), true
	case json.Number:
		f, err := x.Float64()
		return f, err == nil
	}
	return 0, false
}

func strOf(v any) string {
	s, _ := v.(string)
	return s
}

func errCode(err error) string {
	if err == nil {
		return ""
	}
	if code := ts.ErrorCode(err); code != "" {
		return code
	}
	return err.Error()
}

func itoa(n int) string {
	return strconv.Itoa(n)
}

func filterPtr(n ts.FilterNode) *ts.FilterNode {
	return &n
}
