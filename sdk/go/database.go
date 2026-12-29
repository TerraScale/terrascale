package terrascale

import (
	"context"
	"net/http"
	"strconv"
	"time"
)

const MaxBulkCollections = 100

type CreateCollectionsOptions struct {
	SkipExisting bool
	Fallback     bool
}

type bulkCreateCollectionsRequest struct {
	Collections  []CreateCollectionRequest `json:"collections"`
	SkipExisting bool                      `json:"skipExisting"`
}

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
	return subscribeTo[T](ctx, db.t, path, opts, true)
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
	return fetchJSON[CollectionDefinition](ctx, db.t, &call{method: http.MethodPost, path: path, json: &req, atomicWrite: true})
}

func (db *Database) CreateCollectionDef(ctx context.Context, def CollectionDef) (*CollectionDefinition, error) {
	return db.CreateCollection(ctx, def.ToCreateRequest())
}

func (db *Database) CreateCollections(ctx context.Context, reqs []CreateCollectionRequest, opts *CreateCollectionsOptions) (*BulkCreateCollectionsResponse, error) {
	if len(reqs) == 0 || len(reqs) > MaxBulkCollections {
		return nil, validationError("CreateCollections accepts between 1 and " + strconv.Itoa(MaxBulkCollections) + " collections per request.")
	}
	path, err := db.path("collections", "bulk", "create")
	if err != nil {
		return nil, err
	}
	skipExisting := opts != nil && opts.SkipExisting
	body := bulkCreateCollectionsRequest{Collections: reqs, SkipExisting: skipExisting}
	resp, err := fetchJSON[BulkCreateCollectionsResponse](ctx, db.t, &call{method: http.MethodPost, path: path, json: &body, atomicWrite: true})
	if err != nil {
		if opts != nil && opts.Fallback {
			if sdkErr, ok := AsSdkError(err); ok && sdkErr.Kind == KindHTTP && (sdkErr.Status == http.StatusNotFound || sdkErr.Status == http.StatusMethodNotAllowed) {
				return db.createCollectionsFallback(ctx, reqs, skipExisting)
			}
		}
		return nil, err
	}
	if resp.Created == nil {
		resp.Created = []CollectionDefinition{}
	}
	if resp.Existing == nil {
		resp.Existing = []CollectionDefinition{}
	}
	return resp, nil
}

func (db *Database) createCollectionsFallback(ctx context.Context, reqs []CreateCollectionRequest, skipExisting bool) (*BulkCreateCollectionsResponse, error) {
	out := &BulkCreateCollectionsResponse{
		Created:  make([]CollectionDefinition, 0, len(reqs)),
		Existing: []CollectionDefinition{},
	}
	for i := range reqs {
		def, err := db.CreateCollection(ctx, reqs[i])
		if err == nil {
			out.Created = append(out.Created, *def)
			continue
		}
		if skipExisting {
			if sdkErr, ok := AsSdkError(err); ok && (sdkErr.Code == CodeCollectionExists || sdkErr.Category == CategoryConflict) {
				existing, getErr := db.GetCollection(ctx, reqs[i].Name)
				if getErr != nil {
					return nil, getErr
				}
				out.Existing = append(out.Existing, *existing)
				continue
			}
		}
		return nil, err
	}
	return out, nil
}

func (db *Database) CreateCollectionDefs(ctx context.Context, defs []CollectionDef, opts *CreateCollectionsOptions) (*BulkCreateCollectionsResponse, error) {
	if len(defs) == 0 || len(defs) > MaxBulkCollections {
		return nil, validationError("CreateCollections accepts between 1 and " + strconv.Itoa(MaxBulkCollections) + " collections per request.")
	}
	reqs := make([]CreateCollectionRequest, len(defs))
	for i := range defs {
		reqs[i] = defs[i].ToCreateRequest()
	}
	return db.CreateCollections(ctx, reqs, opts)
}

func (db *Database) BulkUpdate(ctx context.Context, collection string, where FilterNode, set Patch) (*BulkWriteResponse, error) {
	return db.Collection(collection).BulkUpdate(ctx, where, set)
}

