package terrascale

import (
	"context"
	"net/http"
)

type collRef struct {
	t    *transport
	base string
	err  error
}

func (r collRef) sub(rest ...string) (string, error) {
	if r.err != nil {
		return "", r.err
	}
	if len(rest) == 0 {
		return r.base, nil
	}
	tail, err := pathOf(rest...)
	if err != nil {
		return "", err
	}
	return r.base + tail, nil
}

type SetDescriptionOptions struct {
	ExpectedDescription *string
}

type setDescriptionBody struct {
	Description         string  `json:"description"`
	ExpectedDescription *string `json:"expectedDescription,omitempty"`
}

type addFieldBody struct {
	Field FieldDefinition `json:"field"`
}

type addRelationBody struct {
	Relation RelationDefinition `json:"relation"`
}

type createIndexBody struct {
	Name   string   `json:"name"`
	Fields []string `json:"fields"`
	Unique bool     `json:"unique"`
}

func (r collRef) definitionCall(ctx context.Context, method string, body any, rest ...string) (*CollectionDefinition, error) {
	path, err := r.sub(rest...)
	if err != nil {
		return nil, err
	}
	return fetchJSON[CollectionDefinition](ctx, r.t, &call{method: method, path: path, json: body, idem: method == http.MethodDelete})
}

func (r collRef) deletedCall(ctx context.Context, rest ...string) (*DeletedResponse, error) {
	path, err := r.sub(rest...)
	if err != nil {
		return nil, err
	}
	return fetchJSON[DeletedResponse](ctx, r.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (r collRef) describe(ctx context.Context) (*CollectionDefinition, error) {
	return r.definitionCall(ctx, http.MethodGet, nil)
}

func (r collRef) drop(ctx context.Context) (*DeletedResponse, error) {
	return r.deletedCall(ctx)
}

func (r collRef) addField(ctx context.Context, name string, spec FieldSpec) (*CollectionDefinition, error) {
	return r.definitionCall(ctx, http.MethodPost, &addFieldBody{Field: ToFieldDefinition(name, spec)}, "fields")
}

func (r collRef) addRelation(ctx context.Context, name string, spec RelationSpec) (*CollectionDefinition, error) {
	return r.definitionCall(ctx, http.MethodPost, &addRelationBody{Relation: ToRelationDefinition(name, spec)}, "relations")
}

func (r collRef) dropField(ctx context.Context, field string) (*CollectionDefinition, error) {
	return r.definitionCall(ctx, http.MethodDelete, nil, "fields", field)
}

func (r collRef) dropRelation(ctx context.Context, relation string) (*CollectionDefinition, error) {
	return r.definitionCall(ctx, http.MethodDelete, nil, "relations", relation)
}

func (r collRef) listIndexes(ctx context.Context) ([]IndexInfo, error) {
	path, err := r.sub("indexes")
	if err != nil {
		return nil, err
	}
	return fetchItems[IndexInfo](ctx, r.t, &call{method: http.MethodGet, path: path})
}

func (r collRef) createIndex(ctx context.Context, name string, fields []string, unique bool) (*CollectionDefinition, error) {
	copied := make([]string, len(fields))
	copy(copied, fields)
	return r.definitionCall(ctx, http.MethodPost, &createIndexBody{Name: name, Fields: copied, Unique: unique}, "indexes")
}

func (r collRef) setDescription(ctx context.Context, description string, opts *SetDescriptionOptions) (*CollectionDefinition, error) {
	path, err := r.sub("description")
	if err != nil {
		return nil, err
	}
	body := setDescriptionBody{Description: description}
	idem := true
	if opts != nil && opts.ExpectedDescription != nil {
		body.ExpectedDescription = opts.ExpectedDescription
		idem = false
	}
	return fetchJSON[CollectionDefinition](ctx, r.t, &call{method: http.MethodPut, path: path, json: &body, idem: idem})
}

func (r collRef) dropIndex(ctx context.Context, name string) (*DeletedResponse, error) {
	return r.deletedCall(ctx, "indexes", name)
}

func (c *Collection[T]) Describe(ctx context.Context) (*CollectionDefinition, error) {
	return c.ref.describe(ctx)
}

func (c *Collection[T]) Drop(ctx context.Context) (*DeletedResponse, error) {
	return c.ref.drop(ctx)
}

func (c *Collection[T]) AddField(ctx context.Context, name string, spec FieldSpec) (*CollectionDefinition, error) {
	return c.ref.addField(ctx, name, spec)
}

func (c *Collection[T]) AddRelation(ctx context.Context, name string, spec RelationSpec) (*CollectionDefinition, error) {
	return c.ref.addRelation(ctx, name, spec)
}

func (c *Collection[T]) DropField(ctx context.Context, field string) (*CollectionDefinition, error) {
	return c.ref.dropField(ctx, field)
}

func (c *Collection[T]) DropRelation(ctx context.Context, relation string) (*CollectionDefinition, error) {
	return c.ref.dropRelation(ctx, relation)
}

func (c *Collection[T]) ListIndexes(ctx context.Context) ([]IndexInfo, error) {
	return c.ref.listIndexes(ctx)
}

func (c *Collection[T]) CreateIndex(ctx context.Context, name string, fields []string, unique bool) (*CollectionDefinition, error) {
	return c.ref.createIndex(ctx, name, fields, unique)
}

func (c *Collection[T]) SetDescription(ctx context.Context, description string, opts *SetDescriptionOptions) (*CollectionDefinition, error) {
	return c.ref.setDescription(ctx, description, opts)
}

func (c *Collection[T]) DropIndex(ctx context.Context, name string) (*DeletedResponse, error) {
	return c.ref.dropIndex(ctx, name)
}

func (db *Database) GetCollection(ctx context.Context, name string) (*CollectionDefinition, error) {
	return db.coll(name).describe(ctx)
}

func (db *Database) DropCollection(ctx context.Context, name string) (*DeletedResponse, error) {
	return db.coll(name).drop(ctx)
}

func (db *Database) AddField(ctx context.Context, collection, name string, spec FieldSpec) (*CollectionDefinition, error) {
	return db.coll(collection).addField(ctx, name, spec)
}

func (db *Database) AddRelation(ctx context.Context, collection, name string, spec RelationSpec) (*CollectionDefinition, error) {
	return db.coll(collection).addRelation(ctx, name, spec)
}

func (db *Database) DropField(ctx context.Context, collection, field string) (*CollectionDefinition, error) {
	return db.coll(collection).dropField(ctx, field)
}

func (db *Database) DropRelation(ctx context.Context, collection, relation string) (*CollectionDefinition, error) {
	return db.coll(collection).dropRelation(ctx, relation)
}

func (db *Database) ListIndexes(ctx context.Context, collection string) ([]IndexInfo, error) {
	return db.coll(collection).listIndexes(ctx)
}

func (db *Database) CreateIndex(ctx context.Context, collection, name string, fields []string, unique bool) (*CollectionDefinition, error) {
	return db.coll(collection).createIndex(ctx, name, fields, unique)
}

func (db *Database) SetCollectionDescription(ctx context.Context, collection, description string, opts *SetDescriptionOptions) (*CollectionDefinition, error) {
	return db.coll(collection).setDescription(ctx, description, opts)
}

func (db *Database) DropIndex(ctx context.Context, collection, index string) (*DeletedResponse, error) {
	return db.coll(collection).dropIndex(ctx, index)
}
