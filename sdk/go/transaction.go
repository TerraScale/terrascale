package terrascale

import (
	"context"
	"encoding/json"
	"slices"
)

const (
	MaxPreparedTransactionOps   = 250
	MaxPreparedTransactionBytes = 2 << 20
)

type TransactionExecutor func(ctx context.Context, req TransactionRequest) (*TransactionResponse, error)

type TxCreateOptions struct {
	ID string
}

type TxUpdateOptions struct {
	IfUpdatedAt string
	Unset       []string
}

type TxUpsertOptions struct {
	IfUpdatedAt string
}

type TxDeleteOptions struct {
	IfUpdatedAt string
	IfExists    bool
}

type TransactionBuilder struct {
	exec            TransactionExecutor
	ops             []TransactionOperation
	returnDocuments *bool
	err             *SdkError
}

func NewTransactionBuilder(exec TransactionExecutor) *TransactionBuilder {
	return &TransactionBuilder{exec: exec}
}

func (b *TransactionBuilder) Size() int {
	return len(b.ops)
}

func (b *TransactionBuilder) Operations() []TransactionOperation {
	out := make([]TransactionOperation, len(b.ops))
	copy(out, b.ops)
	return out
}

func (b *TransactionBuilder) ValidationError() error {
	if b.err == nil {
		return nil
	}
	return b.err
}

func (b *TransactionBuilder) Create(collection string, data any, opts *TxCreateOptions) *TransactionBuilder {
	if collection == "" {
		return b.reject(validationError("Transaction operation collection must not be empty."))
	}
	id := ""
	if opts != nil {
		id = opts.ID
	}
	return b.pushDocument(TxCreate, collection, id, data)
}

func (b *TransactionBuilder) Update(collection, id string, data Patch, opts *TxUpdateOptions) *TransactionBuilder {
	if collection == "" {
		return b.reject(validationError("Transaction operation collection must not be empty."))
	}
	if id == "" {
		return b.reject(validationError("Transaction operation id must not be empty."))
	}
	var unset []string
	ifUpdatedAt := ""
	if opts != nil {
		unset = opts.Unset
		ifUpdatedAt = opts.IfUpdatedAt
	}
	merged, err := MergeUnsetPatch(data, unset)
	if err != nil {
		return b.reject(err)
	}
	body, err := encodeDocument(merged, "Update patch")
	if err != nil {
		return b.reject(err)
	}
	return b.push(TxUpdate, collection, id, json.RawMessage(body), false, ifUpdatedAt)
}

func (b *TransactionBuilder) Upsert(collection, id string, data any, opts ...TxUpsertOptions) *TransactionBuilder {
	if collection == "" {
		return b.reject(validationError("Transaction operation collection must not be empty."))
	}
	if id == "" {
		return b.reject(validationError("Transaction operation id must not be empty."))
	}
	body, err := encodeDocument(data, "Transaction document")
	if err != nil {
		return b.reject(err)
	}
	ifUpdatedAt := ""
	if len(opts) > 0 {
		ifUpdatedAt = opts[0].IfUpdatedAt
	}
	return b.push(TxUpsert, collection, id, json.RawMessage(body), false, ifUpdatedAt)
}

func (b *TransactionBuilder) Delete(collection, id string, opts ...TxDeleteOptions) *TransactionBuilder {
	if collection == "" {
		return b.reject(validationError("Transaction operation collection must not be empty."))
	}
	if id == "" {
		return b.reject(validationError("Transaction operation id must not be empty."))
	}
	ifExists := false
	ifUpdatedAt := ""
	if len(opts) > 0 {
		ifExists = opts[0].IfExists
		ifUpdatedAt = opts[0].IfUpdatedAt
	}
	return b.push(TxDelete, collection, id, nil, ifExists, ifUpdatedAt)
}

func (b *TransactionBuilder) Check(collection, id string, ifUpdatedAt string) *TransactionBuilder {
	if collection == "" {
		return b.reject(validationError("Transaction operation collection must not be empty."))
	}
	if id == "" {
		return b.reject(validationError("Transaction operation id must not be empty."))
	}
	if ifUpdatedAt == "" {
		return b.reject(validationError("Transaction check ifUpdatedAt must not be empty."))
	}
	return b.push(TxCheck, collection, id, nil, false, ifUpdatedAt)
}

func (b *TransactionBuilder) ReturnDocuments(enabled bool) *TransactionBuilder {
	b.returnDocuments = Bool(enabled)
	return b
}

func (b *TransactionBuilder) ToRequest() TransactionRequest {
	req := TransactionRequest{Operations: b.Operations()}
	if b.returnDocuments != nil {
		req.ReturnDocuments = Bool(*b.returnDocuments)
	}
	return req
}

