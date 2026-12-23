package terrascale

import (
	"errors"
	"net/http"
	"strings"
)

const maxRedirects = 10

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

func guardRedirects(client *http.Client) *http.Client {
	if client == nil {
		client = sharedHTTPClient()
	}
	guarded := *client
	next := client.CheckRedirect
	guarded.CheckRedirect = func(req *http.Request, via []*http.Request) error {
		first := via[0]
		if isWrite(first.Method, first.URL.Path) {
			return http.ErrUseLastResponse
		}
		if !strings.EqualFold(req.URL.Hostname(), first.URL.Hostname()) {
			req.Header.Del("Authorization")
		}
		if next != nil {
			return next(req, via)
		}
		if len(via) >= maxRedirects {
			return errors.New("stopped after 10 redirects")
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
	return NewSdkError(KindHTTP, CodeRedirected, message, resp.StatusCode, nil)
}
