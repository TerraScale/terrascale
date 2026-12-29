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

const (
	DatabaseExportMaxPageSize  = 50000
	databaseExportMaxLineBytes = 16 << 20
)

var errLineTooLong = errors.New("terrascale: line exceeds limit")

type DatabaseExportOptions struct {
	PageSize int
}

type ExportedDocument struct {
	Collection string   `json:"collection"`
	ID         string   `json:"id"`
	CreatedAt  string   `json:"createdAt"`
	UpdatedAt  string   `json:"updatedAt"`
	Data       Document `json:"data"`
}

func incompleteExportError() *SdkError {
	return NewSdkError(KindParse, "incomplete_export", "The database export was incomplete or malformed.", 0, nil)
}

func readBoundedLine(br *bufio.Reader, maxBytes int) ([]byte, bool, error) {
	var line []byte
	for {
		frag, err := br.ReadSlice('\n')
		if len(frag) > 0 {
			if err == nil {
				frag = frag[:len(frag)-1]
			}
			if len(line)+len(frag) > maxBytes {
				return nil, false, errLineTooLong
			}
			if len(line) == 0 && err != bufio.ErrBufferFull {
				line = frag
			} else {
				line = append(line, frag...)
			}
		}
		if err == bufio.ErrBufferFull {
			continue
		}
		if err == nil {
			return line, true, nil
		}
		return line, false, err
	}
}

func parseExactInt64(raw json.RawMessage) (int64, bool) {
	trimmed := bytes.TrimSpace(raw)
	if !integerLiteral(trimmed) {
		return 0, false
	}
	n, err := strconv.ParseInt(string(trimmed), 10, 64)
	return n, err == nil
}

func parseStrictString(raw json.RawMessage) (string, bool) {
	if firstJSONByte(raw) != '"' {
		return "", false
	}
	var s string
	if err := json.Unmarshal(raw, &s); err != nil {
		return "", false
	}
	return s, true
}

func parseExportLine(line []byte, count, limit int) (*ExportedDocument, bool, string, bool) {
	if len(line) == 0 || !utf8.Valid(line) {
		return nil, false, "", false
	}
	if firstJSONByte(line) != '{' {
		return nil, false, "", false
	}
	var obj map[string]json.RawMessage
	if err := json.Unmarshal(line, &obj); err != nil {
		return nil, false, "", false
	}
	if endRaw, hasEnd := obj["end"]; hasEnd && bytes.Equal(bytes.TrimSpace(endRaw), []byte("true")) {
		docsRaw, hasDocs := obj["documents"]
		if !hasDocs {
			return nil, false, "", false
		}
		docCount, ok := parseExactInt64(docsRaw)
		if !ok || docCount != int64(count) {
			return nil, false, "", false
		}
		nextCursor := ""
		if nextRaw, hasNext := obj["nextCursor"]; hasNext {
			next, ok := parseStrictString(nextRaw)
			if !ok || next == "" || count == 0 {
				return nil, false, "", false
			}
			nextCursor = next
		}
		return nil, true, nextCursor, true
	}
	if count >= limit {
		return nil, false, "", false
	}
	collection, ok := parseStrictString(obj["collection"])
	if !ok {
		return nil, false, "", false
	}
	id, ok := parseStrictString(obj["id"])
	if !ok {
		return nil, false, "", false
	}
	createdAt, ok := parseStrictString(obj["createdAt"])
	if !ok {
		return nil, false, "", false
	}
	updatedAt, ok := parseStrictString(obj["updatedAt"])
	if !ok {
		return nil, false, "", false
	}
	dataRaw, hasData := obj["data"]
	if !hasData || firstJSONByte(dataRaw) != '{' {
		return nil, false, "", false
	}
	var data Document
	if err := unmarshalExact(dataRaw, &data); err != nil {
		return nil, false, "", false
	}
	return &ExportedDocument{
		Collection: collection,
		ID:         id,
		CreatedAt:  createdAt,
		UpdatedAt:  updatedAt,
		Data:       data,
	}, false, "", true
}

func (db *Database) StreamDocuments(ctx context.Context, opts *DatabaseExportOptions) iter.Seq2[*ExportedDocument, error] {
	if ctx == nil {
		ctx = context.Background()
	}
	return func(yield func(*ExportedDocument, error) bool) {
		limit := DatabaseExportMaxPageSize
		if opts != nil && opts.PageSize != 0 {
			limit = opts.PageSize
		}
		if limit < 1 || limit > DatabaseExportMaxPageSize {
			yield(nil, validationError("pageSize must be an integer between 1 and "+strconv.Itoa(DatabaseExportMaxPageSize)+"."))
			return
		}
		path, err := db.path("export")
		if err != nil {
			yield(nil, err)
			return
		}
		seen := make(map[string]struct{})
		cursor := ""
		for {
			if err := ctx.Err(); err != nil {
				yield(nil, contextError(ctx, err))
				return
			}
			q := &queryParams{pairs: make([]string, 0, 4)}
			q.add("limit", strconv.Itoa(limit))
			q.add("cursor", cursor)
			resp, err := db.t.stream(ctx, &call{
				method: http.MethodGet,
				path:   path,
				query:  q,
				accept: mediaNdjson,
				long:   true,
			})
			if err != nil {
				yield(nil, err)
				return
			}
			nextCursor, stopped, pageErr := streamExportPage(ctx, resp.Body, limit, yield)
			resp.Body.Close()
			if pageErr != nil {
				yield(nil, pageErr)
				return
			}
			if stopped || nextCursor == "" {
				return
			}
			if _, dup := seen[nextCursor]; dup {
				yield(nil, NewSdkError(KindParse, CodeInvalidCursor, "The server returned cursor "+strconv.Quote(nextCursor)+" a second time; the export stream stopped instead of looping.", 0, nil))
				return
			}
			seen[nextCursor] = struct{}{}
			cursor = nextCursor
		}
	}
}

func streamExportPage(ctx context.Context, body io.Reader, limit int, yield func(*ExportedDocument, error) bool) (string, bool, error) {
	if body == nil || body == http.NoBody {
		return "", false, incompleteExportError()
	}
	br := bufio.NewReaderSize(body, 64<<10)
	ended := false
	count := 0
	nextCursor := ""
	for {
		line, complete, err := readBoundedLine(br, databaseExportMaxLineBytes)
		if err != nil {
			if errors.Is(err, errLineTooLong) {
				return "", false, incompleteExportError()
			}
			if err == io.EOF {
				if !ended || len(line) != 0 {
					return "", false, incompleteExportError()
				}
				return nextCursor, false, nil
			}
			if sdkErr, ok := AsSdkError(err); ok {
				return "", false, sdkErr
			}
			if ctx.Err() != nil {
				return "", false, contextError(ctx, ctx.Err())
			}
			return "", false, networkError(err)
		}
		if !complete {
			return "", false, incompleteExportError()
		}
		if err := ctx.Err(); err != nil {
			return "", false, contextError(ctx, err)
		}
		if ended {
			return "", false, incompleteExportError()
		}
		doc, isSentinel, next, ok := parseExportLine(line, count, limit)
		if !ok {
			return "", false, incompleteExportError()
		}
		if isSentinel {
			ended = true
			nextCursor = next
			continue
		}
		count++
		if !yield(doc, nil) {
			return "", true, nil
		}
	}
}
