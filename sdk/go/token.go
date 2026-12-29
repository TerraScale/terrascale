package terrascale

import (
	"context"
	"errors"
	"net/http"
	"sync"
)

type TokenRequest struct {
	Refresh bool
}

type TokenProvider func(ctx context.Context, req TokenRequest) (string, error)

type tokenCall struct {
	done  chan struct{}
	token string
	err   *SdkError
}

type tokenSource struct {
	provider   TokenProvider
	mu         sync.Mutex
	current    *tokenCall
	refreshing *tokenCall
	last       string
}

func newTokenSource(provider TokenProvider) *tokenSource {
	if provider == nil {
		return nil
	}
	return &tokenSource{provider: provider}
}

func (s *tokenSource) latest() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.last
}

func (s *tokenSource) get(ctx context.Context) (string, *SdkError) {
	s.mu.Lock()
	c := s.refreshing
	if c == nil {
		c = s.current
	}
	if c == nil {
		c = s.start(ctx, false)
		s.current = c
	}
	s.mu.Unlock()
	return s.wait(ctx, c)
}

func (s *tokenSource) refresh(ctx context.Context) (string, *SdkError) {
	s.mu.Lock()
	c := s.refreshing
	if c == nil {
		c = s.start(ctx, true)
		s.refreshing = c
	}
	s.mu.Unlock()
	return s.wait(ctx, c)
}

func (s *tokenSource) start(ctx context.Context, refresh bool) *tokenCall {
	c := &tokenCall{done: make(chan struct{})}
	detached := context.WithoutCancel(ctx)
	go func() {
		token, err := s.ask(detached, refresh)
		s.mu.Lock()
		if err != nil {
			c.err = err
		} else {
			c.token = token
			s.last = token
		}
		if s.current == c {
			s.current = nil
		}
		if s.refreshing == c {
			s.refreshing = nil
		}
		s.mu.Unlock()
		close(c.done)
	}()
	return c
}

func (s *tokenSource) ask(ctx context.Context, refresh bool) (token string, err *SdkError) {
	defer func() {
		if v := recover(); v != nil {
			token, err = "", tokenUnavailable(callbackPanicked("token provider", v))
		}
	}()
	token, cause := s.provider(ctx, TokenRequest{Refresh: refresh})
	if cause != nil {
		return "", tokenUnavailable(cause)
	}
	if token != "" && !validHeaderCredential(token) {
		return "", tokenUnavailable(errors.New("token contains invalid header characters"))
	}
	return token, nil
}

func tokenUnavailable(cause error) *SdkError {
	return NewSdkError(KindNetwork, CodeTokenUnavailable, "The token provider failed: "+cause.Error(), 0, cause)
}

func (s *tokenSource) wait(ctx context.Context, c *tokenCall) (string, *SdkError) {
	select {
	case <-c.done:
		return c.token, c.err
	case <-ctx.Done():
		return "", contextError(ctx, ctx.Err())
	}
}

type bearer struct {
	header   []string
	raw      string
	provided bool
}

func (t *transport) staticToken() string {
	if c := t.token.Load(); c != nil {
		return c.raw
	}
	if t.apiKey != nil && !t.exclusive {
		return t.apiKey.raw
	}
	return ""
}

func (t *transport) bearer(ctx context.Context) (bearer, *SdkError) {
	cred := t.token.Load()
	if t.exclusive {
		if cred == nil {
			return bearer{}, emptyTokenError()
		}
		if cred.err != nil {
			return bearer{}, cred.err
		}
		return bearer{header: cred.header, raw: cred.raw}, nil
	}
	if cred != nil {
		if cred.err != nil {
			return bearer{}, cred.err
		}
		return bearer{header: cred.header, raw: cred.raw}, nil
	}
	if t.source != nil {
		token, err := t.source.get(ctx)
		if err != nil {
			return bearer{}, err
		}
		if token == "" {
			return bearer{provided: true}, nil
		}
		return bearer{header: []string{"Bearer " + token}, raw: token, provided: true}, nil
	}
	if t.apiKey != nil {
		if t.apiKey.err != nil {
			return bearer{}, t.apiKey.err
		}
		return bearer{header: t.apiKey.header, raw: t.apiKey.raw}, nil
	}
	return bearer{}, nil
}

func (t *transport) renew(ctx context.Context, used string) (bearer, bool) {
	if t.source == nil {
		return bearer{}, false
	}
	next := t.source.latest()
	if next == "" || next == used {
		token, err := t.source.refresh(ctx)
		if err != nil {
			return bearer{}, false
		}
		next = token
	}
	if next == "" || next == used {
		return bearer{}, false
	}
	return bearer{header: []string{"Bearer " + next}, raw: next, provided: true}, true
}

func (t *transport) refreshable() bool {
	return !t.exclusive && t.token.Load() == nil && t.source != nil
}

func (t *transport) refreshToken(ctx context.Context) bool {
	if !t.refreshable() {
		return false
	}
	previous := t.source.latest()
	token, err := t.source.refresh(ctx)
	return err == nil && token != "" && token != previous
}

func (b bearer) apply(h http.Header, fallback []string) {
	switch {
	case b.header != nil:
		h["Authorization"] = b.header
	case fallback != nil:
		h["Authorization"] = fallback
	default:
		delete(h, "Authorization")
	}
}

func emptyTokenError() *SdkError {
	return NewSdkError(KindInvalid, CodeEmptyToken, "The supplied token is empty; the request was not sent.", 0, nil)
}
