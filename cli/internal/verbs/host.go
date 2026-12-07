package verbs

import (
	"context"
	"io"
	"os"
	"time"
)

type CallOptions struct {
	Params         []string
	Queries        []string
	File           string
	Stdin          bool
	Body           string
	IdempotencyKey string
	Raw            []byte
}

type Reply struct {
	Status int
	Body   []byte
	Result any
	ETag   string
}

type Session interface {
	DryRun() bool
	Send(ctx context.Context, operation string, options CallOptions) (Reply, error)
	Preview(operation string, options CallOptions) (any, error)
	OpenFile(path string) (*os.File, error)
	Put(ctx context.Context, target string, headers map[string]string, body io.Reader, size int64) (Reply, error)
}

type Host interface {
	Open(ctx context.Context, label string) (Session, error)
	Emit(label string, result any) error
	Stderr() io.Writer
	Sleep(ctx context.Context, delay time.Duration) error
	Interruptible(ctx context.Context) (context.Context, context.CancelFunc)
}
