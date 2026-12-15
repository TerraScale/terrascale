package terrascale

import (
	"context"
	"math"
	"net/http"
	"strconv"
	"strings"
)

const VectorSearchMaxLimit = 100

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
	if strings.TrimSpace(field) == "" {
		return nil, validationError("field must be a non-empty field name.")
	}
	if len(vector) == 0 {
		return nil, validationError("vector must be a non-empty array of numbers.")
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
		req.Where = opts.Where
		req.Limit = opts.Limit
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
