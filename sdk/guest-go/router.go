package ts

import (
	"runtime/debug"
	"strings"
)

type route struct {
	method   string
	pattern  string
	segments []routeSegment
	hasWild  bool
	handler  HandlerFunc
	mw       []Middleware
}

type routeSegment struct {
	raw   string
	param bool
	wild  bool
}

type Router struct {
	routes           []route
	middleware       []Middleware
	notFound         HandlerFunc
	methodNotAllowed HandlerFunc
}

type Group struct {
	router *Router
	prefix string
	mw     []Middleware
}

func NewRouter() *Router {
	return &Router{
		notFound: func(_ *Request) *Response {
			return JSONError(404, CodeNotFound, "not found")
		},
		methodNotAllowed: func(_ *Request) *Response {
			return JSONError(405, CodeInvalidRequest, "method not allowed")
		},
	}
}

func (r *Router) Use(mw ...Middleware) {
	r.middleware = append(r.middleware, mw...)
}

func (r *Router) NotFound(h HandlerFunc) {
	if h != nil {
		r.notFound = h
	}
}

func (r *Router) MethodNotAllowed(h HandlerFunc) {
	if h != nil {
		r.methodNotAllowed = h
	}
}

func (r *Router) Group(prefix string, mw ...Middleware) *Group {
	return &Group{
		router: r,
		prefix: normalizePrefix(prefix),
		mw:     append([]Middleware(nil), mw...),
	}
}

func (r *Router) Handle(method, pattern string, handler HandlerFunc) {
	r.addRoute(method, pattern, handler, nil)
}

func (r *Router) HandleFunc(method, pattern string, handler HandlerFunc) {
	r.addRoute(method, pattern, handler, nil)
}

func (r *Router) Get(pattern string, handler HandlerFunc)     { r.Handle("GET", pattern, handler) }
func (r *Router) Post(pattern string, handler HandlerFunc)    { r.Handle("POST", pattern, handler) }
func (r *Router) Put(pattern string, handler HandlerFunc)     { r.Handle("PUT", pattern, handler) }
func (r *Router) Patch(pattern string, handler HandlerFunc)   { r.Handle("PATCH", pattern, handler) }
func (r *Router) Delete(pattern string, handler HandlerFunc)  { r.Handle("DELETE", pattern, handler) }
func (r *Router) Head(pattern string, handler HandlerFunc)    { r.Handle("HEAD", pattern, handler) }
func (r *Router) Options(pattern string, handler HandlerFunc) { r.Handle("OPTIONS", pattern, handler) }
func (r *Router) Any(pattern string, handler HandlerFunc)     { r.Handle("*", pattern, handler) }

func (g *Group) Use(mw ...Middleware) {
	g.mw = append(g.mw, mw...)
}

func (g *Group) Group(prefix string, mw ...Middleware) *Group {
	combined := make([]Middleware, 0, len(g.mw)+len(mw))
	combined = append(combined, g.mw...)
	combined = append(combined, mw...)
	return &Group{
		router: g.router,
		prefix: normalizePrefix(g.prefix + "/" + strings.TrimPrefix(prefix, "/")),
		mw:     combined,
	}
}

func (g *Group) Handle(method, pattern string, handler HandlerFunc) {
	full := joinPath(g.prefix, pattern)
	g.router.addRoute(method, full, handler, g.mw)
}

func (g *Group) Get(pattern string, handler HandlerFunc)     { g.Handle("GET", pattern, handler) }
func (g *Group) Post(pattern string, handler HandlerFunc)    { g.Handle("POST", pattern, handler) }
func (g *Group) Put(pattern string, handler HandlerFunc)     { g.Handle("PUT", pattern, handler) }
func (g *Group) Patch(pattern string, handler HandlerFunc)   { g.Handle("PATCH", pattern, handler) }
func (g *Group) Delete(pattern string, handler HandlerFunc)  { g.Handle("DELETE", pattern, handler) }
func (g *Group) Head(pattern string, handler HandlerFunc)    { g.Handle("HEAD", pattern, handler) }
func (g *Group) Options(pattern string, handler HandlerFunc) { g.Handle("OPTIONS", pattern, handler) }
func (g *Group) Any(pattern string, handler HandlerFunc)     { g.Handle("*", pattern, handler) }

func (r *Router) addRoute(method, pattern string, handler HandlerFunc, groupMW []Middleware) {
	segs, hasWild := parsePattern(pattern)
	rt := route{
		method:   strings.ToUpper(strings.TrimSpace(method)),
		pattern:  pattern,
		segments: segs,
		hasWild:  hasWild,
		handler:  handler,
		mw:       append([]Middleware(nil), groupMW...),
	}
	r.routes = append(r.routes, rt)
}

