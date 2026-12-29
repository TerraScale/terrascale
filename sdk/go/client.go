package terrascale

import (
	"net/http"
	"net/url"
	"strings"
	"time"
)

type ClientOptions struct {
	URL              string
	FilesURL         string
	RegionURLs       map[string]string
	APIKey           string
	Token            string
	TokenProvider    TokenProvider
	HTTPClient       *http.Client
	Headers          http.Header
	Timeout          time.Duration
	MaxAttempts      int
	Bookmark         string
	ForwardBookmarks *bool
	AutoBatch        *bool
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
	forward := true
	if opts.ForwardBookmarks != nil {
		forward = *opts.ForwardBookmarks
	}
	autoBatch := true
	if opts.AutoBatch != nil {
		autoBatch = *opts.AutoBatch
	}
	cfg := newTransportConfig(raw, filesRoot, opts.RegionURLs, opts.HTTPClient, opts.Headers, opts.Timeout, opts.MaxAttempts, forward, autoBatch)
	if cfg.headerErr != nil {
		return nil, cfg.headerErr
	}
	return &Client{t: newTransport(cfg, opts.Token, newCredential(opts.APIKey), newTokenSource(opts.TokenProvider), opts.Bookmark)}, nil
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
