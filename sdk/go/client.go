package terrascale

import (
	"context"
	"net/http"
	"net/url"
	"strings"
	"time"
)

type ClientOptions struct {
	URL                 string
	FilesURL            string
	RegionURLs          map[string]string
	APIKey              string
	Token               string
	TokenProvider       TokenProvider
	HTTPClient          *http.Client
	Headers             http.Header
	Timeout             time.Duration
	ConnectTimeout      time.Duration
	ProgressTimeout     time.Duration
	BookmarkTTL         time.Duration
	ConnMaxLifetime     time.Duration
	MaxAttempts         int
	Bookmark            string
	ForwardBookmarks    *bool
	AutoBatch           *bool
	RecoverTransactions bool
	Now                 func() time.Time
	ReadBatching        *ReadBatchingOptions
	ReadCache           *ReadCacheOptions
	Diagnostics         *ReadDiagnosticsOptions
}

type Client struct {
	t *transport
}

func NewClient(opts ClientOptions) (*Client, error) {
	raw := strings.TrimSpace(opts.URL)
	if raw == "" {
		return nil, validationError("ClientOptions.URL must not be empty.")
	}
	parsed, err := url.Parse(raw)
	if err != nil || (parsed.Scheme != "http" && parsed.Scheme != "https") || parsed.Host == "" {
		return nil, validationError("ClientOptions.URL must be an absolute http or https URL.")
	}
	filesRoot, err := resolveFilesURL(raw, parsed, opts.FilesURL)
	if err != nil {
		return nil, err
	}
	apiKey := newCredential(opts.APIKey)
	if apiKey != nil && apiKey.err != nil {
		return nil, apiKey.err
	}
	tokenCred := newCredential(opts.Token)
	if tokenCred != nil && tokenCred.err != nil {
		return nil, tokenCred.err
	}
	forward := true
	if opts.ForwardBookmarks != nil {
		forward = *opts.ForwardBookmarks
	}
	autoBatch := true
	if opts.AutoBatch != nil {
		autoBatch = *opts.AutoBatch
	}
	cfg := newTransportConfig(transportSettings{
		root:                raw,
		filesRoot:           filesRoot,
		regionURLs:          opts.RegionURLs,
		client:              opts.HTTPClient,
		headers:             opts.Headers,
		timeout:             opts.Timeout,
		connectTimeout:      opts.ConnectTimeout,
		progressTimeout:     opts.ProgressTimeout,
		bookmarkTTL:         opts.BookmarkTTL,
		connMaxLifetime:     opts.ConnMaxLifetime,
		attempts:            opts.MaxAttempts,
		forwardBookmarks:    forward,
		autoBatch:           autoBatch,
		recoverTransactions: opts.RecoverTransactions,
		now:                 opts.Now,
	})
	if cfg.headerErr != nil {
		return nil, cfg.headerErr
	}
	t := newTransport(cfg, opts.Token, apiKey, newTokenSource(opts.TokenProvider), opts.Bookmark)
	batchEnabled := opts.ReadBatching != nil && (opts.ReadBatching.Enabled == nil || *opts.ReadBatching.Enabled)
	cacheEnabled := opts.ReadCache != nil && opts.ReadCache.Enabled
	if opts.Diagnostics != nil || batchEnabled || cacheEnabled {
		var diagOpts ReadDiagnosticsOptions
		if opts.Diagnostics != nil {
			diagOpts = *opts.Diagnostics
		}
		diag := newReadDiagnostics(diagOpts)
		t.diagnostics = diag
		t.inFlight = newInFlightReads(diag)
		t.readCache = newReadCache(opts.ReadCache, diag)
		if batchEnabled {
			t.readBatcher = newReadBatcher(opts.ReadBatching, diag)
		}
	}
	return &Client{t: t}, nil
}

func (c *Client) Close() error {
	if c.t.queueBatcher != nil {
		c.t.queueBatcher.close()
	}
	return nil
}

func (c *Client) URL() string {
	return c.t.cfg.root
}

func (c *Client) FilesURL() string {
	return c.t.cfg.filesRoot
}

func (c *Client) Token() string {
	return c.t.tokenValue()
}

func (c *Client) SetToken(token string) {
	c.t.setToken(token)
}

func (c *Client) WithToken(token string) *Client {
	return &Client{t: c.t.withToken(token)}
}

func (c *Client) WithHeaders(headers http.Header) *Client {
	return &Client{t: c.t.withHeaders(headers)}
}

func (c *Client) WithRequestOptions(opts RequestOptions) *Client {
	return &Client{t: c.t.withRequestOptions(opts)}
}

func (c *Client) Bookmark() string {
	return c.t.bookmark.Get()
}

func (c *Client) SetBookmark(bookmark string) {
	c.t.bookmark.Set(bookmark)
}

func (c *Client) ObserveBookmark(bookmark string) bool {
	return c.t.bookmark.Observe(bookmark)
}

func (c *Client) CausalBookmark() *CausalBookmark {
	return c.t.bookmark
}

func (c *Client) LastBookmarkStatus() string {
	return c.t.lastBookmarkStatusValue()
}

func (c *Client) ReadDiagnostics() ReadDiagnosticsSnapshot {
	return c.t.diagnostics.snapshot()
}

func (c *Client) ResetReadDiagnostics() {
	c.t.diagnostics.reset()
}

func (c *Client) FlushReadBatches() {
	c.t.readBatcher.flush()
}

func (c *Client) ClearReadCache(ctx context.Context) error {
	return c.t.readCache.clear(ctx)
}