func (r *Router) Dispatch(req *Request) *Response {
	if req == nil {
		return JSONError(400, CodeInvalidRequest, "nil request")
	}
	if req.Path == "" {
		req.Path = "/"
	}
	method := strings.ToUpper(req.Method)
	pathParts := splitPath(req.Path)

	var best *route
	var bestScore int
	var bestParams map[string]string
	pathMatched := false
	var allowed []string

	for i := range r.routes {
		rt := &r.routes[i]
		params, score, ok := matchRoute(rt, pathParts)
		if !ok {
			continue
		}
		pathMatched = true
		if rt.method != "*" {
			allowed = appendUnique(allowed, rt.method)
		}
		if rt.method != method && rt.method != "*" {
			if method == "HEAD" && rt.method == "GET" {
			} else {
				continue
			}
		}
		if rt.method == method {
			score += 1000
		}
		if best == nil || score > bestScore {
			best = rt
			bestScore = score
			bestParams = params
		}
	}

	var handler HandlerFunc
	if best != nil {
		req.Params = bestParams
		handler = applyMiddleware(best.handler, best.mw)
	} else if pathMatched {
		handler = func(rq *Request) *Response {
			resp := r.methodNotAllowed(rq)
			if len(allowed) > 0 && resp != nil {
				resp.SetHeader("allow", strings.Join(allowed, ", "))
			}
			return resp
		}
	} else {
		handler = r.notFound
	}

	final := applyMiddleware(RecoverMiddleware(handler), r.middleware)
	resp := safeInvoke(final, req)
	if resp == nil {
		resp = NoContent()
	}
	if method == "HEAD" {
		resp.Body = nil
	}
	return resp
}

func RecoverMiddleware(next HandlerFunc) HandlerFunc {
	return func(req *Request) (resp *Response) {
		defer func() {
			if rec := recover(); rec != nil {
				CapturePanic(rec, debug.Stack(), "http")
				resp = JSONError(500, CodeInternal, "internal error")
			}
		}()
		return next(req)
	}
}

func safeInvoke(h HandlerFunc, req *Request) (resp *Response) {
	defer func() {
		if rec := recover(); rec != nil {
			CapturePanic(rec, debug.Stack(), "http")
			resp = JSONError(500, CodeInternal, "internal error")
		}
	}()
	return h(req)
}

func applyMiddleware(h HandlerFunc, mw []Middleware) HandlerFunc {
	for i := len(mw) - 1; i >= 0; i-- {
		if mw[i] != nil {
			h = mw[i](h)
		}
	}
	return h
}

func parsePattern(pattern string) ([]routeSegment, bool) {
	parts := splitPath(pattern)
	segs := make([]routeSegment, 0, len(parts))
	hasWild := false
	for _, p := range parts {
		if strings.HasPrefix(p, "{") && strings.HasSuffix(p, "}") && len(p) > 2 {
			inner := p[1 : len(p)-1]
			if strings.HasSuffix(inner, "...") && len(inner) > 3 {
				segs = append(segs, routeSegment{raw: inner[:len(inner)-3], wild: true})
				hasWild = true
				break
			}
			segs = append(segs, routeSegment{raw: inner, param: true})
			continue
		}
		segs = append(segs, routeSegment{raw: p})
	}
	return segs, hasWild
}

func matchRoute(rt *route, pathParts []string) (map[string]string, int, bool) {
	segs := rt.segments
	if !rt.hasWild && len(segs) != len(pathParts) {
		return nil, 0, false
	}
	if rt.hasWild && len(pathParts) < len(segs)-1 {
		return nil, 0, false
	}
	var params map[string]string
	score := 0
	for i, seg := range segs {
		if seg.wild {
			if params == nil {
				params = make(map[string]string, 2)
			}
			params[seg.raw] = strings.Join(pathParts[i:], "/")
			score += 1
			return params, score, true
		}
		if seg.param {
			if params == nil {
				params = make(map[string]string, 2)
			}
			params[seg.raw] = pathParts[i]
			score += 2
			continue
		}
		if seg.raw != pathParts[i] {
			return nil, 0, false
		}
		score += 4
	}
	return params, score, true
}

func splitPath(p string) []string {
	p = strings.Trim(p, "/")
	if p == "" {
		return nil
	}
	return strings.Split(p, "/")
}

func normalizePrefix(p string) string {
	p = strings.TrimSpace(p)
	if p == "" || p == "/" {
		return ""
	}
	if !strings.HasPrefix(p, "/") {
		p = "/" + p
	}
	return strings.TrimRight(p, "/")
}

func joinPath(prefix, pattern string) string {
	if prefix == "" {
		if pattern == "" {
			return "/"
		}
		return pattern
	}
	if pattern == "" || pattern == "/" {
		return prefix
	}
	return prefix + "/" + strings.TrimPrefix(pattern, "/")
}

func appendUnique(items []string, val string) []string {
	for _, existing := range items {
		if existing == val {
			return items
		}
	}
	return append(items, val)
}
