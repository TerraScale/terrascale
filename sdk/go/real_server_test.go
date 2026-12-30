package terrascale

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"slices"
	"strconv"
	"strings"
	"testing"
	"time"
)

type realServerEnv struct {
	url string
	key string
}

func requireRealServer(t *testing.T) realServerEnv {
	t.Helper()
	rawURL := strings.TrimSpace(os.Getenv("TERRASCALE_LOCAL_SERVER_URL"))
	if rawURL == "" {
		t.Skip("TERRASCALE_LOCAL_SERVER_URL not set")
	}
	return realServerEnv{url: rawURL, key: strings.TrimSpace(os.Getenv("TERRASCALE_LOCAL_SERVER_KEY"))}
}

func newRealClient(t *testing.T, env realServerEnv, mutate func(*ClientOptions)) *Client {
	t.Helper()
	opts := ClientOptions{URL: env.url, APIKey: env.key, Timeout: 15 * time.Second}
	if mutate != nil {
		mutate(&opts)
	}
	client, err := NewClient(opts)
	if err != nil {
		t.Fatalf("NewClient: %v", err)
	}
	return client
}

func realCtx(t *testing.T) context.Context {
	t.Helper()
	ctx, cancel := context.WithTimeout(context.Background(), 45*time.Second)
	t.Cleanup(cancel)
	return ctx
}

func uniqueRealName(prefix string) string {
	var b [4]byte
	_, _ = rand.Read(b[:])
	return prefix + "_" + strconv.FormatInt(time.Now().UnixNano()%1_000_000_000, 10) + "_" + hex.EncodeToString(b[:])
}

func createRealDB(t *testing.T, client *Client, prefix string) *Database {
	t.Helper()
	ctx := realCtx(t)
	name := uniqueRealName("go_e2e_" + prefix)
	if _, err := client.Databases().Create(ctx, name); err != nil {
		t.Fatalf("create db %s: %v", name, err)
	}
	t.Cleanup(func() {
		cleanCtx, cancel := context.WithTimeout(context.Background(), 15*time.Second)
		defer cancel()
		_, _ = client.Databases().Delete(cleanCtx, name)
	})
	return client.DB(name)
}

func mustOK(t *testing.T, label string, err error) {
	t.Helper()
	if err != nil {
		t.Fatalf("%s: %v", label, err)
	}
}

func TestRealServerDiscoveryAndDatabases(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)

	health, err := client.Discovery().Health(ctx)
	mustOK(t, "Health", err)
	if health.Status == "" {
		t.Fatalf("empty health status: %+v", health)
	}
	ready, err := client.Discovery().Ready(ctx)
	mustOK(t, "Ready", err)
	if ready.Status == "" {
		t.Fatalf("empty ready status: %+v", ready)
	}
	disc, err := client.Discovery().Discovery(ctx)
	mustOK(t, "Discovery", err)
	if disc == nil {
		t.Fatal("nil discovery response")
	}
	regions, err := client.Discovery().Regions(ctx)
	mustOK(t, "Regions", err)
	if len(regions) == 0 {
		t.Fatalf("expected regions, got %+v", regions)
	}

	badClient := newRealClient(t, env, func(o *ClientOptions) { o.APIKey = "ts_key_wrong_for_e2e" })
	if _, err := badClient.Databases().List(ctx, nil); err == nil {
		t.Fatal("expected 401 with wrong API key")
	} else if sdkErr, ok := AsSdkError(err); !ok || sdkErr.Status != http.StatusUnauthorized {
		t.Fatalf("expected 401 SdkError, got %v", err)
	}

	name := uniqueRealName("go_e2e_db")
	created, err := client.Databases().Create(ctx, name)
	mustOK(t, "Databases.Create", err)
	if created.Name != name {
		t.Fatalf("created name = %q, want %q", created.Name, name)
	}
	deleted := false
	t.Cleanup(func() {
		if !deleted {
			cleanCtx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			_, _ = client.Databases().Delete(cleanCtx, name)
		}
	})

	list, err := client.Databases().List(ctx, nil)
	mustOK(t, "Databases.List", err)
	if !slices.ContainsFunc(list, func(d DatabaseInfo) bool { return d.Name == name }) {
		t.Fatalf("created db %s missing from list %+v", name, list)
	}
	got, err := client.Databases().Get(ctx, name)
	mustOK(t, "Databases.Get", err)
	if got.Name != name {
		t.Fatalf("Databases.Get name = %q, want %q", got.Name, name)
	}
	if _, err := client.DB(name).Collection("missing_coll").List(ctx, nil); err == nil {
		t.Fatal("expected 404 for missing collection")
	} else if sdkErr, ok := AsSdkError(err); !ok || sdkErr.Status != http.StatusNotFound || sdkErr.Code != CodeCollectionNotFound {
		t.Fatalf("expected 404 collection_not_found, got %v", err)
	}
	del, err := client.Databases().Delete(ctx, name)
	if err != nil || !del.Deleted {
		t.Fatalf("Databases.Delete got (%+v, %v)", del, err)
	}
	deleted = true
}

