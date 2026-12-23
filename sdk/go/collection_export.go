package terrascale

import (
	"context"
	"net/http"
	"strconv"
)

type ExportFormat string

const (
	ExportNdjson ExportFormat = "ndjson"
	ExportJSON   ExportFormat = "json"
)

const CollectionExportMaxLimit = 50000

const mediaNdjson = "application/x-ndjson"

type ExportOptions struct {
	Format ExportFormat
	Where  *FilterNode
	Sort   []SortSpec
	Select []string
	Limit  *int
}

type DownloadedExport struct {
	DownloadedObject
	Collection string
	Format     ExportFormat
	FileName   string
}

func (c *Collection[T]) Export(ctx context.Context, opts *ExportOptions) (*DownloadedExport, error) {
	format := ExportNdjson
	if opts != nil {
		switch opts.Format {
		case "", ExportNdjson:
		case ExportJSON:
			format = ExportJSON
		default:
			return nil, validationError("format must be ndjson or json.")
		}
		if opts.Limit != nil && (*opts.Limit < 1 || *opts.Limit > CollectionExportMaxLimit) {
			return nil, validationError("limit must be between 1 and " + strconv.Itoa(CollectionExportMaxLimit) + ".")
		}
	}
	path, err := c.ref.sub("export")
	if err != nil {
		return nil, err
	}
	query, err := exportQuery(opts, format)
	if err != nil {
		return nil, err
	}
	cl := &call{method: http.MethodGet, path: path, query: query, accept: mediaNdjson, long: true}
	if format == ExportJSON {
		cl.accept = mediaJSON
	}
	resp, err := c.ref.t.stream(ctx, cl)
	if err != nil {
		return nil, err
	}
	obj := newDownloadedObject(c.name, resp)
	name := backupFileName(headerValue(resp.Header, canonContentDisposition))
	return &DownloadedExport{DownloadedObject: *obj, Collection: c.name, Format: format, FileName: name}, nil
}

func exportQuery(opts *ExportOptions, format ExportFormat) (*queryParams, error) {
	q := &queryParams{pairs: make([]string, 0, 10)}
	q.add("format", string(format))
	if opts == nil {
		return q, nil
	}
	if opts.Where != nil {
		where, err := filterParam(opts.Where)
		if err != nil {
			return nil, err
		}
		q.add("where", where)
	}
	for i := range opts.Sort {
		if opts.Sort[i].Expr != nil {
			return nil, validationError("Exports cannot sort by an expression.")
		}
	}
	q.add("sort", sortParam(opts.Sort))
	q.add("select", joinComma(opts.Select))
	q.addInt("limit", opts.Limit)
	return q, nil
}
