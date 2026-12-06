package main

import (
	"fmt"
	"slices"

	ts "github.com/TerraScale/terrascale/sdk/go"
)

const e2eCollection = "go_e2e_items"

type e2eSuite struct {
	env   *Env
	db    *ts.Database
	items *ts.Collection[Item]
	steps []E2eStep
}

func runE2e(env *Env) []E2eStep {
	db := newClient(env).DBForProject(env.ProjectID, env.Database)
	s := &e2eSuite{env: env, db: db, items: ts.CollectionFromDef[Item](db, itemsDef(e2eCollection))}
	s.step("schema: CollectionFromDef strict schema + by_category/by_score indexes via Create", s.schema)
	s.step("crud: Insert/Get/Update+$unset/Upsert/Delete on typed CollectionOf[Item]", s.crud)
	s.step("crud: UpdateOptions.ExpectedUpdatedAt precondition rejects stale write", s.precondition)
	s.step("transaction: TransactionBuilder create/create/update/delete commits atomically", s.transaction)
	s.step("transaction: failing op rolls back the whole batch", s.transactionRollback)
	s.step("query: fluent WhereEq..WhereIsNotNull match locally computed results", s.fluentFilters)
	s.step("query: First (limit 1, includeTotal false) + nil on empty result", s.first)
	s.step("query: StreamPages cursor streaming over 120 docs (limit 25)", s.streamPages)
	s.step("query: StreamItems iterator over the same 120 docs", s.streamItems)
	s.step("query: Count, Aggregate and BM25 Search", s.countAggregateSearch)
	s.step("query: Select projection into CollectionOf[ItemSummary]", s.projection)
	s.step("live: LiveSession query receives put/chg/rm from a second client", s.liveFrames)
	s.step("live: optimistic insert visible before ack, settles without duplicates", s.optimisticInsert)
	s.step("live: optimistic update rejected by server constraint rolls back", s.optimisticRollback)
	return s.steps
}

func (s *e2eSuite) step(name string, body func() string) {
	started := now()
	detail := ""
	err := capture(func() { detail = body() })
	ms := roundTo(now()-started, 3)
	if err != nil {
		s.steps = append(s.steps, E2eStep{Name: name, Ok: false, Ms: ms, Detail: err.Error()})
		logf("  x %s: %s", name, err)
		return
	}
	s.steps = append(s.steps, E2eStep{Name: name, Ok: true, Ms: ms, Detail: detail})
	logf("  ok %s (%s)", name, detail)
}

func (s *e2eSuite) schema() string {
	def := must(s.items.Create(bg))("create collection")
	check(def.Name == e2eCollection, "collection name %s", def.Name)
	check(len(def.Fields) >= 6, "expected 6 fields, got %d", len(def.Fields))
	indexes := must(s.items.ListIndexes(bg))("list indexes")
	names := map[string]bool{}
	for _, ix := range indexes {
		names[ix.Name] = true
	}
	check(names["by_category"] && names["by_score"], "indexes missing: %v", indexes)
	return fmt.Sprintf("%d fields, mode %s, %d indexes", len(def.Fields), def.Mode, len(indexes))
}

func boolp(v bool) *bool {
	return &v
}

func (s *e2eSuite) crud() string {
	created := must(s.items.Insert(bg, Item{Title: "crud doc", Category: "crud", Score: 10, Active: boolp(true), Views: i64(1), Tags: []string{"a", "b"}}))("insert")
	fetched := must(s.items.Get(bg, created.ID, nil))("get")
	d := fetched.Data
	check(d.Title == "crud doc" && d.Category == "crud" && d.Score == 10 && d.Active != nil && *d.Active && d.Views != nil && *d.Views == 1, "fetched data differs from inserted: %+v", d)
	check(slices.Equal(d.Tags, []string{"a", "b"}), "tags did not round-trip: %v", d.Tags)
	updated := must(s.items.Update(bg, created.ID, ts.Patch{"views": 42, "score": 11}, &ts.UpdateOptions{Unset: []string{"tags"}}))("update")
	check(updated.Data.Views != nil && *updated.Data.Views == 42 && updated.Data.Score == 11, "partial update not applied")
	check(updated.Data.Tags == nil, "$unset tags not applied")
	check(updated.Data.Title == "crud doc", "partial update clobbered title")
	upserted := must(s.items.Upsert(bg, "crud-upsert", Item{Title: "upserted", Category: "crud", Score: 5}, nil))("upsert")
	check(upserted.ID == "crud-upsert", "upsert id mismatch")
	deleted := must(s.items.Delete(bg, created.ID, nil))("delete")
	check(deleted.ID == created.ID, "delete id mismatch")
	_, err := s.items.Get(bg, created.ID, nil)
	check(errCode(err) == ts.CodeDocumentNotFound, "deleted doc still readable (%s)", errCode(err))
	return "id " + created.ID
}

func (s *e2eSuite) precondition() string {
	doc := must(s.items.Insert(bg, Item{Title: "precondition", Category: "crud", Score: 1}))("insert")
	must(s.items.Update(bg, doc.ID, ts.Patch{"views": 1}, nil))("first update")
	_, err := s.items.Update(bg, doc.ID, ts.Patch{"views": 2}, &ts.UpdateOptions{ExpectedUpdatedAt: doc.UpdatedAt})
	code := errCode(err)
	check(code == ts.CodePreconditionFailed, "stale update returned %q", code)
	return code
}

func (s *e2eSuite) transaction() string {
	committed := must(s.db.BeginTransaction().
		Create(e2eCollection, Item{Title: "tx one", Category: "tx", Score: 1}, &ts.TxCreateOptions{ID: "tx-1"}).
		Create(e2eCollection, Item{Title: "tx two", Category: "tx", Score: 2}, &ts.TxCreateOptions{ID: "tx-2"}).
		Update(e2eCollection, "tx-1", ts.Patch{"views": 77}, nil).
		Delete(e2eCollection, "tx-2").
		Commit(bg))("commit")
	check(len(committed.Results) == 4, "expected 4 results, got %d", len(committed.Results))
	one := must(s.items.Get(bg, "tx-1", nil))("get tx-1")
	check(one.Data.Views != nil && *one.Data.Views == 77, "transaction update not applied")
	_, err := s.items.Get(bg, "tx-2", nil)
	check(errCode(err) == ts.CodeDocumentNotFound, "transaction delete not applied (%s)", errCode(err))
	return fmt.Sprintf("%d ops", len(committed.Results))
}

func (s *e2eSuite) transactionRollback() string {
	_, err := s.db.BeginTransaction().
		Create(e2eCollection, Item{Title: "tx rollback", Category: "tx", Score: 3}, &ts.TxCreateOptions{ID: "tx-rollback"}).
		Update(e2eCollection, "tx-missing-document", ts.Patch{"views": 1}, nil).
		Commit(bg)
	check(err != nil, "transaction with a missing target unexpectedly committed")
	_, getErr := s.items.Get(bg, "tx-rollback", nil)
	check(errCode(getErr) == ts.CodeDocumentNotFound, "rolled back create is visible (%s)", errCode(getErr))
	return errCode(err)
}