func TestRealServerCollectionsAndSchema(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "schema")

	usersDef, err := db.CreateCollection(ctx, CreateCollectionRequest{
		Name:        "users",
		Mode:        ModeHybrid,
		Description: "user profiles",
		Fields: []FieldDefinition{
			ToFieldDefinition("name", Text().Required().Searchable()),
			ToFieldDefinition("email", Text().Unique()),
		},
	})
	mustOK(t, "CreateCollection users", err)
	if usersDef.Name != "users" || usersDef.Description != "user profiles" {
		t.Fatalf("unexpected users def: %+v", usersDef)
	}

	postsReq := CreateCollectionRequest{
		Name:   "posts",
		Mode:   ModeHybrid,
		Fields: []FieldDefinition{ToFieldDefinition("title", Text().Required().Searchable()), ToFieldDefinition("author_id", Ref("users"))},
	}
	tagsReq := CreateCollectionRequest{Name: "tags", Mode: ModeSchemaless}
	usersReq := CreateCollectionRequest{Name: usersDef.Name, Mode: usersDef.Mode, Description: usersDef.Description, Fields: usersDef.Fields}
	bulk, err := db.CreateCollections(ctx, []CreateCollectionRequest{usersReq, postsReq, tagsReq}, &CreateCollectionsOptions{SkipExisting: true})
	mustOK(t, "CreateCollections skipExisting", err)
	if len(bulk.Created) != 2 || len(bulk.Existing) != 1 || bulk.Existing[0].Name != "users" {
		t.Fatalf("unexpected bulk result: %+v", bulk)
	}
	if _, err := db.CreateCollections(ctx, []CreateCollectionRequest{{Name: "uncommitted", Mode: ModeSchemaless}, tagsReq}, nil); err == nil {
		t.Fatal("expected 409 conflict on strict bulk create")
	} else if sdkErr, ok := AsSdkError(err); !ok || sdkErr.Status != http.StatusConflict {
		t.Fatalf("expected 409, got %v", err)
	}
	if _, err := db.GetCollection(ctx, "uncommitted"); err == nil {
		t.Fatal("expected atomic rollback for uncommitted collection")
	}

	gotColl, err := db.GetCollection(ctx, "posts")
	if err != nil || gotColl.Name != "posts" {
		t.Fatalf("GetCollection posts: (%+v, %v)", gotColl, err)
	}
	colls, err := db.ListCollections(ctx)
	if err != nil || len(colls) < 3 {
		t.Fatalf("ListCollections: (%+v, %v)", colls, err)
	}

	posts := db.Collection("posts")
	desc, err := posts.SetDescription(ctx, "published posts", &SetDescriptionOptions{ExpectedDescription: Ptr("")})
	if err != nil || desc.Description != "published posts" {
		t.Fatalf("SetDescription: (%+v, %v)", desc, err)
	}
	if _, err := posts.SetDescription(ctx, "stale", &SetDescriptionOptions{ExpectedDescription: Ptr("wrong")}); err == nil {
		t.Fatal("expected conflict on stale ExpectedDescription")
	}

	withField, err := posts.AddField(ctx, "views", Whole())
	if err != nil || !slices.ContainsFunc(withField.Fields, func(f FieldDefinition) bool { return f.Name == "views" }) {
		t.Fatalf("AddField: (%+v, %v)", withField, err)
	}
	withRel, err := posts.AddRelation(ctx, "author", DefineRelation("author_id", "users"))
	if err != nil || !slices.ContainsFunc(withRel.Relations, func(r RelationDefinition) bool { return r.Name == "author" }) {
		t.Fatalf("AddRelation: (%+v, %v)", withRel, err)
	}
	_, err = posts.CreateIndex(ctx, "idx_posts_views", []string{"views"}, false)
	mustOK(t, "CreateIndex", err)
	indexes, err := posts.ListIndexes(ctx)
	if err != nil || !slices.ContainsFunc(indexes, func(i IndexInfo) bool { return i.Name == "idx_posts_views" }) {
		t.Fatalf("ListIndexes: (%+v, %v)", indexes, err)
	}
	_, err = posts.DropIndex(ctx, "idx_posts_views")
	mustOK(t, "DropIndex", err)
	afterRel, err := posts.DropRelation(ctx, "author")
	if err != nil || slices.ContainsFunc(afterRel.Relations, func(r RelationDefinition) bool { return r.Name == "author" }) {
		t.Fatalf("DropRelation: (%+v, %v)", afterRel, err)
	}
	afterField, err := posts.DropField(ctx, "views")
	if err != nil || slices.ContainsFunc(afterField.Fields, func(f FieldDefinition) bool { return f.Name == "views" }) {
		t.Fatalf("DropField: (%+v, %v)", afterField, err)
	}
}

