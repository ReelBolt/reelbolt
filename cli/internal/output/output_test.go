package output

import (
	"bytes"
	"encoding/json"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func TestResultModes(t *testing.T) {
	var out, errs bytes.Buffer
	plain := &Writer{Out: &out, Err: &errs}
	plain.Result("op", json.RawMessage(`{"a":1}`), "id1")
	if out.String() != "{\"a\":1}\n" {
		t.Fatalf("plain %q", out.String())
	}
	out.Reset()
	(&Writer{Out: &out, Err: &errs, Quiet: true}).Result("op", "ignored", "id1", "id2")
	if out.String() != "id1\nid2\n" {
		t.Fatalf("quiet %q", out.String())
	}
	out.Reset()
	(&Writer{Out: &out, Err: &errs, JSON: true}).Result("op", map[string]int{"a": 1})
	if out.String() != "{\"ok\":true,\"operation\":\"op\",\"result\":{\"a\":1}}\n" {
		t.Fatalf("json %q", out.String())
	}
	if errs.Len() != 0 {
		t.Fatalf("stderr %q", errs.String())
	}
}

func TestFailureKeepsStdoutForBodyOnly(t *testing.T) {
	var out, errs bytes.Buffer
	(&Writer{Out: &out, Err: &errs}).Failure("op", exitcode.New(exitcode.Refused, "stale_revision", "stale"))
	if out.Len() != 0 || errs.String() != "error [stale_revision]: stale\n" {
		t.Fatalf("out %q err %q", out.String(), errs.String())
	}
	out.Reset()
	failure := exitcode.New(exitcode.Refused, "stale_revision", "stale")
	failure.Detail = json.RawMessage(`{"code":"stale_revision","message":"stale","currentRevision":7}`)
	(&Writer{Out: &out, Err: &errs, JSON: true}).Failure("op", failure)
	want := "{\"ok\":false,\"operation\":\"op\",\"error\":{\"code\":\"stale_revision\",\"message\":\"stale\",\"currentRevision\":7}}\n"
	if out.String() != want {
		t.Fatalf("json failure %q", out.String())
	}
}
