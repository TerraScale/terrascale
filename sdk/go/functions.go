package terrascale

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"mime/multipart"
	"net/http"
	"net/textproto"
	"strconv"
	"strings"
)

type FunctionsClient struct {
	t *transport
}

func (c *Client) Functions() *FunctionsClient {
	return &FunctionsClient{t: c.t}
}

var quoteEscaper = strings.NewReplacer("\\", "\\\\", `"`, `\"`)

func escapeQuotes(s string) string {
	return quoteEscaper.Replace(s)
}

func functionEnv(environment string) string {
	if environment == "" {
		return DefaultFunctionEnvironment
	}
	return environment
}

func functionLimit(limit int) (string, error) {
	if limit == 0 {
		return "50", nil
	}
	if limit < 1 || limit > 200 {
		return "", validationError("limit must be between 1 and 200.")
	}
	return strconv.Itoa(limit), nil
}

func pageOptionsLimit(opts *PageOptions) (string, string, error) {
	cursor := ""
	rawLimit := 0
	if opts != nil {
		cursor = opts.Cursor
		if opts.Limit != nil {
			rawLimit = *opts.Limit
			if rawLimit < 1 || rawLimit > 200 {
				return "", "", validationError("limit must be between 1 and 200.")
			}
		}
	}
	limit, err := functionLimit(rawLimit)
	if err != nil {
		return "", "", err
	}
	return cursor, limit, nil
}

func (f *FunctionsClient) List(ctx context.Context, projectID string, opts *FunctionListOptions) (*Page[FunctionSummary], error) {
	path, err := pathOf("projects", projectID, "functions")
	if err != nil {
		return nil, err
	}
	var q queryParams
	rawLimit := 0
	if opts != nil {
		q.add("health", string(opts.Health))
		q.add("trigger", string(opts.Trigger))
		q.add("q", opts.Query)
		q.add("database", opts.Database)
		if opts.IncludeDeleted {
			q.add("includeDeleted", "true")
		}
		q.add("cursor", opts.Cursor)
		rawLimit = opts.Limit
	}
	limit, err := functionLimit(rawLimit)
	if err != nil {
		return nil, err
	}
	q.add("limit", limit)
	return fetchPage[FunctionSummary](ctx, f.t, &call{method: http.MethodGet, path: path, query: &q}, "items")
}

func (f *FunctionsClient) Create(ctx context.Context, projectID string, req CreateFunctionRequest) (*FunctionDetail, error) {
	path, err := pathOf("projects", projectID, "functions")
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionDetail](ctx, f.t, &call{method: http.MethodPost, path: path, json: req})
}

func (f *FunctionsClient) Get(ctx context.Context, projectID, fn string) (*FunctionDetail, error) {
	path, err := pathOf("projects", projectID, "functions", fn)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionDetail](ctx, f.t, &call{method: http.MethodGet, path: path})
}

func (f *FunctionsClient) Update(ctx context.Context, projectID, fn string, req UpdateFunctionRequest) (*FunctionDetail, error) {
	path, err := pathOf("projects", projectID, "functions", fn)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionDetail](ctx, f.t, &call{method: http.MethodPatch, path: path, json: req})
}

func (f *FunctionsClient) Delete(ctx context.Context, projectID, fn string) (*FunctionSummary, error) {
	path, err := pathOf("projects", projectID, "functions", fn)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionSummary](ctx, f.t, &call{method: http.MethodDelete, path: path, idem: true})
}

func (f *FunctionsClient) Restore(ctx context.Context, projectID, fn string) (*FunctionDetail, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "restore")
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionDetail](ctx, f.t, &call{method: http.MethodPost, path: path})
}

func (f *FunctionsClient) ListVersions(ctx context.Context, projectID, fn string, opts *PageOptions) (*Page[FunctionVersionSummary], error) {
	path, err := pathOf("projects", projectID, "functions", fn, "versions")
	if err != nil {
		return nil, err
	}
	cursor, limit, err := pageOptionsLimit(opts)
	if err != nil {
		return nil, err
	}
	var q queryParams
	q.add("cursor", cursor)
	q.add("limit", limit)
	return fetchPage[FunctionVersionSummary](ctx, f.t, &call{method: http.MethodGet, path: path, query: &q}, "items")
}

func (f *FunctionsClient) UploadVersion(ctx context.Context, projectID, fn string, upload FunctionVersionUpload) (*FunctionVersionDetail, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "versions")
	if err != nil {
		return nil, err
	}
	body, contentType, err := encodeFunctionUpload(upload)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionVersionDetail](ctx, f.t, &call{
		method:        http.MethodPost,
		path:          path,
		body:          bytes.NewReader(body),
		contentLength: int64(len(body)),
		contentType:   contentType,
	})
}

