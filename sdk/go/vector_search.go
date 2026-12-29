package terrascale

import (
	"context"
	"math"
	"net/http"
	"strconv"
)

const (
	VectorSearchMaxLimit      = 1000
	VectorSearchMaxDimensions = 4096
	VectorSearchDefaultLimit  = 10
)

type VectorSearchOptions struct {
	Where *FilterNode
	Limit *int
}

type VectorSearchRequest struct {
	Field  string      `json:"field"`
	Vector []float64   `json:"vector"`
	Where  *FilterNode `json:"where,omitempty"`
	Limit  *int        `json:"limit,omitempty"`
}

type VectorSearchHit struct {
	ID    string  `json:"id"`
	Score float64 `json:"score"`
}

type VectorSearchResponse struct {
	Items []VectorSearchHit `json:"items"`
}

func (c *Collection[T]) VectorSearch(ctx context.Context, field string, vector []float64, opts *VectorSearchOptions) (*VectorSearchResponse, error) {
	if trimJSSpace(field) == "" {
		return nil, validationError("field must be a non-empty field name.")
	}
	if len(vector) == 0 {
		return nil, validationError("vector must be a non-empty array of numbers.")
	}
	if len(vector) > VectorSearchMaxDimensions {
		return nil, validationError("vector must contain at most " + strconv.Itoa(VectorSearchMaxDimensions) + " dimensions.")
	}
	for _, v := range vector {
		if math.IsNaN(v) || math.IsInf(v, 0) {
			return nil, validationError("vector must contain only finite numbers.")
		}
	}
	req := &VectorSearchRequest{Field: field, Vector: append([]float64(nil), vector...)}
	if opts != nil {
		if opts.Limit != nil && (*opts.Limit < 1 || *opts.Limit > VectorSearchMaxLimit) {
			return nil, validationError("limit must be an integer between 1 and " + strconv.Itoa(VectorSearchMaxLimit) + ".")
		}
		req.Where = cloneFilterPtr(opts.Where)
		if opts.Limit != nil {
			req.Limit = Int(*opts.Limit)
		}
	}
	path, err := c.ref.sub("vector-search")
	if err != nil {
		return nil, err
	}
	out, err := fetchJSON[VectorSearchResponse](ctx, c.ref.t, &call{method: http.MethodPost, path: path, json: req, idem: true})
	if err != nil {
		return nil, err
	}
	if out.Items == nil {
		out.Items = []VectorSearchHit{}
	}
	return out, nil
}
