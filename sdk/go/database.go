package terrascale

import (
	"context"
	"net/http"
)

type Database struct {
	t         *transport
	projectID string
	name      string
	base      string
	baseErr   error
}

func newDatabase(t *transport, projectID, name string) *Database {
	db := &Database{t: t, projectID: projectID, name: name}
	db.base, db.baseErr = scopedPath(projectID, "databases", name)
	return db
}

func (c *Client) DB(name string) *Database {
	return newDatabase(c.t, "", name)
}

func (c *Client) DBForProject(projectID, name string) *Database {
	return newDatabase(c.t, projectID, name)
}

func (db *Database) Name() string {
	return db.name
}

func (db *Database) ProjectID() string {
	return db.projectID
}

func (db *Database) ProjectInferred() bool {
	return db.projectID == ""
}

func (db *Database) path(rest ...string) (string, error) {
	if db.baseErr != nil {
		return "", db.baseErr
	}
	if len(rest) == 0 {
		return db.base, nil
	}
	tail, err := pathOf(rest...)
	if err != nil {
		return "", err
	}
	return db.base + tail, nil
}

func (db *Database) coll(name string) collRef {
	base, err := db.path("collections", name)
	return collRef{t: db.t, base: base, err: err}
}

func (db *Database) Get(ctx context.Context) (*DatabaseDetails, error) {
	path, err := db.path()
	if err != nil {
		return nil, err
	}
	return fetchJSON[DatabaseDetails](ctx, db.t, &call{method: http.MethodGet, path: path})
}

func (db *Database) Subscribe(ctx context.Context, opts *SubscribeOptions) (*CollectionSubscription[Document], error) {
	return SubscribeDatabase[Document](ctx, db, opts)
}

func SubscribeDatabase[T any](ctx context.Context, db *Database, opts *SubscribeOptions) (*CollectionSubscription[T], error) {
	path, err := db.path("events")
	if err != nil {
		return nil, err
	}
	return subscribeTo[T](ctx, db.t, path, opts, true), nil
}

func (db *Database) ListCollections(ctx context.Context) ([]CollectionDefinition, error) {
	path, err := db.path("collections")
	if err != nil {
		return nil, err
	}
	return fetchItems[CollectionDefinition](ctx, db.t, &call{method: http.MethodGet, path: path})
}

func (db *Database) CreateCollection(ctx context.Context, req CreateCollectionRequest) (*CollectionDefinition, error) {
	path, err := db.path("collections")
	if err != nil {
		return nil, err
	}
	return fetchJSON[CollectionDefinition](ctx, db.t, &call{method: http.MethodPost, path: path, json: &req})
}

func (db *Database) CreateCollectionDef(ctx context.Context, def CollectionDef) (*CollectionDefinition, error) {
	return db.CreateCollection(ctx, def.ToCreateRequest())
}

func (db *Database) BeginTransaction() *TransactionBuilder {
	return NewTransactionBuilder(db.RunTransaction)
}

func (db *Database) Transaction(ctx context.Context, build func(tx *TransactionBuilder) error) (*TransactionResponse, error) {
	tx := db.BeginTransaction()
	if build != nil {
		if err := build(tx); err != nil {
			return nil, err
		}
	}
	return tx.Commit(ctx)
}

func (db *Database) RunTransaction(ctx context.Context, req TransactionRequest) (*TransactionResponse, error) {
	path, err := db.path("transactions")
	if err != nil {
		return nil, err
	}
	if req.Operations == nil {
		req.Operations = []TransactionOperation{}
	}
	return fetchJSON[TransactionResponse](ctx, db.t, &call{method: http.MethodPost, path: path, json: &req})
}
