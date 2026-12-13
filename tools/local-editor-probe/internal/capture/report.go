package capture

import "sync"

const (
	reportLimit     = 50
	reportTextLimit = 500
)

type Report struct {
	mu     sync.Mutex
	caps   map[string]bool
	detail map[string]string
	errors []string
}

func NewReport() *Report {
	return &Report{caps: map[string]bool{}, detail: map[string]string{}}
}

func (r *Report) SetCapability(name string, value bool, detail string) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if len(r.caps) >= reportLimit {
		return
	}
	r.caps[name] = value
	if detail != "" {
		r.detail[name] = clip(detail)
	}
}

func (r *Report) AddError(message string) {
	r.mu.Lock()
	defer r.mu.Unlock()
	if len(r.errors) < reportLimit {
		r.errors = append(r.errors, clip(message))
	}
}

func (r *Report) Snapshot() (caps map[string]bool, detail map[string]string, errors []string) {
	r.mu.Lock()
	defer r.mu.Unlock()
	caps = map[string]bool{}
	for k, v := range r.caps {
		caps[k] = v
	}
	detail = map[string]string{}
	for k, v := range r.detail {
		detail[k] = v
	}
	return caps, detail, append([]string(nil), r.errors...)
}

func clip(text string) string {
	if len(text) > reportTextLimit {
		return text[:reportTextLimit]
	}
	return text
}