func TestRealServerCRUDBulkAndConcurrency(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "crud")

	type itemDoc struct {
		Name  string `json:"name"`
		Count int    `json:"count"`
		Note  string `json:"note,omitempty"`
		Group string `json:"group,omitempty"`
	}
	items := CollectionOf[itemDoc](db, "items")
	_, err := db.CreateCollection(ctx, CreateCollectionRequest{Name: "items", Mode: ModeSchemaless})
	mustOK(t, "CreateCollection items", err)

	ins, err := items.Insert(ctx, itemDoc{Name: "alpha", Count: 1, Note: "keep", Group: "g1"})
	mustOK(t, "Insert", err)
	got, err := items.Get(ctx, ins.ID, nil)
	if err != nil || got.Data.Name != "alpha" {
		t.Fatalf("Get: (%+v, %v)", got, err)
	}
	up, err := items.Upsert(ctx, "item-b", itemDoc{Name: "beta", Count: 2, Note: "temp", Group: "g1"}, nil)
	if err != nil || up.ID != "item-b" {
		t.Fatalf("Upsert: (%+v, %v)", up, err)
	}

	many, err := items.GetMany(ctx, []string{"item-b", "missing-id", ins.ID, "item-b"}, nil)
	mustOK(t, "GetMany", err)
	if len(many) != 4 || many[0] == nil || many[0].ID != "item-b" || many[1] != nil || many[2] == nil || many[2].ID != ins.ID || many[3] == nil || many[3].ID != "item-b" {
		t.Fatalf("GetMany mismatch: %+v", many)
	}

	upd, err := items.Update(ctx, ins.ID, Patch{"count": 10}, &UpdateOptions{ExpectedUpdatedAt: got.UpdatedAt, Unset: []string{"note"}})
	if err != nil || upd.Data.Count != 10 || upd.Data.Note != "" {
		t.Fatalf("Update: (%+v, %v)", upd, err)
	}
	if _, err := items.Update(ctx, ins.ID, Patch{"count": 99}, &UpdateOptions{ExpectedUpdatedAt: got.UpdatedAt}); err == nil {
		t.Fatal("expected 412 on stale ExpectedUpdatedAt")
	} else if sdkErr, ok := AsSdkError(err); !ok || sdkErr.Status != http.StatusPreconditionFailed {
		t.Fatalf("expected 412 SdkError, got %v", err)
	}

	su, err := items.UpdateStruct(ctx, "item-b", itemDoc{Name: "beta2", Count: 20, Note: "drop", Group: "g2"}, nil)
	if err != nil || su.Data.Name != "beta2" || su.Data.Count != 20 {
		t.Fatalf("UpdateStruct: (%+v, %v)", su, err)
	}
	un, err := items.UnsetFields(ctx, "item-b", []string{"note"}, nil)
	if err != nil || un.Data.Note != "" {
		t.Fatalf("UnsetFields: (%+v, %v)", un, err)
	}

	bi, err := items.BulkInsert(ctx, []itemDoc{{Name: "c1", Count: 5, Group: "bulk"}, {Name: "c2", Count: 6, Group: "bulk"}, {Name: "c3", Count: 7, Group: "bulk"}})
	if err != nil || bi.Count != 3 || len(bi.Items) != 3 {
		t.Fatalf("BulkInsert: (%+v, %v)", bi, err)
	}
	bu, err := items.BulkUpdate(ctx, Eq("group", "bulk"), Patch{"count": 50})
	if err != nil || bu.Affected != 3 {
		t.Fatalf("BulkUpdate: (%+v, %v)", bu, err)
	}
	bd, err := items.BulkDelete(ctx, Eq("group", "bulk"))
	if err != nil || bd.Affected != 3 {
		t.Fatalf("BulkDelete: (%+v, %v)", bd, err)
	}
	del, err := items.Delete(ctx, "item-b", nil)
	if err != nil || !del.Deleted {
		t.Fatalf("Delete: (%+v, %v)", del, err)
	}
}

