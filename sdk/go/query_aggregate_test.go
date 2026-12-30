package terrascale

import (
	"context"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"slices"
	"strings"
	"testing"
	"time"
)

func newTestCollection(t *testing.T, handler http.HandlerFunc) *Collection[Document] {
	t.Helper()
	srv := httptest.NewServer(handler)
	t.Cleanup(srv.Close)
	client, err := NewClient(ClientOptions{URL: srv.URL, APIKey: "k"})
	if err != nil {
		t.Fatal(err)
	}
	return client.DB("d").Collection("c")
}

func TestCanonicalQueryDefaultElision(t *testing.T) {
	q, ok, err := buildCanonicalQueryParams(&QueryRequest{
		Limit:        Int(50),
		Offset:       Int(0),
		IncludeTotal: Bool(true),
	})
	if err != nil || !ok {
		t.Fatalf("unexpected error=%v ok=%v", err, ok)
	}
	if !q.empty() {
		t.Fatalf("expected defaults elided, got pairs=%v", q.pairs)
	}

	q2, ok, err := buildCanonicalQueryParams(&QueryRequest{
		Limit:        Int(25),
		Offset:       Int(10),
		IncludeTotal: Bool(false),
	})
	if err != nil || !ok {
		t.Fatalf("unexpected error=%v ok=%v", err, ok)
	}
	wantQuery := []string{"includeTotal", "false", "limit", "25", "offset", "10"}
	if !slices.Equal(q2.pairs, wantQuery) {
		t.Fatalf("got %v, want %v", q2.pairs, wantQuery)
	}

	sq, ok, err := buildCanonicalSearchParams("hello", &SearchOptions{
		Limit:        Int(20),
		Offset:       Int(0),
		IncludeTotal: Bool(true),
	}, false)
	if err != nil || !ok {
		t.Fatalf("unexpected error=%v ok=%v", err, ok)
	}
	wantSearchDefault := []string{"q", "hello"}
	if !slices.Equal(sq.pairs, wantSearchDefault) {
		t.Fatalf("got %v, want %v", sq.pairs, wantSearchDefault)
	}

	sq2, ok, err := buildCanonicalSearchParams("hello", &SearchOptions{
		Limit:        Int(5),
		Offset:       Int(2),
		IncludeTotal: Bool(false),
	}, false)
	if err != nil || !ok {
		t.Fatalf("unexpected error=%v ok=%v", err, ok)
	}
	wantSearch := []string{"includeTotal", "false", "limit", "5", "offset", "2", "q", "hello"}
	if !slices.Equal(sq2.pairs, wantSearch) {
		t.Fatalf("got %v, want %v", sq2.pairs, wantSearch)
	}
}

func TestCanonicalFilterArgsAndEmptyJSONNumber(t *testing.T) {
	node := FilterNode{
		Op:     OpEq,
		Args:   []Expr{ExprAdd(ExprField("a"), ExprTypedValue(1, ExprWhole)), ExprValue("x")},
		Field:  "z",
		Fields: []string{"f"},
		Value:  1,
	}
	got, err := appendCanonicalFilter(nil, &node)
	if err != nil {
		t.Fatal(err)
	}
	want := `{"args":[{"args":[{"field":"a"},{"type":"Whole","value":1}],"op":"Add"},{"value":"x"}],"field":"z","fields":["f"],"op":"Eq","value":1}`
	if string(got) != want {
		t.Fatalf("got %s, want %s", got, want)
	}

	bad := Eq("n", json.Number(""))
	if _, err := appendCanonicalFilter(nil, &bad); err == nil {
		t.Fatal("expected error for empty json.Number")
	}
}

func TestFilterFromMapArgsAndOpValidation(t *testing.T) {
	node, err := FilterFromMap(map[string]any{
		"op": "eq",
		"args": []any{
			map[string]any{"field": "price"},
			map[string]any{"value": json.Number("9007199254740993")},
		},
	})
	if err != nil {
		t.Fatal(err)
	}
	if node.Op != OpEq || len(node.Args) != 2 {
		t.Fatalf("unexpected node: %+v", node)
	}
	if got, ok := node.Args[1].Value.(json.Number); !ok || string(got) != "9007199254740993" {
		t.Fatalf("expected exact json.Number, got %#v", node.Args[1].Value)
	}

	invalidMap := map[string]any{"op": "BogusOp", "field": "x"}
	if isCanonicalMap(invalidMap) {
		t.Fatal("expected invalid op to fail isCanonicalMap")
	}
	if _, err := canonicalFromMap(invalidMap); err == nil {
		t.Fatal("expected canonicalFromMap to reject invalid op")
	}
}