func (db *Database) BulkDelete(ctx context.Context, collection string, where FilterNode) (*BulkWriteResponse, error) {
	return db.Collection(collection).BulkDelete(ctx, where)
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
	if db.t.cfg.recoverTransactions && db.t.isAPIKey() && canRecoverTransaction(req) {
		return db.runRecoverableTransaction(ctx, req)
	}
	resp, err := fetchJSON[TransactionResponse](ctx, db.t, &call{method: http.MethodPost, path: path, json: &req, atomicWrite: true})
	if err != nil {
		return nil, err
	}
	if err := confirmTransaction(req, resp); err != nil {
		return nil, err
	}
	return resp, nil
}

func (db *Database) RunRecoverableTransaction(ctx context.Context, req TransactionRequest) (*TransactionResponse, error) {
	if req.Operations == nil {
		req.Operations = []TransactionOperation{}
	}
	if !canRecoverTransaction(req) {
		return db.RunTransaction(ctx, req)
	}
	return db.runRecoverableTransaction(ctx, req)
}

func (db *Database) runRecoverableTransaction(ctx context.Context, req TransactionRequest) (*TransactionResponse, error) {
	if ctx == nil {
		ctx = context.Background()
	}
	path, err := db.path("transactions")
	if err != nil {
		return nil, err
	}
	prepareReq := prepareTransactionBody(req)
	var prepared struct {
		CommitTicket string `json:"commitTicket"`
	}
	if err := db.t.do(ctx, &call{method: http.MethodPost, path: path, json: &prepareReq, idem: true}, &prepared); err != nil {
		return nil, err
	}
	if prepared.CommitTicket == "" {
		return nil, NewSdkError(KindParse, "invalid_response", "Expected a transaction ticket.", 0, nil)
	}
	opts := requestOptionsFrom(ctx)
	attempts := db.t.resolveAttempts(opts, 0)
	var deadline time.Time
	if d, ok := ctx.Deadline(); ok {
		deadline = d
	}
	if timeout := db.t.resolveTimeout(opts, false); timeout > 0 {
		tDeadline := time.Now().Add(timeout)
		if deadline.IsZero() || tDeadline.Before(deadline) {
			deadline = tDeadline
		}
	}
	commitReq := TransactionRequest{
		Operations:   []TransactionOperation{},
		CommitTicket: prepared.CommitTicket,
	}
	var unknown *SdkError
	for attempt := 1; ; attempt++ {
		if ctx.Err() != nil {
			if unknown != nil {
				return nil, unknown
			}
			return nil, contextError(ctx, ctx.Err())
		}
		attemptOpts := RequestOptions{MaxAttempts: 1}
		if opts != nil {
			attemptOpts.Headers = opts.Headers
		}
		if !deadline.IsZero() {
			remaining := time.Until(deadline)
			if remaining <= 0 {
				if unknown != nil {
					return nil, unknown
				}
				return nil, timeoutError("Transaction deadline elapsed.", errRequestTimeout)
			}
			attemptOpts.Timeout = remaining
		}
		attemptCtx := WithRequestOptions(ctx, attemptOpts)
		resp, err := fetchJSON[TransactionResponse](attemptCtx, db.t, &call{method: http.MethodPost, path: path, json: &commitReq})
		if err == nil {
			if err := confirmTransaction(req, resp); err != nil {
				return nil, err
			}
			return resp, nil
		}
		sdkErr, ok := AsSdkError(err)
		if !ok {
			sdkErr = networkError(err)
		}
		if sdkErr.Kind != KindNetwork && !sdkErr.OutcomeUnknown {
			if unknown != nil {
				return nil, unknown
			}
			if sdkErr.Code == "transaction_unknown" || sdkErr.Kind == KindParse || sdkErr.Kind == KindAborted {
				sdkErr.OutcomeUnknown = true
				return nil, sdkErr
			}
			return nil, sdkErr
		}
		if unknown == nil {
			sdkErr.OutcomeUnknown = true
			unknown = sdkErr
		}
		if attempt >= attempts || sdkErr.Kind != KindNetwork {
			return nil, unknown
		}
	}
}