func TestRealServerQueriesExpressionsAndLenient(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "query")

	_, err := db.CreateCollectionDefs(ctx, []CollectionDef{
		DefineCollection("authors", ModeHybrid).Field("name", Text().Required()).Field("country", Text()),
		DefineCollection("books", ModeHybrid).
			Field("title", Text().Required()).Field("author_id", Ref("authors")).
			Field("pages", Whole()).Field("genre", Text()).
			Relation("author", DefineRelation("author_id", "authors")),
	}, &CreateCollectionsOptions{SkipExisting: true})
	mustOK(t, "CreateCollectionDefs", err)

	authors, books := db.Collection("authors"), db.Collection("books")
	for id, doc := range map[string]Document{
		"a1": {"name": "Ada", "country": "UK"},
		"a2": {"name": "Grace", "country": "US"},
	} {
		_, err := authors.Upsert(ctx, id, doc, nil)
		mustOK(t, "upsert author "+id, err)
	}
	for id, doc := range map[string]Document{
		"b1": {"title": "Notes", "author_id": "a1", "pages": 120, "genre": "math"},
		"b2": {"title": "Algorithms", "author_id": "a1", "pages": 320, "genre": "cs"},
		"b3": {"title": "Compilers", "author_id": "a2", "pages": 250, "genre": "cs"},
		"b4": {"title": "Systems", "author_id": "a2", "pages": 400, "genre": "sys"},
	} {
		_, err := books.Upsert(ctx, id, doc, nil)
		mustOK(t, "upsert book "+id, err)
	}

	qResp, err := books.Query().
		WhereGt("pages", 100).
		WhereIn("genre", "math", "cs", "sys").
		WhereInGroups([]string{"author_id", "genre"}, [][]any{{"a1", "cs"}, {"a2", "cs"}}).
		WhereNotInGroups([]string{"author_id", "genre"}, [][]any{{"a2", "sys"}}).
		WhereRelation("author", Ptr(Eq("country", "UK"))).
		IncludeRelation("author").
		WithInclude("author", func(ib *IncludeBuilder) *IncludeBuilder { return ib.As("writer") }).
		Select("title", "pages", "author_id").
		SelectExpr("double_pages", ExprMul(ExprField("pages"), ExprValue(2))).
		SortAsc("pages").SortDesc("title").
		Run(ctx)
	mustOK(t, "complex Query", err)
	if len(qResp.Items) != 1 || qResp.Items[0].ID != "b2" {
		t.Fatalf("expected [b2], got %+v", qResp.Items)
	}

	first, err := books.Query().SortAsc("pages").First(ctx)
	if err != nil || first == nil || first.ID != "b1" {
		t.Fatalf("First match: (%+v, %v)", first, err)
	}
	miss, err := books.Query().WhereEq("genre", "nope").First(ctx)
	if err != nil || miss != nil {
		t.Fatalf("First miss: (%+v, %v)", miss, err)
	}
	if n, err := books.Count(ctx, nil); err != nil || n != 4 {
		t.Fatalf("Count simple: (%d, %v)", n, err)
	}
	if n, err := books.Count(ctx, Ptr(Relation("author", Ptr(Eq("country", "US"))))); err != nil || n != 2 {
		t.Fatalf("Count complex: (%d, %v)", n, err)
	}

	var pageCount int
	var streamedIDs []string
	for page, err := range books.Query().SortAsc("pages").Limit(2).StreamPages(ctx) {
		mustOK(t, "StreamPages", err)
		pageCount++
		for _, item := range page.Items {
			streamedIDs = append(streamedIDs, item.ID)
		}
	}
	if pageCount < 2 || !slices.Equal(streamedIDs, []string{"b1", "b3", "b2", "b4"}) {
		t.Fatalf("StreamPages pages=%d ids=%v", pageCount, streamedIDs)
	}

	var itemIDs []string
	for doc, err := range books.Query().SortDesc("pages").Limit(2).StreamItems(ctx) {
		mustOK(t, "StreamItems", err)
		itemIDs = append(itemIDs, doc.ID)
	}
	if !slices.Equal(itemIDs, []string{"b4", "b2", "b3", "b1"}) {
		t.Fatalf("StreamItems ids=%v", itemIDs)
	}

	mixed := db.Collection("mixed_docs")
	_, err = db.CreateCollection(ctx, CreateCollectionRequest{Name: "mixed_docs", Mode: ModeSchemaless})
	mustOK(t, "CreateCollection mixed_docs", err)
	_, err = mixed.Upsert(ctx, "ok1", Document{"count": 42}, nil)
	mustOK(t, "upsert ok1", err)
	_, err = mixed.Upsert(ctx, "bad1", Document{"count": "not-a-number"}, nil)
	mustOK(t, "upsert bad1", err)
	type strictCount struct {
		Count int `json:"count"`
	}
	lenient, err := CollectionOf[strictCount](db, "mixed_docs").Query().SortAsc("id").RunLenient(ctx)
	mustOK(t, "RunLenient", err)
	if len(lenient.Items) != 1 || lenient.Items[0].ID != "ok1" || lenient.Items[0].Data.Count != 42 {
		t.Fatalf("RunLenient items: %+v", lenient.Items)
	}
	if len(lenient.Undecodable) != 1 || lenient.Undecodable[0].ID != "bad1" {
		t.Fatalf("RunLenient undecodable: %+v", lenient.Undecodable)
	}
}

