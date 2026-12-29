package terrascale

import (
	"errors"
	"net/http"
	"net/url"
	"strings"
)

const maxRedirects = 50

var readPostSuffixes = [...]string{"/query", "/search", "/vector-search", "/aggregate", "/live", "/database-directory/resolve", "/projects/invites/preview"}

func isWrite(method, path string) bool {
	switch method {
	case http.MethodGet, http.MethodHead:
		return false
	case http.MethodPost:
		for _, suffix := range readPostSuffixes {
			if strings.HasSuffix(path, suffix) {
				return false
			}
		}
	}
	return true
}

func isRedirect(status int) bool {
	switch status {
	case http.StatusMovedPermanently, http.StatusFound, http.StatusSeeOther, http.StatusTemporaryRedirect, http.StatusPermanentRedirect:
		return true
	}
	return false
}

func effectivePort(u *url.URL) string {
	if port := u.Port(); port != "" {
		return port
	}
	switch strings.ToLower(u.Scheme) {
	case "http":
		return "80"
	case "https":
		return "443"
	}
	return ""
}

func sameOrigin(a, b *url.URL) bool {
	if a == nil || b == nil {
		return false
	}
	return strings.EqualFold(a.Scheme, b.Scheme) &&
		strings.EqualFold(a.Hostname(), b.Hostname()) &&
		effectivePort(a) == effectivePort(b)
}

func guardRedirects(client *http.Client) *http.Client {
	if client == nil {
		client = sharedHTTPClient()
	}
	guarded := *client
	next := client.CheckRedirect
	guarded.CheckRedirect = func(req *http.Request, via []*http.Request) error {
		first := via[0]
		prev := via[len(via)-1]
		if isWrite(first.Method, first.URL.Path) {
			return http.ErrUseLastResponse
		}
		if (strings.EqualFold(prev.URL.Scheme, "https") || strings.EqualFold(first.URL.Scheme, "https")) && strings.EqualFold(req.URL.Scheme, "http") {
			req.Header.Del("Authorization")
			return errors.New("redirect downgrade from https to http blocked")
		}
		if !sameOrigin(req.URL, first.URL) || !sameOrigin(req.URL, prev.URL) {
			req.Header.Del("Authorization")
		}
		if next != nil {
			return next(req, via)
		}
		if len(via) >= maxRedirects {
			return errors.New("stopped after 50 redirects")
		}
		return nil
	}
	return &guarded
}

func redirectError(resp *http.Response, path string) *SdkError {
	message := "This address redirects to another address. Use the final address as the base URL."
	if target, err := resp.Location(); err == nil && target.Host != "" {
		base := target.Scheme + "://" + target.Host
		if prefix, ok := strings.CutSuffix(target.EscapedPath(), path); ok {
			base += prefix
		}
		message = "This address redirects to " + base + ". Use that as the base URL."
	}
	err := NewSdkError(KindHTTP, CodeRedirected, message, resp.StatusCode, nil)
	if values := resp.Header[canonRequestID]; len(values) > 0 {
		err.RequestID = values[0]
	}
	return err
}
