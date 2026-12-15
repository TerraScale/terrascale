package terrascale

import (
	"context"
	"encoding/json"
)

type TransactionExecutor func(ctx context.Context, req TransactionRequest) (*TransactionResponse, error)

type TxCreateOptions struct {
	ID string
}

type TxUpdateOptions struct {
	Unset []string
}

type TransactionBuilder struct {
	exec TransactionExecutor
	ops  []TransactionOperation
	err  *SdkError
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
	id := ""
	if opts != nil {
		id = opts.ID
	}
	return b.pushDocument(TxCreate, collection, id, data)
}

func (b *TransactionBuilder) Update(collection, id string, data Patch, opts *TxUpdateOptions) *TransactionBuilder {
	var unset []string
	if opts != nil {
		unset = opts.Unset
	}
	merged, err := MergeUnsetPatch(data, unset)
	if err != nil {
		return b.reject(err)
	}
	body, err := encodeDocument(merged, "Update patch")
	if err != nil {
		return b.reject(err)
	}
	return b.push(TxUpdate, collection, id, json.RawMessage(body))
}

func (b *TransactionBuilder) Upsert(collection, id string, data any) *TransactionBuilder {
	return b.pushDocument(TxUpsert, collection, id, data)
}

func (b *TransactionBuilder) Delete(collection, id string) *TransactionBuilder {
	return b.push(TxDelete, collection, id, nil)
}

func (b *TransactionBuilder) ToRequest() TransactionRequest {
	return TransactionRequest{Operations: b.Operations()}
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
	return b.push(op, collection, id, json.RawMessage(body))
}

func (b *TransactionBuilder) push(op TransactionOpKind, collection, id string, data json.RawMessage) *TransactionBuilder {
	entry := TransactionOperation{Op: op, Collection: collection, ID: id}
	if data != nil {
		entry.Data = data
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
	return b.push(TxEnqueue, queue, "", json.RawMessage(data))
}