func TestRealServerSearchVectorAndAggregate(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "search_agg")

	_, err := db.CreateCollection(ctx, CreateCollectionRequest{
		Name:   "articles",
		Mode:   ModeHybrid,
		Fields: []FieldDefinition{ToFieldDefinition("title", Text().Required().Searchable()), ToFieldDefinition("category", Text()), ToFieldDefinition("score", Whole())},
	})
	mustOK(t, "CreateCollection articles", err)
	articles := db.Collection("articles")
	for id, doc := range map[string]Document{
		"a1": {"title": "distributed databases primer", "category": "db", "score": 10, "vec": []float64{1, 0, 0}},
		"a2": {"title": "distributed consensus notes", "category": "db", "score": 20, "vec": []float64{0.9, 0.1, 0}},
		"a3": {"title": "frontend styling guide", "category": "ui", "score": 30, "vec": []float64{0, 1, 0}},
		"a4": {"title": "frontend motion patterns", "category": "ui", "score": 50, "vec": []float64{0, 0.8, 0.2}},
	} {
		_, err := articles.Upsert(ctx, id, doc, nil)
		mustOK(t, "upsert "+id, err)
	}

	sResp, err := articles.Search(ctx, "distributed", nil)
	if err != nil || len(sResp.Items) != 2 {
		t.Fatalf("Search: (%+v, %v)", sResp, err)
	}
	sbResp, err := articles.SearchQuery("distributed").WhereEq("category", "db").WhereGte("score", 15).Limit(5).Run(ctx)
	if err != nil || len(sbResp.Items) != 1 || sbResp.Items[0].ID != "a2" {
		t.Fatalf("SearchQuery: (%+v, %v)", sbResp, err)
	}
	vecResp, err := articles.VectorSearch(ctx, "vec", []float64{1, 0, 0}, &VectorSearchOptions{Limit: Int(2), Where: Ptr(Eq("category", "db"))})
	if err != nil || len(vecResp.Items) != 2 || vecResp.Items[0].ID != "a1" {
		t.Fatalf("VectorSearch: (%+v, %v)", vecResp, err)
	}

	aggResp, err := articles.Aggregate(ctx, AggregateRequest{
		GroupBy: []string{"category"},
		Metrics: []AggregateMetric{Metric("cnt", AggCount, ""), Metric("total_score", AggSum, "score"), Metric("avg_score", AggAvg, "score")},
		Sort:    []SortSpec{{Field: "total_score", Direction: Desc}},
	})
	if err != nil || len(aggResp.Rows) != 2 || aggResp.Rows[0]["category"] != "ui" {
		t.Fatalf("Aggregate: (%+v, %v)", aggResp, err)
	}
	bResp, err := articles.AggregateQuery().
		GroupBy("category").Count("cnt").Sum("total_score", "score").Avg("avg_score", "score").
		Having(Gte("total_score", 30)).Explain().WholeNumbersAsText().SortDesc("total_score").Run(ctx)
	if err != nil || bResp.Plan == nil || bResp.Numbers != AggregateNumbersText || len(bResp.Rows) != 2 {
		t.Fatalf("AggregateQuery: (%+v, %v)", bResp, err)
	}
	exprAgg, err := articles.AggregateQuery().
		GroupByExpr("bucket", ExprIf(ExprCond(Gte("score", 30)), ExprValue("high"), ExprValue("low"))).
		Count("cnt").SortAsc("bucket").Run(ctx)
	if err != nil || len(exprAgg.Rows) != 2 {
		t.Fatalf("GroupByExpr: (%+v, %v)", exprAgg, err)
	}

	var aggPages, aggRows int
	for page, err := range articles.AggregateQuery().GroupBy("category").Count("cnt").SortAsc("category").Limit(1).StreamPages(ctx) {
		mustOK(t, "Aggregate StreamPages", err)
		aggPages++
		aggRows += len(page.Rows)
	}
	if aggPages != 2 || aggRows != 2 {
		t.Fatalf("Aggregate StreamPages pages=%d rows=%d", aggPages, aggRows)
	}
	var streamedRows int
	for _, err := range articles.AggregateQuery().GroupBy("category").Count("cnt").SortAsc("category").Limit(1).StreamRows(ctx) {
		mustOK(t, "Aggregate StreamRows", err)
		streamedRows++
	}
	if streamedRows != 2 {
		t.Fatalf("Aggregate StreamRows got %d", streamedRows)
	}
}