func TestDeepCloneAndImmutability(t *testing.T) {
	fields := []string{"a", "b"}
	src := InGroups(fields, [][]any{{"x", 1}})
	fields[0] = "mutated"
	if src.Fields[0] != "a" {
		t.Fatalf("expected InGroups to clone fields, got %v", src.Fields)
	}
	cloned := cloneFilter(&src)
	cloned.Fields[0] = "changed"
	if src.Fields[0] != "a" {
		t.Fatalf("expected cloneFilter to clone fields, got %v", src.Fields)
	}

	child := Eq("tags", []any{"go"})
	notNode := Not(child)
	child.Value.([]any)[0] = "rust"
	if notNode.Children[0].Value.([]any)[0] != "go" {
		t.Fatal("Not did not deep clone child")
	}

	relInner := Eq("tags", []any{"db"})
	relNode := Relation("items", &relInner)
	relInner.Value.([]any)[0] = "cache"
	if relNode.RelationFilter.Value.([]any)[0] != "db" {
		t.Fatal("Relation did not deep clone filter")
	}

	expr := ExprAdd(ExprField("a"), ExprValue(1))
	q1 := NewQueryBuilder[Document](nil).SortExprAsc(expr)
	expr.Args[0].Field = "b"
	r1 := q1.ToRequest()
	r1.Sort[0].Expr.Args[0].Field = "c"
	r2 := q1.ToRequest()
	if r2.Sort[0].Expr.Args[0].Field != "a" {
		t.Fatalf("sortLink.slice did not deep clone Expr, got %q", r2.Sort[0].Expr.Args[0].Field)
	}

	incExpr := ExprField("score")
	inc := IncludeSpec{Relation: "r", Sort: []SortSpec{{Expr: &incExpr, Direction: Desc}}}
	incCopy := cloneInclude(&inc, false)
	incCopy.Sort[0].Expr.Field = "other"
	if inc.Sort[0].Expr.Field != "score" {
		t.Fatal("cloneInclude did not deep clone SortSpec.Expr")
	}
}

func TestParseSortEmptyField(t *testing.T) {
	for _, in := range []string{"", "   ", "-", "+", " - ", "\u00a0-\u00a0"} {
		got := ParseSort(in)
		if got.Field != "" || got.Direction != "" {
			t.Fatalf("ParseSort(%q) = %+v, want zero SortSpec", in, got)
		}
	}
	if got := ParseSort("-createdAt"); got.Field != "createdAt" || got.Direction != Desc {
		t.Fatalf("unexpected ParseSort(-createdAt): %+v", got)
	}
	if got := ParseSort("+name"); got.Field != "name" || got.Direction != Asc {
		t.Fatalf("unexpected ParseSort(+name): %+v", got)
	}
}

func TestPrecisionAndAggregateRequestUnmarshal(t *testing.T) {
	rawFilter := `{"op":"Eq","field":"big","value":9007199254740993}`
	var fn FilterNode
	if err := json.Unmarshal([]byte(rawFilter), &fn); err != nil {
		t.Fatal(err)
	}
	if n, ok := fn.Value.(json.Number); !ok || string(n) != "9007199254740993" {
		t.Fatalf("FilterNode lost precision: %#v", fn.Value)
	}

	rawExpr := `{"value":9007199254740995}`
	var ex Expr
	if err := json.Unmarshal([]byte(rawExpr), &ex); err != nil {
		t.Fatal(err)
	}
	if n, ok := ex.Value.(json.Number); !ok || string(n) != "9007199254740995" {
		t.Fatalf("Expr lost precision: %#v", ex.Value)
	}

	if _, err := json.Marshal(Expr{}); err == nil {
		t.Fatal("expected zero Expr to fail MarshalJSON")
	}

	rawAgg := `{"groupBy":["region",{"as":"day","expr":{"op":"DateTrunc","args":[{"field":"ts"},{"value":"day"}]}},"status"],"metrics":[{"as":"total","function":"Count"}],"where":{"op":"Gt","field":"id","value":9007199254740997}}`
	var agg AggregateRequest
	if err := json.Unmarshal([]byte(rawAgg), &agg); err != nil {
		t.Fatal(err)
	}
	if !slices.Equal(agg.GroupBy, []string{"region"}) || len(agg.Groups) != 2 || agg.Groups[0].As != "day" || agg.Groups[1].Field != "status" {
		t.Fatalf("unexpected aggregate groups: groupBy=%v groups=%+v", agg.GroupBy, agg.Groups)
	}
	if n, ok := agg.Where.Value.(json.Number); !ok || string(n) != "9007199254740997" {
		t.Fatalf("AggregateRequest where lost precision: %#v", agg.Where.Value)
	}
	roundTrip, err := json.Marshal(agg)
	if err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(string(roundTrip), `"groupBy":["region",{"as":"day"`) {
		t.Fatalf("round-trip lost order: %s", roundTrip)
	}
}

