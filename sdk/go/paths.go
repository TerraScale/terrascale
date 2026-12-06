package terrascale

import (
	"net/url"
	"strconv"
	"strings"
)

func segmentProblem(segment string) string {
	if segment == "" {
		return "empty path segments are not allowed."
	}
	if segment == "." || segment == ".." {
		return "'.' and '..' path segments are not allowed."
	}
	for i := 0; i < len(segment); i++ {
		c := segment[i]
		if c == '\\' {
			return "backslashes are not allowed."
		}
		if c < 0x20 || c == 0x7f {
			return "control characters are not allowed."
		}
	}
	return ""
}

func pathOf(segments ...string) (string, error) {
	size := 0
	for _, s := range segments {
		if problem := segmentProblem(s); problem != "" {
			return "", validationError("Invalid path segment " + strconv.Quote(s) + ": " + problem)
		}
		size += len(s) + 1
	}
	var b strings.Builder
	b.Grow(size + 16)
	for _, s := range segments {
		b.WriteByte('/')
		b.WriteString(url.PathEscape(s))
	}
	return b.String(), nil
}

func scopedPath(projectID string, rest ...string) (string, error) {
	if projectID == "" {
		return pathOf(rest...)
	}
	segments := make([]string, 0, len(rest)+2)
	segments = append(segments, "projects", projectID)
	segments = append(segments, rest...)
	return pathOf(segments...)
}

func keyPath(key string) (string, error) {
	trimmed := strings.TrimLeft(key, "/")
	if trimmed == "" {
		return "", validationError("Object key must not be empty.")
	}
	var b strings.Builder
	b.Grow(len(trimmed) + 8)
	start := 0
	for i := 0; i <= len(trimmed); i++ {
		if i < len(trimmed) && trimmed[i] != '/' {
			continue
		}
		segment := trimmed[start:i]
		if problem := segmentProblem(segment); problem != "" {
			return "", validationError("Invalid object key " + strconv.Quote(key) + ": " + problem)
		}
		if start > 0 {
			b.WriteByte('/')
		}
		b.WriteString(url.PathEscape(segment))
		start = i + 1
	}
	return b.String(), nil
}

type queryParams struct {
	pairs []string
}

func (q *queryParams) add(key, value string) {
	if value == "" {
		return
	}
	q.pairs = append(q.pairs, key, value)
}

func (q *queryParams) addInt(key string, value *int) {
	if value == nil {
		return
	}
	q.pairs = append(q.pairs, key, strconv.Itoa(*value))
}

func (q *queryParams) addBool(key string, value *bool) {
	if value == nil {
		return
	}
	q.pairs = append(q.pairs, key, strconv.FormatBool(*value))
}

func (q *queryParams) empty() bool {
	return q == nil || len(q.pairs) == 0
}

func buildURL(root, path string, q *queryParams) string {
	if q.empty() {
		return root + path
	}
	size := len(root) + len(path)
	for _, p := range q.pairs {
		size += len(p) + 2
	}
	b := make([]byte, 0, size+size/4)
	b = append(b, root...)
	b = append(b, path...)
	for i := 0; i+1 < len(q.pairs); i += 2 {
		if i == 0 {
			b = append(b, '?')
		} else {
			b = append(b, '&')
		}
		b = appendQueryEscape(b, q.pairs[i])
		b = append(b, '=')
		b = appendQueryEscape(b, q.pairs[i+1])
	}
	return string(b)
}

const upperHex = "0123456789ABCDEF"

func appendQueryEscape(b []byte, s string) []byte {
	for i := 0; i < len(s); i++ {
		c := s[i]
		switch {
		case 'a' <= c && c <= 'z', 'A' <= c && c <= 'Z', '0' <= c && c <= '9', c == '-', c == '_', c == '.', c == '*':
			b = append(b, c)
		case c == ' ':
			b = append(b, '+')
		default:
			b = append(b, '%', upperHex[c>>4], upperHex[c&15])
		}
	}
	return b
}

func trimTrailingSlashes(s string) string {
	end := len(s)
	for end > 0 && s[end-1] == '/' {
		end--
	}
	return s[:end]
}

func joinComma(values []string) string {
	switch len(values) {
	case 0:
		return ""
	case 1:
		return values[0]
	}
	return strings.Join(values, ",")
}