func TestRealServerTransactions(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, func(o *ClientOptions) { o.RecoverTransactions = true })
	db := createRealDB(t, client, "tx")

	_, err := db.CreateCollectionDefs(ctx, []CollectionDef{
		DefineCollection("messages", ModeHybrid).Field("text", Text().Searchable()).Field("rev", Whole()),
		DefineCollection("tasks", ModeHybrid).Field("rev", Whole()),
	}, nil)
	mustOK(t, "CreateCollectionDefs", err)

	created, err := db.Transaction(ctx, func(tx *TransactionBuilder) error {
		tx.ReturnDocuments(false).
			Create("messages", Document{"text": "hello", "rev": 1}, &TxCreateOptions{ID: "m1"}).
			Upsert("tasks", "t1", Document{"rev": 1})
		return nil
	})
	mustOK(t, "Transaction create", err)
	if len(created.Results) != 2 || created.Results[0].Document != nil || created.Results[1].Document != nil || created.Results[0].UpdatedAt == "" {
		t.Fatalf("unexpected compact create results: %+v", created.Results)
	}
	m1Version := created.Results[0].UpdatedAt

	mixed, err := db.Transaction(ctx, func(tx *TransactionBuilder) error {
		tx.ReturnDocuments(false).
			Update("messages", "m1", Patch{"rev": 2}, &TxUpdateOptions{IfUpdatedAt: m1Version}).
			Delete("tasks", "t1").
			Delete("tasks", "absent", TxDeleteOptions{IfExists: true})
		return nil
	})
	mustOK(t, "Transaction mixed", err)
	if len(mixed.Results) != 3 || !mixed.Results[2].Missing || mixed.Results[1].Missing {
		t.Fatalf("unexpected mixed results: %+v", mixed.Results)
	}

	_, err = db.Transaction(ctx, func(tx *TransactionBuilder) error {
		tx.Update("messages", "m1", Patch{"rev": 3}, &TxUpdateOptions{IfUpdatedAt: mixed.Results[0].UpdatedAt}).
			Delete("messages", "m1", TxDeleteOptions{IfUpdatedAt: m1Version})
		return nil
	})
	var sdkErr *SdkError
	if !errors.As(err, &sdkErr) || sdkErr.Status != http.StatusPreconditionFailed {
		t.Fatalf("expected 412 SdkError, got %v", err)
	}
	if sdkErr.Operation == nil || sdkErr.Operation.Index != 1 || sdkErr.Operation.Collection != "messages" || sdkErr.Operation.ID != "m1" {
		t.Fatalf("expected Operation metadata on failed tx op, got %+v", sdkErr.Operation)
	}
	preserved, err := db.Collection("messages").Get(ctx, "m1", nil)
	if err != nil || fmt.Sprint(preserved.Data["rev"]) != "2" {
		t.Fatalf("expected m1 preserved at rev=2, got (%+v, %v)", preserved, err)
	}

	var sawPrepare, sawCommit bool
	recClient := newRealClient(t, env, func(o *ClientOptions) {
		o.RecoverTransactions = true
		o.HTTPClient = &http.Client{Transport: &recordingRoundTripper{
			base: http.DefaultTransport,
			onBody: func(body string) {
				if strings.Contains(body, `"prepare"`) {
					sawPrepare = true
				}
				if strings.Contains(body, `"commitTicket"`) {
					sawCommit = true
				}
			},
		}}
	})
	recOps := make([]TransactionOperation, 5)
	for i := range recOps {
		recOps[i] = TransactionOperation{Op: TxUpsert, Collection: "tasks", ID: fmt.Sprintf("rec-%d", i), Data: Document{"rev": i}}
	}
	recResp, err := recClient.DB(db.Name()).RunRecoverableTransaction(ctx, TransactionRequest{Operations: recOps})
	if err != nil || len(recResp.Results) != 5 || !sawPrepare || !sawCommit {
		t.Fatalf("RunRecoverableTransaction: err=%v len=%d prepare=%v commit=%v", err, len(recResp.Results), sawPrepare, sawCommit)
	}
}