func TestInGroupsTimeNormalizationAndValidation(t *testing.T) {
	ts := time.Date(2026, 3, 1, 12, 0, 0, 0, time.UTC)
	node := InGroups([]string{"at", "ptrs", "meta"}, [][]any{
		{ts, []*time.Time{&ts, nil}, map[string]time.Time{"k": ts}},
	})
	row := node.Value.([]any)[0].([]any)
	wantTime := FormatTime(ts)
	if row[0] != wantTime {
		t.Fatalf("got %#v, want %q", row[0], wantTime)
	}
	ptrs := row[1].([]any)
	if ptrs[0] != wantTime || ptrs[1] != nil {
		t.Fatalf("unexpected []*time.Time normalization: %#v", ptrs)
	}
	meta := row[2].(map[string]any)
	if meta["k"] != wantTime {
		t.Fatalf("unexpected map[string]time.Time normalization: %#v", meta)
	}

	checkValidation := func(name string, fn func() FilterNode) {
		t.Run(name, func(t *testing.T) {
			node := fn()
			if sdkErr, ok := AsSdkError(node.Validate()); !ok || sdkErr.Code != CodeValidationError {
				t.Fatalf("expected CodeValidationError from Validate(), got %v", node.Validate())
			}
			cloned := cloneFilter(&node)
			if sdkErr, ok := AsSdkError(cloned.Validate()); !ok || sdkErr.Code != CodeValidationError {
				t.Fatalf("expected CodeValidationError from cloned Validate(), got %v", cloned.Validate())
			}
			for _, candidate := range []struct {
				label string
				node  FilterNode
			}{
				{"node", node},
				{"and", And(node)},
				{"relation", Relation("r", &node)},
			} {
				_, err := json.Marshal(candidate.node)
				if sdkErr, ok := AsSdkError(err); !ok || sdkErr.Code != CodeValidationError {
					t.Fatalf("expected CodeValidationError from json.Marshal(%s), got %v", candidate.label, err)
				}
			}
		})
	}
	checkValidation("empty fields", func() FilterNode { return InGroups(nil, [][]any{}) })
	checkValidation("blank field", func() FilterNode { return InGroups([]string{"  "}, [][]any{{"a"}}) })
	checkValidation("arity mismatch", func() FilterNode { return NotInGroups([]string{"a", "b"}, [][]any{{"x"}}) })
}

func TestExprValidationAndHelpers(t *testing.T) {
	tooFew := ExprAdd(ExprField("a"))
	if err := tooFew.Validate(); err == nil {
		t.Fatal("expected Add with 1 arg to fail")
	}
	args33 := make([]Expr, 33)
	for i := range args33 {
		args33[i] = ExprValue(i)
	}
	if err := ExprConcat(args33...).Validate(); err == nil {
		t.Fatal("expected Concat with 33 args to fail")
	}
	if err := ExprRound(ExprField("x"), -1).Validate(); err == nil {
		t.Fatal("expected Round -1 to fail")
	}
	if err := ExprRound(ExprField("x"), 16).Validate(); err == nil {
		t.Fatal("expected Round 16 to fail")
	}
	if err := ExprYear(ExprField("ts"), "  ").Validate(); err == nil {
		t.Fatal("expected blank timezone to fail")
	}
	badTrunc := ExprDateTrunc(ExprField("ts"), string(DateStepSecond))
	if err := badTrunc.Validate(); err == nil {
		t.Fatal("expected DateTrunc second to fail")
	}
	if _, err := json.Marshal(badTrunc); err == nil {
		t.Fatal("expected MarshalJSON to reject DateTrunc second")
	}

	good := ExprDateTrunc(ExprField("ts"), string(DateTruncDay), "UTC")
	if err := good.Validate(); err != nil {
		t.Fatalf("unexpected error: %v", err)
	}
	if IsJSONNullExpr(ExprField("a")).Args[1].Value != string(JSONTypeNull) {
		t.Fatal("unexpected IsJSONNullExpr value")
	}
	if IsMissingExpr(ExprField("a")).Args[1].Value != "missing" {
		t.Fatal("unexpected IsMissingExpr value")
	}
	if IsEmptyExpr(ExprField("a")).Op != OpIsEmpty {
		t.Fatal("unexpected IsEmptyExpr op")
	}
}

