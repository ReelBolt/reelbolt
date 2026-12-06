package exitcode

import (
	"errors"
	"fmt"
	"testing"
)

func TestFromMapsTypedErrorsToDocumentedCodes(t *testing.T) {
	cases := []struct {
		name string
		err  error
		want int
	}{
		{"nil is success", nil, OK},
		{"plain error is unexpected", errors.New("boom"), Unexpected},
		{"usage", New(Usage, "usage", "x"), Usage},
		{"auth", New(Auth, "unauthorized", "x"), Auth},
		{"refused", New(Refused, "plan_limit", "x"), Refused},
		{"network", New(Network, "network_timeout", "x"), Network},
		{"wrapped keeps its code", fmt.Errorf("ctx: %w", New(Refused, "not_found", "x")), Refused},
		{"typed error with exit zero is never success", New(OK, "aborted", "x"), Unexpected},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			if got := From(tc.err); got != tc.want {
				t.Fatalf("From = %d, want %d", got, tc.want)
			}
		})
	}
}

func TestCodeOfDefaultsToUnexpected(t *testing.T) {
	if got := CodeOf(errors.New("x")); got != "unexpected" {
		t.Fatalf("CodeOf = %q", got)
	}
	if got := CodeOf(New(Refused, "stale_revision", "x")); got != "stale_revision" {
		t.Fatalf("CodeOf = %q", got)
	}
}