type recordingRoundTripper struct {
	base   http.RoundTripper
	onBody func(string)
}

func (rt *recordingRoundTripper) RoundTrip(req *http.Request) (*http.Response, error) {
	if req.Body != nil {
		data, err := io.ReadAll(req.Body)
		if err != nil {
			return nil, err
		}
		req.Body = io.NopCloser(bytes.NewReader(data))
		if rt.onBody != nil {
			rt.onBody(string(data))
		}
	}
	return rt.base.RoundTrip(req)
}

func TestRealServerExportsAndBackups(t *testing.T) {
	env := requireRealServer(t)
	ctx := realCtx(t)
	client := newRealClient(t, env, nil)
	db := createRealDB(t, client, "export")

	for _, name := range []string{"alpha", "beta"} {
		_, err := db.CreateCollection(ctx, CreateCollectionRequest{Name: name, Mode: ModeSchemaless})
		mustOK(t, "CreateCollection "+name, err)
	}
	_, err := db.Collection("alpha").Upsert(ctx, "a1", Document{"label": "one", "extra": "ação"}, nil)
	mustOK(t, "upsert a1", err)
	_, err = db.Collection("alpha").Upsert(ctx, "a2", Document{"label": "two"}, nil)
	mustOK(t, "upsert a2", err)
	_, err = db.Collection("beta").Upsert(ctx, "b1", Document{"label": "three"}, nil)
	mustOK(t, "upsert b1", err)

	for _, fmtKind := range []ExportFormat{ExportNdjson, ExportJSON} {
		exp, err := db.Collection("alpha").Export(ctx, &ExportOptions{Format: fmtKind})
		mustOK(t, "Export "+string(fmtKind), err)
		var ids []string
		for doc, err := range DecodeExport[Document](ctx, exp) {
			mustOK(t, "DecodeExport "+string(fmtKind), err)
			ids = append(ids, doc.ID)
		}
		if !slices.Equal(ids, []string{"a1", "a2"}) {
			t.Fatalf("%s export ids = %v, want [a1 a2]", fmtKind, ids)
		}
	}

	var streamed []string
	var sawUTF8 bool
	for item, err := range db.StreamDocuments(ctx, &DatabaseExportOptions{PageSize: 2}) {
		mustOK(t, "StreamDocuments", err)
		streamed = append(streamed, item.Collection+"/"+item.ID)
		if item.Collection == "alpha" && item.ID == "a1" && item.Data["extra"] == "ação" {
			sawUTF8 = true
		}
	}
	if !slices.Equal(streamed, []string{"alpha/a1", "alpha/a2", "beta/b1"}) || !sawUTF8 {
		t.Fatalf("StreamDocuments got %v sawUTF8=%v", streamed, sawUTF8)
	}

	t.Run("Backups", func(t *testing.T) {
		created, err := db.CreateBackup(ctx, "go-e2e-snap")
		if err != nil {
			if isLocalFeatureUnavailable(err) {
				t.Skipf("backups unavailable on local server: %v", err)
			}
			t.Fatalf("CreateBackup: %v", err)
		}
		listed, err := db.ListBackups(ctx)
		if err != nil || !slices.ContainsFunc(listed, func(b BackupInfo) bool { return b.ID == created.ID }) {
			t.Fatalf("ListBackups: (%+v, %v)", listed, err)
		}
		dl, err := db.DownloadBackup(ctx, created.ID)
		mustOK(t, "DownloadBackup", err)
		raw, err := dl.Bytes()
		if err != nil || len(raw) == 0 {
			t.Fatalf("DownloadBackup bytes: len=%d err=%v", len(raw), err)
		}
		_, err = db.Collection("alpha").Upsert(ctx, "a3", Document{"label": "after"}, nil)
		mustOK(t, "upsert a3", err)
		restored, err := db.RestoreBackup(ctx, created.ID)
		if err != nil || restored.BackupID != created.ID {
			t.Fatalf("RestoreBackup: (%+v, %v)", restored, err)
		}
		if _, err := db.Collection("alpha").Get(ctx, "a3", nil); err == nil {
			t.Fatal("expected a3 removed after restore")
		}
	})
}