func TestQueryBuilderErgonomics(t *testing.T) {
	base := NewQueryBuilder[Document](nil)
	q := QueryWhereIn(base, "status", []string{"open", "pending"})
	q = QueryWhereNotIn(q, "tag", []string{"archived"}).
		WhereInGroups([]string{"a", "b"}, [][]any{{1, 2}}).
		WhereNotInGroups([]string{"c"}, [][]any{{3}}).
		WhereIsJSONNull("x").
		WhereIsMissing("y").
		WhereBetweenExpr(ExprField("score"), ExprValue(1), ExprValue(10)).
		WhereIsEmptyExpr(ExprField("notes")).
		SortAsc("a").
		SortDesc("b").
		SortExprAsc(ExprField("c")).
		SortExprDesc(ExprField("d")).
		IncludeRelation("author", "tags").
		WithInclude("comments", func(ib *IncludeBuilder) *IncludeBuilder {
			return ib.As("recentComments").WhereEq("ok", true).SortDesc("at").Limit(5).
				Include("replies", func(rb *IncludeBuilder) *IncludeBuilder {
					return rb.SortAsc("id").Limit(2)
				})
		})

	req := q.ToRequest()
	if len(base.ToRequest().Include) != 0 || base.ToRequest().Where != nil {
		t.Fatal("base QueryBuilder mutated")
	}
	if len(req.Sort) != 4 || req.Sort[0].Direction != Asc || req.Sort[1].Direction != Desc || req.Sort[2].Expr == nil || req.Sort[3].Direction != Desc {
		t.Fatalf("unexpected sorts: %+v", req.Sort)
	}
	if len(req.Include) != 3 || req.Include[2].As != "recentComments" || len(req.Include[2].Include) != 1 {
		t.Fatalf("unexpected includes: %+v", req.Include)
	}
}

func TestAggregateBuilderAndStreaming(t *testing.T) {
	calls := 0
	var bodies []string
	col := newTestCollection(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		bodies = append(bodies, string(raw))
		calls++
		w.Header().Set("Content-Type", "application/json")
		if calls == 1 {
			_, _ = w.Write([]byte(`{"rows":[{"region":"us","n":"2"}],"numbers":"Text","plan":{"access":"scan","covering":false,"sorted":false,"summary":"ok"},"nextCursor":"c1"}`))
			return
		}
		_, _ = w.Write([]byte(`{"rows":[{"region":"eu","n":"3"}],"numbers":"Text","plan":{"access":"scan","covering":false,"sorted":false,"summary":"ok"}}`))
	})

	base := col.AggregateQuery().
		WhereEq("active", true).
		GroupBy("region").
		GroupByExpr("day", ExprDateTrunc(ExprField("ts"), string(DateTruncDay))).
		Count("n").
		Sum("total", "amount").
		Having(Gt("n", 0)).
		SortDesc("n").
		Limit(2).
		Explain().
		WholeNumbersAsText()
	fork := base.Cursor("x")
	if base.ToRequest().Cursor != "" || fork.ToRequest().Cursor != "x" {
		t.Fatal("AggregateBuilder is not immutable")
	}

	var rows []map[string]any
	for row, err := range base.StreamRows(context.Background()) {
		if err != nil {
			t.Fatal(err)
		}
		rows = append(rows, row)
	}
	if len(rows) != 2 || rows[0]["region"] != "us" || rows[1]["region"] != "eu" {
		t.Fatalf("unexpected rows: %+v", rows)
	}
	if !strings.Contains(bodies[0], `"groupBy":["region",{"as":"day"`) || !strings.Contains(bodies[1], `"cursor":"c1"`) {
		t.Fatalf("unexpected bodies: %v", bodies)
	}

	if _, err := col.AggregateQuery().Limit(AggregateMaxLimit + 1).Run(context.Background()); err == nil {
		t.Fatal("expected error for limit > AggregateMaxLimit")
	}
}

