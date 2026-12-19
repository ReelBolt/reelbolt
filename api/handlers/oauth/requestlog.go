package oauth

import (
	"context"
	"log"
	"net/http"
	"strings"
	"time"
	"unicode"
)

const maxLoggedUserAgentLen = 200

var loggedPaths = map[string]bool{
	"/.well-known/oauth-authorization-server": true,
	"/oauth/register":                         true,
	"/oauth/token":                            true,
	"/oauth/revoke":                           true,
	"/oauth/authorize":                        true,
}

type grantTypeKey struct{}

// RequestLog writes one line per request to the authorization server's endpoints and passes every
// other path through. The line carries the method, the path, the status, the duration, the sanitized
// user agent and, for the token endpoint, the grant type as one of a closed set of values. No query,
// body or other header is read.
func RequestLog(next http.Handler) http.Handler {
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		path := r.URL.Path
		if !loggedPaths[path] {
			next.ServeHTTP(w, r)
			return
		}

		start := time.Now()
		rec := &statusWriter{ResponseWriter: w}
		grant := "other"
		if path == "/oauth/token" {
			r = r.WithContext(context.WithValue(r.Context(), grantTypeKey{}, &grant))
		}
		defer func() {
			suffix := ""
			if path == "/oauth/token" {
				suffix = " grant_type=" + grant
			}
			status := rec.status
			if status == 0 {
				status = http.StatusOK
			}
			log.Printf("oauth request: method=%s path=%s status=%d duration_ms=%d ua=%q%s",
				r.Method, path, status, time.Since(start).Milliseconds(), sanitizeUserAgent(r.UserAgent()), suffix)
		}()
		next.ServeHTTP(rec, r)
	})
}

func recordGrantType(r *http.Request, grantType string) {
	if slot, ok := r.Context().Value(grantTypeKey{}).(*string); ok && contains(supportedGrantTypes, grantType) {
		*slot = grantType
	}
}

func sanitizeUserAgent(ua string) string {
	clean := []rune(strings.Map(func(c rune) rune {
		if unicode.IsControl(c) {
			return -1
		}
		return c
	}, ua))
	if len(clean) > maxLoggedUserAgentLen {
		clean = clean[:maxLoggedUserAgentLen]
	}
	return string(clean)
}

type statusWriter struct {
	http.ResponseWriter
	status int
}

func (s *statusWriter) WriteHeader(code int) {
	if s.status == 0 && code >= http.StatusOK {
		s.status = code
	}
	s.ResponseWriter.WriteHeader(code)
}

func (s *statusWriter) Write(b []byte) (int, error) {
	if s.status == 0 {
		s.status = http.StatusOK
	}
	return s.ResponseWriter.Write(b)
}

func (s *statusWriter) Unwrap() http.ResponseWriter { return s.ResponseWriter }