func isLocalFeatureUnavailable(err error) bool {
	sdkErr, ok := AsSdkError(err)
	if !ok {
		return false
	}
	switch sdkErr.Code {
	case CodeStorageUnavailable, CodeColdStorageUnavailable, CodeFeatureUnavailable, CodeFeatureDisabled:
		return true
	}
	return sdkErr.Status == http.StatusNotFound || sdkErr.Status == http.StatusNotImplemented || sdkErr.Status == http.StatusServiceUnavailable
}

func TestRealTransactionCheckAndScoredSearch(t *testing.T) {
	client := newRealClient(t, requireRealServer(t), nil)
	db, ctx := createRealDB(t, client, "check"), realCtx(t)
	_, err := db.CreateCollection(ctx, CreateCollectionRequest{Name: "rules", Mode: ModeHybrid, Fields: []FieldDefinition{{Name: "title", Type: FieldText, Searchable: true}}})
	mustOK(t, "create collection", err)
	_, err = db.CreateCollection(ctx, CreateCollectionRequest{Name: "orders"})
	mustOK(t, "create collection", err)
	rules := db.Collection("rules")
	first, err := rules.Insert(ctx, Document{"title": "casas azuis"})
	mustOK(t, "insert", err)
	_, err = rules.Insert(ctx, Document{"title": "blue car"})
	mustOK(t, "insert", err)

	out, err := db.BeginTransaction().Check("rules", first.ID, first.UpdatedAt).Upsert("orders", "o1", Document{"n": 1}).ReturnDocuments(false).Commit(ctx)
	mustOK(t, "checked transaction", err)
	if out.Results[0].Op != TxCheck || out.Results[0].UpdatedAt != "" || out.Results[1].UpdatedAt == "" || out.Results[1].Document != nil {
		t.Fatalf("results: %+v", out.Results)
	}
	kept, err := rules.Get(ctx, first.ID, nil)
	mustOK(t, "get", err)
	if kept.UpdatedAt != first.UpdatedAt {
		t.Fatalf("the check changed updatedAt: %s, %s", first.UpdatedAt, kept.UpdatedAt)
	}
	_, err = rules.Update(ctx, first.ID, Patch{"rate": 2}, &UpdateOptions{ExpectedUpdatedAt: first.UpdatedAt})
	mustOK(t, "update", err)
	_, err = db.BeginTransaction().Upsert("orders", "o2", Document{"n": 2}).Check("rules", first.ID, first.UpdatedAt).Commit(ctx)
	failure, ok := AsSdkError(err)
	if !ok || failure.Status != 412 || failure.Operation == nil || failure.Operation.Index != 1 {
		t.Fatalf("stale check: %v", err)
	}
	if _, err := db.Collection("orders").Get(ctx, "o2", nil); !IsNotFound(err) {
		t.Fatalf("a refused transaction stored a document: %v", err)
	}
	if _, err := db.BeginTransaction().Check("rules", "gone", first.UpdatedAt).Commit(ctx); !IsNotFound(err) {
		t.Fatalf("check of a missing document: %v", err)
	}

	opts := &SearchOptions{Match: MatchAny, Languages: []SearchLanguage{LanguagePortuguese, LanguageEnglish}, Scores: true}
	page, err := rules.Search(ctx, "casa cars", opts)
	mustOK(t, "search", err)
	if len(page.Items) != 2 || page.Items[0].Score == nil {
		t.Fatalf("search: %+v", page)
	}
	hits, err := rules.SearchIDs(ctx, "casa cars", opts)
	mustOK(t, "search ids", err)
	if len(hits.Items) != 2 || hits.Items[0].Score <= 0 {
		t.Fatalf("search ids: %+v", hits)
	}
}