func (b *TransactionBuilder) Commit(ctx context.Context) (*TransactionResponse, error) {
	if b.err != nil {
		return nil, b.err
	}
	if b.exec == nil {
		return nil, invalidRequestError("Transaction builder has no executor.", nil)
	}
	return b.exec(ctx, b.ToRequest())
}

func (b *TransactionBuilder) reject(err error) *TransactionBuilder {
	if b.err == nil {
		if sdkErr, ok := AsSdkError(err); ok {
			b.err = sdkErr
		} else {
			b.err = invalidDocumentError(err.Error())
		}
	}
	return b
}

func (b *TransactionBuilder) pushDocument(op TransactionOpKind, collection, id string, data any) *TransactionBuilder {
	body, err := encodeDocument(data, "Transaction document")
	if err != nil {
		return b.reject(err)
	}
	return b.push(op, collection, id, json.RawMessage(body), false, "")
}

func (b *TransactionBuilder) push(op TransactionOpKind, collection, id string, data json.RawMessage, ifExists bool, ifUpdatedAt string) *TransactionBuilder {
	entry := TransactionOperation{
		Op:          op,
		Collection:  collection,
		ID:          id,
		IfExists:    ifExists,
		IfUpdatedAt: ifUpdatedAt,
	}
	if data != nil {
		entry.Data = data
	}
	if len(b.ops) == cap(b.ops) {
		b.ops = slices.Grow(b.ops, max(4, len(b.ops)))
	}
	b.ops = append(b.ops, entry)
	return b
}

func (b *TransactionBuilder) Enqueue(queue string, body any, opts *SendOptions) *TransactionBuilder {
	if err := checkResourceName("Queue", queue); err != nil {
		return b.reject(err)
	}
	msg := QueueMessage{Body: body}
	if opts != nil {
		msg.SendOptions = *opts
	}
	wire, err := encodeQueueMessage(msg)
	if err != nil {
		return b.reject(err)
	}
	data, err := marshalJSON(wire)
	if err != nil {
		return b.reject(err)
	}
	return b.push(TxEnqueue, queue, "", json.RawMessage(data), false, "")
}

func (b *TransactionBuilder) Publish(topic string, body any, opts *SendOptions) *TransactionBuilder {
	if err := checkResourceName("Topic", topic); err != nil {
		return b.reject(err)
	}
	msg := QueueMessage{Body: body}
	if opts != nil {
		msg.SendOptions = *opts
	}
	wire, err := encodeQueueMessage(msg)
	if err != nil {
		return b.reject(err)
	}
	data, err := marshalJSON(wire)
	if err != nil {
		return b.reject(err)
	}
	return b.push(TxPublish, topic, "", json.RawMessage(data), false, "")
}

func prepareTransactionBody(req TransactionRequest) TransactionRequest {
	return TransactionRequest{
		ReturnDocuments: req.ReturnDocuments,
		Operations:      []TransactionOperation{},
		Prepare:         req.Operations,
	}
}

func canRecoverTransaction(req TransactionRequest) bool {
	if len(req.Operations) == 0 || len(req.Operations) > MaxPreparedTransactionOps {
		return false
	}
	for i := range req.Operations {
		op := &req.Operations[i]
		if op.Op != TxUpsert || op.ID == "" || op.IfUpdatedAt != "" {
			return false
		}
	}
	prepared := prepareTransactionBody(req)
	body, err := marshalJSON(&prepared)
	if err != nil {
		return false
	}
	return len(body) <= MaxPreparedTransactionBytes
}

func confirmTransaction(req TransactionRequest, resp *TransactionResponse) error {
	if resp == nil || (resp.Committed != nil && !*resp.Committed) || len(resp.Results) != len(req.Operations) {
		return invalidReceiptError()
	}
	for i := range req.Operations {
		op := &req.Operations[i]
		item := &resp.Results[i]
		if item.Op != op.Op || item.Collection != op.Collection || item.ID == "" {
			return invalidReceiptError()
		}
		if op.ID != "" && op.ID != item.ID {
			return invalidReceiptError()
		}
		if item.Missing && (op.Op != TxDelete || !op.IfExists) {
			return invalidReceiptError()
		}
	}
	return nil
}

func invalidReceiptError() *SdkError {
	err := NewSdkError(KindParse, "invalid_response", "Transaction receipt does not match the operations.", 0, nil)
	err.OutcomeUnknown = true
	return err
}

func (b *TransactionBuilder) Ack(queue, id, lease string) *TransactionBuilder {
	if err := checkResourceName("Queue", queue); err != nil {
		return b.reject(err)
	}
	if id == "" || lease == "" {
		return b.reject(invalidRequestError("Ack requires id and lease.", nil))
	}
	data, err := marshalJSON(struct {
		Lease string `json:"lease"`
	}{Lease: lease})
	if err != nil {
		return b.reject(err)
	}
	return b.push(TxAck, queue, id, json.RawMessage(data), false, "")
}
