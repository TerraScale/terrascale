package ts

import "strings"

type FetchRequest struct {
	URL               string
	Method            string
	Headers           []Header
	SecretHeaders     []Header
	TimeoutMs         int
	ClientCertificate string
	Body              []byte
}

type FetchResponse struct {
	Status  int      `json:"status"`
	Headers []Header `json:"headers"`
	Body    []byte   `json:"-"`
}

func (r *FetchResponse) HeaderGet(name string) string {
	if r == nil {
		return ""
	}
	for _, h := range r.Headers {
		if strings.EqualFold(h[0], name) {
			return h[1]
		}
	}
	return ""
}

type FetchClient struct{}

var Fetch = FetchClient{}

func (FetchClient) Do(req FetchRequest) (*FetchResponse, error) {
	fields := map[string]any{
		"url": req.URL,
	}
	if req.Method != "" {
		fields["method"] = req.Method
	}
	if len(req.Headers) > 0 {
		fields["headers"] = req.Headers
	}
	if len(req.SecretHeaders) > 0 {
		fields["secretHeaders"] = req.SecretHeaders
	}
	if req.TimeoutMs > 0 {
		fields["timeoutMs"] = req.TimeoutMs
	}
	if req.ClientCertificate != "" {
		fields["clientCertificate"] = req.ClientCertificate
	}
	res, body, err := callHost[FetchResponse](ModuleHTTPFetch, withOp("fetch", fields), req.Body)
	if err != nil {
		return nil, err
	}
	res.Body = body
	return &res, nil
}

func (f FetchClient) Get(url string, headers ...Header) (*FetchResponse, error) {
	return f.Do(FetchRequest{URL: url, Method: "GET", Headers: headers})
}

func (f FetchClient) Post(url string, contentType string, body []byte, headers ...Header) (*FetchResponse, error) {
	all := make([]Header, 0, len(headers)+1)
	if contentType != "" {
		all = append(all, Header{"content-type", contentType})
	}
	all = append(all, headers...)
	return f.Do(FetchRequest{URL: url, Method: "POST", Headers: all, Body: body})
}
