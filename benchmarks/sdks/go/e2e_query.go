package main

import (
	"fmt"
	"slices"
	"strings"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

type filterCase struct {
	name   string
	build  func(*ts.QueryBuilder[Item]) *ts.QueryBuilder[Item]
	expect func(Item) bool
}

func filterSeed(i int) Item {
	parity := "odd"
	if i%2 == 0 {
		parity = "Even"
	}
	item := Item{Title: fmt.Sprintf("filter %d %s", i, parity), Category: "filters", Score: int64(i)}
	if i%3 != 0 {
		item.Active = boolp(i%2 == 0)
	}
	if i%4 != 0 {
		item.Views = i64(int64(i * 10))
	}
	return item
}

func (s *e2eSuite) fluentFilters() string {
	seeded := make([]Item, 0, 40)
	for i := 0; i < 40; i++ {
		item := filterSeed(i)
		seeded = append(seeded, item)
		must(s.items.Insert(bg, item))("seed %d", i)
	}
	in := func(v int64, set ...int64) bool { return slices.Contains(set, v) }
	cases := []filterCase{
		{"WhereEq", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereEq("score", 7) }, func(x Item) bool { return x.Score == 7 }},
		{"WhereNeq", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereNeq("score", 7) }, func(x Item) bool { return x.Score != 7 }},
		{"WhereGt", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereGt("score", 30) }, func(x Item) bool { return x.Score > 30 }},
		{"WhereGte", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereGte("score", 30) }, func(x Item) bool { return x.Score >= 30 }},
		{"WhereLt", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereLt("score", 5) }, func(x Item) bool { return x.Score < 5 }},
		{"WhereLte", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereLte("score", 5) }, func(x Item) bool { return x.Score <= 5 }},
		{"WhereIn", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereIn("score", 1, 2, 3, 39) }, func(x Item) bool { return in(x.Score, 1, 2, 3, 39) }},
		{"WhereNotIn", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereNotIn("score", 1, 2, 3) }, func(x Item) bool { return !in(x.Score, 1, 2, 3) }},
		{"WhereContains", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereContains("title", "Even") }, func(x Item) bool { return strings.Contains(x.Title, "Even") }},
		{"WhereIContains", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereIContains("title", "even") }, func(x Item) bool { return strings.Contains(strings.ToLower(x.Title), "even") }},
		{"WhereStartsWith", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereStartsWith("title", "filter 1") }, func(x Item) bool { return strings.HasPrefix(x.Title, "filter 1") }},
		{"WhereIsNull", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereIsNull("views") }, func(x Item) bool { return x.Views == nil }},
		{"WhereIsNotNull", func(q *ts.QueryBuilder[Item]) *ts.QueryBuilder[Item] { return q.WhereIsNotNull("active") }, func(x Item) bool { return x.Active != nil }},
	}
	for _, c := range cases {
		var expected []string
		for _, x := range seeded {
			if c.expect(x) {
				expected = append(expected, x.Title)
			}
		}
		slices.Sort(expected)
		page := must(c.build(s.items.Query().WhereEq("category", "filters")).Limit(100).Run(bg))("%s", c.name)
		actual := make([]string, 0, len(page.Items))
		for _, d := range page.Items {
			actual = append(actual, d.Data.Title)
		}
		slices.Sort(actual)
		check(slices.Equal(expected, actual), "%s: expected %d rows, got %d", c.name, len(expected), len(actual))
	}
	return fmt.Sprintf("%d operators verified", len(cases))
}

func (s *e2eSuite) first() string {
	first := must(s.items.Query().WhereEq("category", "filters").Sort("score", ts.Desc).First(bg))("first")
	check(first != nil, "First found nothing")
	check(strings.HasPrefix(first.Data.Title, "filter 39"), "First returned %s", first.Data.Title)
	none := must(s.items.Query().WhereEq("category", "no-such-category").First(bg))("first none")
	check(none == nil, "First on empty filter did not yield nil")
	return first.Data.Title
}

