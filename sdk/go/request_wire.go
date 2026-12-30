package terrascale

import "strconv"

func encodeKnownRequest(v any) ([]byte, bool) {
	switch req := v.(type) {
	case *TransactionRequest:
		return encodeRequest(req, appendTransactionRequest)
	case *SearchRequest:
		return encodeRequest(req, appendSearchRequest)
	case *VectorSearchRequest:
		return encodeRequest(req, appendVectorSearchRequest)
	}
	return nil, false
}

func encodeRequest[R any](req *R, appendTo func([]byte, *R) ([]byte, bool)) ([]byte, bool) {
	if req == nil {
		return nil, false
	}
	bp := feGetBuf()
	defer fePutBuf(bp)
	dst, ok := appendTo(*bp, req)
	if !ok {
		return nil, false
	}
	*bp = dst
	out := make([]byte, len(dst))
	copy(out, dst)
	return out, true
}

func appendTransactionRequest(dst []byte, req *TransactionRequest) ([]byte, bool) {
	dst = append(dst, '{')
	if req.ReturnDocuments != nil {
		if *req.ReturnDocuments {
			dst = append(dst, `"returnDocuments":true,`...)
		} else {
			dst = append(dst, `"returnDocuments":false,`...)
		}
	}
	dst = append(dst, `"operations":`...)
	dst, ok := appendTransactionOperations(dst, req.Operations)
	if ok && len(req.Prepare) > 0 {
		dst = append(dst, `,"prepare":`...)
		dst, ok = appendTransactionOperations(dst, req.Prepare)
	}
	if ok && req.CommitTicket != "" {
		dst = append(dst, `,"commitTicket":`...)
		dst, ok = feAppendString(dst, req.CommitTicket)
	}
	return append(dst, '}'), ok
}

func appendTransactionOperations(dst []byte, ops []TransactionOperation) ([]byte, bool) {
	if ops == nil {
		return append(dst, "null"...), true
	}
	dst = append(dst, '[')
	var ok bool
	for i := range ops {
		if i > 0 {
			dst = append(dst, ',')
		}
		if dst, ok = appendTransactionOperation(dst, &ops[i]); !ok {
			return dst, false
		}
	}
	return append(dst, ']'), true
}

func appendTransactionOperation(dst []byte, op *TransactionOperation) ([]byte, bool) {
	dst = append(dst, `{"op":`...)
	dst, ok := feAppendString(dst, string(op.Op))
	if ok {
		dst = append(dst, `,"collection":`...)
		dst, ok = feAppendString(dst, op.Collection)
	}
	if ok && op.ID != "" {
		dst = append(dst, `,"id":`...)
		dst, ok = feAppendString(dst, op.ID)
	}
	if ok && op.Data != nil {
		dst = append(dst, `,"data":`...)
		dst, ok = feAppendAny(dst, op.Data, 0)
	}
	if ok && op.IfExists {
		dst = append(dst, `,"ifExists":true`...)
	}
	if ok && op.IfUpdatedAt != "" {
		dst = append(dst, `,"ifUpdatedAt":`...)
		dst, ok = feAppendString(dst, op.IfUpdatedAt)
	}
	return append(dst, '}'), ok
}

func appendFloats(dst []byte, values []float64) ([]byte, bool) {
	if values == nil {
		return append(dst, "null"...), true
	}
	dst = append(dst, '[')
	var ok bool
	for i, value := range values {
		if i > 0 {
			dst = append(dst, ',')
		}
		if dst, ok = feAppendFloat(dst, value, 64); !ok {
			return dst, false
		}
	}
	return append(dst, ']'), true
}

func appendVectorSearchRequest(dst []byte, req *VectorSearchRequest) ([]byte, bool) {
	dst = append(dst, `{"field":`...)
	dst, ok := feAppendString(dst, req.Field)
	if !ok {
		return dst, false
	}
	dst = append(dst, `,"vector":`...)
	if dst, ok = appendFloats(dst, req.Vector); !ok {
		return dst, false
	}
	if req.Where != nil {
		out, err := req.Where.AppendJSON(append(dst, `,"where":`...))
		if err != nil {
			return dst, false
		}
		dst = out
	}
	if req.Limit != nil {
		dst = strconv.AppendInt(append(dst, `,"limit":`...), int64(*req.Limit), 10)
	}
	return append(dst, '}'), true
}

func appendSearchRequest(dst []byte, req *SearchRequest) ([]byte, bool) {
	dst = append(dst, `{"query":`...)
	dst, ok := feAppendString(dst, req.Query)
	if !ok {
		return dst, false
	}
	if req.Limit != nil {
		dst = strconv.AppendInt(append(dst, `,"limit":`...), int64(*req.Limit), 10)
	}
	if req.Offset != nil {
		dst = strconv.AppendInt(append(dst, `,"offset":`...), int64(*req.Offset), 10)
	}
	if req.Where != nil {
		out, err := req.Where.AppendJSON(append(dst, `,"where":`...))
		if err != nil {
			return dst, false
		}
		dst = out
	}
	if len(req.Include) > 0 {
		out, err := appendIncludeSpecs(append(dst, `,"include":`...), req.Include)
		if err != nil {
			return dst, false
		}
		dst = out
	}
	if len(req.Select) > 0 {
		if dst, ok = feAppendStrings(append(dst, `,"select":`...), req.Select); !ok {
			return dst, false
		}
	}
	if req.IncludeTotal != nil {
		dst = strconv.AppendBool(append(dst, `,"includeTotal":`...), *req.IncludeTotal)
	}
	if req.Match != "" {
		if dst, ok = feAppendString(append(dst, `,"match":`...), string(req.Match)); !ok {
			return dst, false
		}
	}
	if len(req.Languages) > 0 {
		dst = append(dst, `,"languages":[`...)
		for i, language := range req.Languages {
			if i > 0 {
				dst = append(dst, ',')
			}
			if dst, ok = feAppendString(dst, string(language)); !ok {
				return dst, false
			}
		}
		dst = append(dst, ']')
	}
	if req.Scores {
		dst = append(dst, `,"scores":true`...)
	}
	if req.IDsOnly {
		dst = append(dst, `,"idsOnly":true`...)
	}
	if req.Vector != nil {
		if dst, ok = feAppendString(append(dst, `,"vector":{"field":`...), req.Vector.Field); !ok {
			return dst, false
		}
		if dst, ok = appendFloats(append(dst, `,"vector":`...), req.Vector.Vector); !ok {
			return dst, false
		}
		dst = append(dst, '}')
	}
	return append(dst, '}'), true
}
