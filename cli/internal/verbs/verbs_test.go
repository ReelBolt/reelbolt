package verbs

import (
	"context"
	"go/ast"
	"go/parser"
	"go/token"
	"io"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"github.com/spf13/cobra"
	"github.com/spf13/pflag"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func operationNames() map[string]Operation {
	names := map[string]Operation{}
	for _, op := range Operations {
		names[op.Name] = op
	}
	return names
}

func TestExtraTargetsAndRequiredOperationsExistInTheGeneratedTable(t *testing.T) {
	names := operationNames()
	for extra, targets := range ExtraTargets {
		for _, target := range targets {
			if _, ok := names[target]; !ok {
				t.Errorf("%s targets %s, which is not a public operation", extra, target)
			}
		}
	}
	for _, name := range RequiredOperations() {
		if _, ok := names[name]; !ok {
			t.Errorf("required operation %s is not in the generated table", name)
		}
	}
	if len(RequiredOperations()) == 0 {
		t.Fatal("the required operation list is empty")
	}
}

func TestVerbTableIsOnlyEverGenerated(t *testing.T) {
	files, err := filepath.Glob("*.go")
	if err != nil {
		t.Fatal(err)
	}
	for _, file := range files {
		if file == "verbs_gen.go" || strings.HasSuffix(file, "_test.go") {
			continue
		}
		parsed, err := parser.ParseFile(token.NewFileSet(), file, nil, 0)
		if err != nil {
			t.Fatal(err)
		}
		ast.Inspect(parsed, func(node ast.Node) bool {
			literal, ok := node.(*ast.CompositeLit)
			if !ok {
				return true
			}
			switch typed := literal.Type.(type) {
			case *ast.Ident:
				if typed.Name == "Operation" {
					t.Errorf("%s hand-writes an Operation literal", file)
				}
			case *ast.ArrayType:
				if ident, ok := typed.Elt.(*ast.Ident); ok && ident.Name == "Operation" {
					t.Errorf("%s hand-writes an Operation table", file)
				}
			}
			return true
		})
	}
}

func TestGeneratedTableCarriesSpecDigestAndEveryOperationHasAUniqueCommand(t *testing.T) {
	if !strings.HasPrefix(SpecDigest, "sha256:") || SpecVersion == "" {
		t.Fatalf("digest %q version %q", SpecDigest, SpecVersion)
	}
	seen := map[string]bool{}
	for _, op := range Operations {
		key := op.Entity + " " + op.Verb
		if seen[key] {
			t.Errorf("%s is generated twice", key)
		}
		seen[key] = true
		if op.Summary == "" || op.Example == "" || op.Method == "" {
			t.Errorf("%s lacks summary, example or method", op.Name)
		}
	}
}

func TestMissingOperationsNamesWhatTheServerLacks(t *testing.T) {
	missing := MissingOperations([]string{"a.get", "b.list", "c.run"}, []string{"a.get", "z.new"})
	if len(missing) != 2 || missing[0] != "b.list" || missing[1] != "c.run" {
		t.Fatalf("missing %v", missing)
	}
}

func TestEnumQueryValuesAreValidated(t *testing.T) {
	op := Operation{
		Name: "x.list", PathParams: []Param{{Name: "projectId", Flag: "project", Alias: "project-id", Type: "string", Required: true}},
		QueryParams: []Param{{Name: "status", Flag: "status", Type: "string", Enum: []string{"a", "b"}}},
	}
	flags := pflag.NewFlagSet("x", pflag.ContinueOnError)
	declare(flags, op)
	if err := flags.Parse([]string{"--project-id", "p", "--status", "c"}); err != nil {
		t.Fatal(err)
	}
	var options CallOptions
	err := collect(flags, op, &options)
	if failure := exitcode.As(err); failure == nil || failure.Code != "flag_invalid" || failure.Exit != exitcode.Usage {
		t.Fatalf("err %v", err)
	}
	flags = pflag.NewFlagSet("x", pflag.ContinueOnError)
	declare(flags, op)
	_ = flags.Parse([]string{"--project-id", "p", "--status", "b"})
	if err := collect(flags, op, &options); err != nil || len(options.Params) != 1 || options.Params[0] != "projectId=p" || options.Queries[0] != "status=b" {
		t.Fatalf("err %v options %+v", err, options)
	}
}

type fakeSession struct {
	statuses []string
	sent     []string
	puts     int
}

func (f *fakeSession) DryRun() bool { return false }
func (f *fakeSession) Send(_ context.Context, operation string, _ CallOptions) (Reply, error) {
	f.sent = append(f.sent, operation)
	status := f.statuses[min(len(f.sent)-1, len(f.statuses)-1)]
	body := `{"status":"` + status + `"}`
	return Reply{Status: 200, Body: []byte(body), Result: body}, nil
}
func (f *fakeSession) Preview(string, CallOptions) (any, error) { return nil, nil }
func (f *fakeSession) OpenFile(string) (*os.File, error)        { return nil, nil }
func (f *fakeSession) Put(context.Context, string, map[string]string, io.Reader, int64) (Reply, error) {
	f.puts++
	return Reply{Status: 200}, nil
}

type fakeHost struct {
	session *fakeSession
	slept   []time.Duration
	emitted []any
	stderr  strings.Builder
}

func (f *fakeHost) Open(context.Context, string) (Session, error) { return f.session, nil }
func (f *fakeHost) Emit(_ string, result any) error {
	f.emitted = append(f.emitted, result)
	return nil
}
func (f *fakeHost) Stderr() io.Writer { return &f.stderr }
func (f *fakeHost) Sleep(_ context.Context, delay time.Duration) error {
	f.slept = append(f.slept, delay)
	return nil
}
func (f *fakeHost) Interruptible(ctx context.Context) (context.Context, context.CancelFunc) {
	return context.WithCancel(ctx)
}

func TestWatchBackoffDoublesToTheCapAndResetsOnChange(t *testing.T) {
	host := &fakeHost{session: &fakeSession{statuses: []string{"queued", "queued", "queued", "queued", "queued", "queued", "running", "running", "succeeded"}}}
	spec := watchSpec{operation: "runs.get", label: "runs.watch", subject: "run", success: []string{"succeeded"}, failure: []string{"failed"}, cancelled: []string{"cancelled"}}
	if err := watch(context.Background(), host, spec, CallOptions{}); err != nil {
		t.Fatal(err)
	}
	want := []time.Duration{time.Second, 2 * time.Second, 4 * time.Second, 8 * time.Second, 15 * time.Second, 15 * time.Second, time.Second, 2 * time.Second}
	if len(host.slept) != len(want) {
		t.Fatalf("slept %v", host.slept)
	}
	for index := range want {
		if host.slept[index] != want[index] {
			t.Fatalf("slept %v, want %v", host.slept, want)
		}
	}
	if len(host.emitted) != 1 {
		t.Fatalf("emitted %d bodies", len(host.emitted))
	}
}

func TestWatchFailedAndCancelledExitFourWithNamedCodes(t *testing.T) {
	for status, code := range map[string]string{"failed": "run_failed", "cancelled": "run_cancelled"} {
		host := &fakeHost{session: &fakeSession{statuses: []string{"running", status}}}
		spec := watchSpec{operation: "runs.get", label: "runs.watch", subject: "run", success: []string{"succeeded"}, failure: []string{"failed"}, cancelled: []string{"cancelled"}}
		err := watch(context.Background(), host, spec, CallOptions{})
		if failure := exitcode.As(err); failure == nil || failure.Exit != exitcode.Refused || failure.Code != code {
			t.Fatalf("%s: err %v", status, err)
		}
		if len(host.emitted) != 1 {
			t.Fatalf("%s: the final body was not printed", status)
		}
	}
}

func TestWatchStopsOnInterruptWithoutTouchingTheRun(t *testing.T) {
	host := &fakeHost{session: &fakeSession{statuses: []string{"running"}}}
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	spec := watchSpec{operation: "runs.get", label: "runs.watch", subject: "run", success: []string{"succeeded"}}
	canceller := &cancelHost{fakeHost: host}
	err := watch(ctx, canceller, spec, CallOptions{})
	if failure := exitcode.As(err); failure == nil || failure.Code != "watch_interrupted" {
		t.Fatalf("err %v", err)
	}
	for _, operation := range host.session.sent {
		if operation != "runs.get" {
			t.Fatalf("watch called %s", operation)
		}
	}
}

type cancelHost struct{ *fakeHost }

func (c *cancelHost) Sleep(ctx context.Context, _ time.Duration) error { return ctx.Err() }

func testSpec() watchSpec {
	return watchSpec{operation: "runs.get", label: "runs.watch", subject: "render", success: []string{"passed"}, failure: []string{"failed"}, cancelled: []string{"cancelled"}}
}

func TestWatchEndsOnThePassedStatusTheServerReallySends(t *testing.T) {
	host := &fakeHost{session: &fakeSession{statuses: []string{"Queued", "Running", "Passed"}}}
	if err := watch(context.Background(), host, testSpec(), CallOptions{}); err != nil {
		t.Fatal(err)
	}
}

func TestWatchGivesUpOnAnUnknownOrEmptyStatus(t *testing.T) {
	for _, status := range []string{"", "Frobnicating"} {
		host := &fakeHost{session: &fakeSession{statuses: []string{status}}}
		err := watch(context.Background(), host, testSpec(), CallOptions{})
		if failure := exitcode.As(err); failure == nil || failure.Code != "watch_status_unknown" || failure.Exit != exitcode.Network {
			t.Fatalf("%q: err %v", status, err)
		}
		if len(host.session.sent) != unknownStatusPolls {
			t.Fatalf("%q: %d polls", status, len(host.session.sent))
		}
	}
}

func TestWatchStopsAtTheOverallDeadline(t *testing.T) {
	host := &fakeHost{session: &fakeSession{statuses: []string{"running"}}}
	spec := testSpec()
	spec.limit = 10 * time.Second
	err := watch(context.Background(), host, spec, CallOptions{})
	if failure := exitcode.As(err); failure == nil || failure.Code != "watch_timeout" {
		t.Fatalf("err %v", err)
	}
}

func TestWatchStripsTerminalControlCharactersFromStatusText(t *testing.T) {
	host := &fakeHost{session: &fakeSession{statuses: []string{"running\x1b[2J\x07", "passed"}}}
	if err := watch(context.Background(), host, testSpec(), CallOptions{}); err != nil {
		t.Fatal(err)
	}
	if strings.ContainsAny(host.stderr.String(), "\x1b\x07") {
		t.Fatalf("stderr %q", host.stderr.String())
	}
}

func TestUploadBeginAnswersAreValidated(t *testing.T) {
	two := []uploadPart{{PartNumber: 1}, {PartNumber: 2}}
	cases := []struct {
		name    string
		started uploadBegin
		ok      bool
	}{
		{"single ok", uploadBegin{Mode: "single", Parts: two[:1]}, true},
		{"single with two parts", uploadBegin{Mode: "single", Parts: two}, false},
		{"multipart ok", uploadBegin{Mode: "multipart", PartSizeBytes: 5, Parts: two}, true},
		{"zero part size", uploadBegin{Mode: "multipart", PartSizeBytes: 0, Parts: two}, false},
		{"negative part size", uploadBegin{Mode: "multipart", PartSizeBytes: -1, Parts: two}, false},
		{"huge part size", uploadBegin{Mode: "multipart", PartSizeBytes: 1 << 40, Parts: two[:1]}, false},
		{"part count mismatch", uploadBegin{Mode: "multipart", PartSizeBytes: 5, Parts: two[:1]}, false},
	}
	for _, tc := range cases {
		err := validateBegin(tc.started, 10)
		if (err == nil) != tc.ok {
			t.Errorf("%s: err %v", tc.name, err)
		}
	}
}

func TestEveryPictureDocumentOperationHasAVerbUnderThePictureAlias(t *testing.T) {
	var group *cobra.Command
	for _, command := range Build(nil) {
		if command.Name() == "picture-documents" {
			group = command
		}
	}
	if group == nil {
		t.Fatal("no picture-documents command group")
	}
	if !group.HasAlias("picture") {
		t.Errorf("picture-documents lacks the picture alias")
	}
	seen := 0
	for name, op := range operationNames() {
		if !strings.HasPrefix(name, "pictureDocuments.") {
			continue
		}
		seen++
		found := false
		for _, verb := range group.Commands() {
			if verb.Name() == op.Verb {
				found = true
			}
		}
		if !found {
			t.Errorf("%s has no verb %q under the picture-documents group", name, op.Verb)
		}
	}
	for _, name := range []string{"pictureDocuments.ops.apply", "pictureDocuments.check", "pictureDocuments.look", "pictureDocuments.layers.deleteMany", "pictureDocuments.layers.image"} {
		if _, ok := operationNames()[name]; !ok {
			t.Errorf("%s has no operation", name)
		}
	}
	if seen < 20 {
		t.Errorf("only %d pictureDocuments operations are generated", seen)
	}
	apply := operationNames()["pictureDocuments.ops.apply"]
	if !apply.HasBody {
		t.Errorf("ops.apply must take a body: %+v", apply)
	}
}