func (s *e2eSuite) seedStream() {
	tx := s.db.BeginTransaction()
	for i := 0; i < 120; i++ {
		tx.Create(e2eCollection, Item{Title: fmt.Sprintf("stream %03d", i), Category: "stream", Score: int64(i)}, nil)
	}
	committed := must(tx.Commit(bg))("seed stream")
	check(len(committed.Results) == 120, "seeded %d stream docs", len(committed.Results))
}

func (s *e2eSuite) streamQuery() *ts.QueryBuilder[Item] {
	return s.items.Query().WhereEq("category", "stream").Sort("score", ts.Asc).Limit(25).IncludeTotal(false)
}

func (s *e2eSuite) streamPages() string {
	s.seedStream()
	ids := map[string]bool{}
	pages := 0
	lastScore := int64(-1)
	for page, err := range s.streamQuery().StreamPages(bg) {
		p := must(page, err)("page %d", pages)
		pages++
		for _, doc := range p.Items {
			check(!ids[doc.ID], "duplicate %s across pages", doc.ID)
			ids[doc.ID] = true
			check(doc.Data.Score > lastScore, "cursor pages out of order")
			lastScore = doc.Data.Score
		}
	}
	check(len(ids) == 120, "streamed %d docs, expected 120", len(ids))
	check(pages == 5, "expected 5 pages, got %d", pages)
	return fmt.Sprintf("%d docs in %d pages", len(ids), pages)
}

func (s *e2eSuite) streamItems() string {
	ids := map[string]bool{}
	lastScore := int64(-1)
	for doc, err := range s.streamQuery().StreamItems(bg) {
		d := must(doc, err)("item %d", len(ids))
		check(!ids[d.ID], "duplicate %s", d.ID)
		ids[d.ID] = true
		check(d.Data.Score > lastScore, "items out of order")
		lastScore = d.Data.Score
	}
	check(len(ids) == 120, "streamed %d items, expected 120", len(ids))
	return fmt.Sprintf("%d items, last score %d", len(ids), lastScore)
}

func (s *e2eSuite) countAggregateSearch() string {
	count := must(s.items.Count(bg, filterPtr(ts.Eq("category", "stream"))))("count")
	check(count == 120, "count %d", count)
	agg := must(s.items.Aggregate(bg, ts.AggregateRequest{
		Where:   filterPtr(ts.Eq("category", "stream")),
		Metrics: []ts.AggregateMetric{ts.Metric("n", ts.AggCount, ""), ts.Metric("total", ts.AggSum, "score")},
	}))("aggregate")
	check(len(agg.Rows) == 1, "aggregate returned %d rows", len(agg.Rows))
	n, _ := numOf(agg.Rows[0]["n"])
	total, _ := numOf(agg.Rows[0]["total"])
	check(n == 120 && total == 7140, "aggregate n=%v total=%v", agg.Rows[0]["n"], agg.Rows[0]["total"])
	hits := must(s.items.Search(bg, "stream", &ts.SearchOptions{Limit: ts.Int(10)}))("search")
	allStream := true
	for _, h := range hits.Items {
		allStream = allStream && strings.HasPrefix(h.Data.Title, "stream")
	}
	check(len(hits.Items) == 10 && allStream, "BM25 search returned unexpected rows (%d)", len(hits.Items))
	return fmt.Sprintf("count %d, sum %v, %d search hits", count, total, len(hits.Items))
}

func (s *e2eSuite) projection() string {
	summaries := ts.CollectionOf[ItemSummary](s.db, e2eCollection)
	page := must(summaries.Query().WhereEq("category", "stream").Select("title", "score").Sort("score", ts.Desc).Limit(3).Run(bg))("projection")
	check(len(page.Items) == 3 && page.Items[0].Data == ItemSummary{Title: "stream 119", Score: 119}, "projection mismatch: %+v", page.Items)
	return fmt.Sprintf("%+v", page.Items[0].Data)
}
