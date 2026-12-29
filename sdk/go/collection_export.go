package terrascale

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"errors"
	"io"
	"iter"
	"net/http"
	"strconv"
	"unicode/utf8"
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
	obj, err := newDownloadedObject(c.name, resp, nil)
	if err != nil {
		return nil, err
	}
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
		where, err := canonicalFilterParam(opts.Where)
		if err != nil {
			return nil, err
		}
		q.add("where", where)
	}
	if len(opts.Sort) > 0 {
		sortStr, ok := shorthandSortParam(opts.Sort)
		if !ok {
			return nil, validationError("Exports require plain field sort specifications.")
		}
		q.add("sort", sortStr)
	}
	q.add("select", joinComma(opts.Select))
	q.addInt("limit", opts.Limit)
	return q, nil
}

func (e *DownloadedExport) Documents(ctx context.Context) iter.Seq2[*StoredDocument[Document], error] {
	return DecodeExport[Document](ctx, e)
}

func DecodeExport[T any](ctx context.Context, e *DownloadedExport) iter.Seq2[*StoredDocument[T], error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(*StoredDocument[T], error) bool) {
		if e == nil || e.Body == nil {
			yield(nil, NewSdkError(KindParse, "incomplete_export", "The export stream is empty or closed.", 0, nil))
			return
		}
		defer e.Close()
		if e.Format == ExportJSON {
			decodeExportJSON[T](ctx, e.Body, yield)
			return
		}
		decodeExportNdjson[T](ctx, e.Body, yield)
	}
}

func decodeExportJSON[T any](ctx context.Context, r io.Reader, yield func(*StoredDocument[T], error) bool) {
	dec := json.NewDecoder(r)
	tok, err := dec.Token()
	if err != nil {
		yield(nil, classifyExportReadError(ctx, err))
		return
	}
	delim, ok := tok.(json.Delim)
	if !ok || delim != '[' {
		yield(nil, NewSdkError(KindParse, CodeInvalidJSON, "Expected a JSON array export stream.", 0, nil))
		return
	}
	for dec.More() {
		if err := ctx.Err(); err != nil {
			yield(nil, contextError(ctx, err))
			return
		}
		var raw json.RawMessage
		if err := dec.Decode(&raw); err != nil {
			yield(nil, classifyExportReadError(ctx, err))
			return
		}
		var doc StoredDocument[T]
		if err := unmarshalExact(raw, &doc); err != nil {
			yield(nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse JSON export document: "+err.Error(), 0, err))
			return
		}
		if !yield(&doc, nil) {
			return
		}
	}
	if _, err := dec.Token(); err != nil {
		yield(nil, classifyExportReadError(ctx, err))
		return
	}
	if _, err := dec.Token(); err != io.EOF {
		yield(nil, NewSdkError(KindParse, "incomplete_export", "Unexpected trailing content after JSON export array.", 0, nil))
	}
}

func decodeExportNdjson[T any](ctx context.Context, r io.Reader, yield func(*StoredDocument[T], error) bool) {
	br := bufio.NewReaderSize(r, 64<<10)
	for {
		if err := ctx.Err(); err != nil {
			yield(nil, contextError(ctx, err))
			return
		}
		line, complete, err := readBoundedLine(br, databaseExportMaxLineBytes)
		if err != nil {
			if errors.Is(err, errLineTooLong) {
				yield(nil, NewSdkError(KindParse, "incomplete_export", "An export line exceeded the maximum allowed size.", 0, nil))
				return
			}
			if err != io.EOF {
				yield(nil, classifyExportReadError(ctx, err))
				return
			}
		}
		if len(line) > 0 && !isBlankJSON(bytes.TrimSuffix(line, []byte{'\r'})) {
			if !utf8.Valid(line) {
				yield(nil, NewSdkError(KindParse, "incomplete_export", "The export stream contained invalid UTF-8.", 0, nil))
				return
			}
			var doc StoredDocument[T]
			if unmarshalErr := unmarshalExact(line, &doc); unmarshalErr != nil {
				yield(nil, NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse NDJSON export document: "+unmarshalErr.Error(), 0, unmarshalErr))
				return
			}
			if !yield(&doc, nil) {
				return
			}
		}
		if err == io.EOF || !complete {
			return
		}
	}
}

func classifyExportReadError(ctx context.Context, err error) error {
	if sdkErr, ok := AsSdkError(err); ok {
		return sdkErr
	}
	if ctx.Err() != nil {
		return contextError(ctx, err)
	}
	var syntaxErr *json.SyntaxError
	if errors.As(err, &syntaxErr) || errors.Is(err, io.ErrUnexpectedEOF) {
		return NewSdkError(KindParse, CodeInvalidJSON, "Failed to parse export stream: "+err.Error(), 0, err)
	}
	return networkError(err)
}