func encodeFunctionUpload(upload FunctionVersionUpload) ([]byte, string, error) {
	var buf bytes.Buffer
	mw := multipart.NewWriter(&buf)
	if err := writeMultipartPart(mw, "manifest", "manifest.json", "application/json", "", upload.Manifest); err != nil {
		return nil, "", invalidRequestError("Failed to encode manifest part: "+err.Error(), err)
	}
	if len(upload.Sources) > 0 {
		if err := writeMultipartPart(mw, "sources", "sources.tar.zst", "application/zstd", "", upload.Sources); err != nil {
			return nil, "", invalidRequestError("Failed to encode sources part: "+err.Error(), err)
		}
	}
	for _, part := range upload.Build {
		mediaType := part.MediaType
		if mediaType == "" {
			mediaType = "application/octet-stream"
		}
		if err := writeMultipartPart(mw, "build/"+part.Name, part.Name, mediaType, string(part.Role), part.Bytes); err != nil {
			return nil, "", invalidRequestError("Failed to encode build part: "+err.Error(), err)
		}
	}
	if upload.Message != "" {
		if err := mw.WriteField("message", upload.Message); err != nil {
			return nil, "", invalidRequestError("Failed to encode message part: "+err.Error(), err)
		}
	}
	if err := mw.Close(); err != nil {
		return nil, "", invalidRequestError("Failed to finalize multipart upload: "+err.Error(), err)
	}
	return buf.Bytes(), mw.FormDataContentType(), nil
}

func writeMultipartPart(mw *multipart.Writer, fieldName, fileName, mediaType, role string, data []byte) error {
	h := make(textproto.MIMEHeader)
	h.Set("Content-Disposition", fmt.Sprintf(`form-data; name="%s"; filename="%s"`, escapeQuotes(fieldName), escapeQuotes(fileName)))
	h.Set("Content-Type", mediaType)
	if role != "" {
		h.Set("X-TerraScale-Role", role)
	}
	pw, err := mw.CreatePart(h)
	if err != nil {
		return err
	}
	_, err = pw.Write(data)
	return err
}

func (f *FunctionsClient) GetVersion(ctx context.Context, projectID, fn, version string) (*FunctionVersionDetail, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "versions", version)
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionVersionDetail](ctx, f.t, &call{method: http.MethodGet, path: path})
}

func (f *FunctionsClient) GetVersionSource(ctx context.Context, projectID, fn, version string) (*FunctionSources, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "versions", version, "source")
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionSources](ctx, f.t, &call{method: http.MethodGet, path: path})
}

func (f *FunctionsClient) GetEnvironment(ctx context.Context, projectID, fn, environment string) (*FunctionEnvironmentState, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "environments", functionEnv(environment))
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionEnvironmentState](ctx, f.t, &call{method: http.MethodGet, path: path})
}

func (f *FunctionsClient) ActivateVersion(ctx context.Context, projectID, fn, environment string, req ActivateFunctionVersionRequest) (*FunctionEnvironmentState, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "environments", functionEnv(environment), "activate")
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionEnvironmentState](ctx, f.t, &call{method: http.MethodPost, path: path, json: req})
}

func (f *FunctionsClient) UpdateEnvironment(ctx context.Context, projectID, fn, environment string, req UpdateFunctionEnvironmentRequest) (*FunctionEnvironmentState, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "environments", functionEnv(environment))
	if err != nil {
		return nil, err
	}
	return fetchJSON[FunctionEnvironmentState](ctx, f.t, &call{method: http.MethodPatch, path: path, json: req})
}

func (f *FunctionsClient) TestHandler(ctx context.Context, projectID, fn, handler string, req TestFunctionRequest) (*FunctionTestResult, error) {
	path, err := pathOf("projects", projectID, "functions", fn, "handlers", handler, "test")
	if err != nil {
		return nil, err
	}
	if req.DryRun == nil {
		req.DryRun = Bool(true)
	}
	return fetchJSON[FunctionTestResult](ctx, f.t, &call{method: http.MethodPost, path: path, json: req})
}

type CallFunctionOptions struct {
	Environment    string
	IdempotencyKey string
}

func (f *FunctionsClient) Call(ctx context.Context, projectID, fn, handler string, args any, opts *CallFunctionOptions) ([]byte, error) {
	var (
		path string
		err  error
	)
	if projectID == "" {
		path, err = pathOf("functions", fn, "handlers", handler, "call")
	} else {
		path, err = pathOf("projects", projectID, "functions", fn, "handlers", handler, "call")
	}
	if err != nil {
		return nil, err
	}
	var q queryParams
	var headers http.Header
	if opts != nil {
		if opts.Environment != "" {
			q.add("environment", opts.Environment)
		}
		if opts.IdempotencyKey != "" {
			headers = make(http.Header, 1)
			headers.Set("Idempotency-Key", opts.IdempotencyKey)
		}
	}
	var payload any = args
	if payload == nil {
		payload = struct{}{}
	}
	var raw json.RawMessage
	if err := f.t.do(ctx, &call{method: http.MethodPost, path: path, query: &q, headers: headers, json: payload}, &raw); err != nil {
		return nil, err
	}
	return raw, nil
}