func TestSearchBuilderAndIncludeBuilder(t *testing.T) {
	var paths []string
	col := newTestCollection(t, func(w http.ResponseWriter, r *http.Request) {
		paths = append(paths, r.Method+" "+r.URL.RequestURI())
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"items":[{"id":"1","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"t":"hi"}}],"total":1,"limit":1,"offset":0}`))
	})

	sb := col.SearchQuery("terra").
		WhereEq("status", "published").
		Select("title").
		Limit(20).
		Offset(0).
		IncludeTotal(true)
	doc, err := sb.First(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if doc == nil || doc.ID != "1" {
		t.Fatalf("unexpected first doc: %+v", doc)
	}
	if sb.ToRequest().Limit == nil || *sb.ToRequest().Limit != 20 {
		t.Fatal("First mutated SearchBuilder")
	}
	if !strings.Contains(paths[0], "includeTotal=false") || !strings.Contains(paths[0], "limit=1") {
		t.Fatalf("unexpected search path: %s", paths[0])
	}

	_, err = sb.WithInclude("author", func(ib *IncludeBuilder) *IncludeBuilder {
		return ib.As("writer").Limit(1)
	}).Run(context.Background())
	if err != nil {
		t.Fatal(err)
	}
	if !strings.HasPrefix(paths[1], "POST ") {
		t.Fatalf("expected POST fallback for configured include, got %s", paths[1])
	}
}

func TestVectorSearchValidationAndCloning(t *testing.T) {
	var gotBody string
	col := newTestCollection(t, func(w http.ResponseWriter, r *http.Request) {
		raw, _ := io.ReadAll(r.Body)
		gotBody = string(raw)
		w.Header().Set("Content-Type", "application/json")
		_, _ = w.Write([]byte(`{"items":[]}`))
	})

	tooBig := make([]float64, VectorSearchMaxDimensions+1)
	if _, err := col.VectorSearch(context.Background(), "emb", tooBig, nil); err == nil {
		t.Fatal("expected error for vector exceeding max dimensions")
	}
	if _, err := col.VectorSearch(context.Background(), "\u00a0\t", []float64{1}, nil); err == nil {
		t.Fatal("expected error for JS-whitespace field name")
	}
	where := Eq("tags", []any{"a"})
	if _, err := col.VectorSearch(context.Background(), "emb", []float64{0.1, 0.2}, &VectorSearchOptions{Where: &where}); err != nil {
		t.Fatal(err)
	}
	if !strings.Contains(gotBody, `"field":"emb"`) {
		t.Fatalf("unexpected body: %s", gotBody)
	}
}

func TestStreamPagesAndStreamItemsIncludeTotalFalse(t *testing.T) {
	var queries []string
	pageNum := 0
	col := newTestCollection(t, func(w http.ResponseWriter, r *http.Request) {
		queries = append(queries, r.URL.RawQuery)
		pageNum++
		w.Header().Set("Content-Type", "application/json")
		if pageNum%2 == 1 {
			_, _ = w.Write([]byte(`{"items":[{"id":"1","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{}}],"total":2,"limit":1,"offset":0,"nextCursor":"n1"}`))
			return
		}
		_, _ = w.Write([]byte(`{"items":[{"id":"2","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{}}],"total":0,"limit":1,"offset":0}`))
	})

	count := 0
	for _, err := range col.Query().Limit(1).StreamPages(context.Background()) {
		if err != nil {
			t.Fatal(err)
		}
		count++
	}
	if count != 2 {
		t.Fatalf("expected 2 pages, got %d", count)
	}
	if strings.Contains(queries[0], "includeTotal=false") {
		t.Fatalf("page 1 of StreamPages should not force includeTotal=false: %s", queries[0])
	}
	if !strings.Contains(queries[1], "includeTotal=false") {
		t.Fatalf("page 2 of StreamPages must force includeTotal=false: %s", queries[1])
	}

	queries = nil
	items := 0
	for _, err := range col.Query().Limit(1).IncludeTotal(true).StreamItems(context.Background()) {
		if err != nil {
			t.Fatal(err)
		}
		items++
	}
	if items != 2 {
		t.Fatalf("expected 2 items, got %d", items)
	}
	for i, q := range queries {
		if !strings.Contains(q, "includeTotal=false") {
			t.Fatalf("StreamItems page %d must force includeTotal=false: %s", i+1, q)
		}
	}
}
