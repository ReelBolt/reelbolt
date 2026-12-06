package verbs

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"mime"
	"path/filepath"
	"strconv"
	"strings"
	"time"
	"unicode"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const (
	initialWatchDelay  = time.Second
	maxWatchDelay      = 15 * time.Second
	defaultWatchLimit  = 30 * time.Minute
	unknownStatusPolls = 5
	maxParts           = 10000
	maxPartSize        = 5 << 30
	interruptedExit    = 130
)

type extra struct {
	entity  string
	command *cobra.Command
}

var ExtraTargets = map[string][]string{
	"files upload":  {"files.upload.begin", "files.upload.complete"},
	"runs watch":    {"runs.get"},
	"renders watch": {"timelines.renders.get"},
}

func extras(host Host) []extra {
	return []extra{
		{"files", uploadCommand(host)},
		{"runs", watchCommand(host, watchSpec{
			entity: "runs", use: "watch <run>", short: "Follow a run until it finishes",
			example: "reelbolt runs watch <run> --project <id>", operation: "runs.get", label: "runs.watch",
			idParam: "runId", subject: "run", flags: []string{"project"}, params: []string{"projectId"},
			success: []string{"passed", "succeeded", "completed"}, failure: []string{"failed"}, cancelled: []string{"cancelled", "canceled"},
		})},
		{"renders", watchCommand(host, watchSpec{
			entity: "renders", use: "watch <execution>", short: "Follow a timeline render until it finishes",
			example: "reelbolt renders watch <execution> --project <id> --timeline <id>", operation: "timelines.renders.get", label: "renders.watch",
			idParam: "executionId", subject: "render", flags: []string{"project", "timeline"}, params: []string{"projectId", "timelineId"},
			success: []string{"passed", "succeeded", "completed", "ready", "done"}, failure: []string{"failed", "error"}, cancelled: []string{"cancelled", "canceled"},
		})},
	}
}

type watchSpec struct {
	limit                                                           time.Duration
	entity, use, short, example, operation, label, idParam, subject string
	flags, params                                                   []string
	success, failure, cancelled                                     []string
}

func watchCommand(host Host, spec watchSpec) *cobra.Command {
	values := make([]string, len(spec.flags))
	limit := defaultWatchLimit
	command := &cobra.Command{
		Use: spec.use, Short: spec.short, Example: spec.example, Args: cobra.ExactArgs(1),
		RunE: func(cmd *cobra.Command, args []string) error {
			options := CallOptions{}
			for index, flag := range spec.flags {
				value := values[index]
				if value == "" {
					return exitcode.New(exitcode.Usage, "missing_flag", "--"+flag+" is required")
				}
				options.Params = append(options.Params, spec.params[index]+"="+value)
			}
			options.Params = append(options.Params, spec.idParam+"="+args[0])
			ctx, stop := host.Interruptible(cmd.Context())
			defer stop()
			spec.limit = limit
			return watch(ctx, host, spec, options)
		},
	}
	command.Flags().DurationVar(&limit, "timeout", defaultWatchLimit, "stop watching after this long; the "+spec.subject+" keeps going")
	for index, flag := range spec.flags {
		command.Flags().StringVar(&values[index], flag, "", flag+" id")
	}
	return command
}

func matches(status string, names []string) bool {
	for _, name := range names {
		if strings.EqualFold(status, name) {
			return true
		}
	}
	return false
}

var inProgressStatuses = []string{"queued", "running", "pending", "starting", "started", "processing", "in_progress", "inprogress", "waiting"}

func inProgress(status string) bool {
	return matches(status, inProgressStatuses)
}

func printable(text string) string {
	return strings.Map(func(r rune) rune {
		if unicode.IsControl(r) {
			return -1
		}
		return r
	}, text)
}

func interrupted(spec watchSpec) error {
	return exitcode.New(interruptedExit, "watch_interrupted", "stopped watching; the "+spec.subject+" keeps going on the server")
}

func watch(ctx context.Context, host Host, spec watchSpec, options CallOptions) error {
	session, err := host.Open(ctx, spec.label)
	if err != nil {
		return err
	}
	if session.DryRun() {
		preview, err := session.Preview(spec.operation, options)
		if err != nil {
			return err
		}
		return host.Emit(spec.label, preview)
	}
	delay := initialWatchDelay
	last := ""
	elapsed := time.Duration(0)
	unknown := 0
	limit := spec.limit
	if limit <= 0 {
		limit = defaultWatchLimit
	}
	for {
		reply, err := session.Send(ctx, spec.operation, options)
		if err != nil {
			if ctx.Err() != nil {
				return interrupted(spec)
			}
			return err
		}
		var view struct {
			Status string `json:"status"`
		}
		_ = json.Unmarshal(reply.Body, &view)
		if view.Status != last {
			fmt.Fprintf(host.Stderr(), "%s: %s\n", spec.subject, printable(view.Status))
			last = view.Status
			delay = initialWatchDelay
		}
		switch {
		case matches(view.Status, spec.success):
			return host.Emit(spec.label, reply.Result)
		case matches(view.Status, spec.failure), matches(view.Status, spec.cancelled):
			if err := host.Emit(spec.label, reply.Result); err != nil {
				return err
			}
			outcome := "failed"
			if matches(view.Status, spec.cancelled) {
				outcome = "cancelled"
			}
			return exitcode.New(exitcode.Refused, spec.subject+"_"+outcome, fmt.Sprintf("the %s %s", spec.subject, outcome))
		}
		if inProgress(view.Status) {
			unknown = 0
		} else if unknown++; unknown >= unknownStatusPolls {
			return exitcode.New(exitcode.Network, "watch_status_unknown", fmt.Sprintf("the %s reported no recognisable status after %d polls", spec.subject, unknownStatusPolls))
		}
		if elapsed+delay > limit {
			return exitcode.New(exitcode.Network, "watch_timeout", fmt.Sprintf("the %s did not finish within %s; it keeps going on the server", spec.subject, limit))
		}
		elapsed += delay
		if err := host.Sleep(ctx, delay); err != nil {
			return interrupted(spec)
		}
		delay = min(delay*2, maxWatchDelay)
	}
}

type uploadPart struct {
	PartNumber int    `json:"partNumber"`
	URL        string `json:"url"`
}

type uploadBegin struct {
	UploadID      string            `json:"uploadId"`
	Mode          string            `json:"mode"`
	Parts         []uploadPart      `json:"parts"`
	PartSizeBytes int64             `json:"partSizeBytes"`
	Headers       map[string]string `json:"headers"`
}

type completedPart struct {
	PartNumber int    `json:"partNumber"`
	ETag       string `json:"etag"`
}

func uploadCommand(host Host) *cobra.Command {
	var project, name, mimeType string
	command := &cobra.Command{
		Use: "upload <path>", Short: "Upload a local file: begin, send the bytes to the presigned address, complete",
		Example: "reelbolt files upload clip.mp4 --project <id>", Args: cobra.ExactArgs(1),
		RunE: func(cmd *cobra.Command, args []string) error {
			if project == "" {
				return exitcode.New(exitcode.Usage, "missing_flag", "--project is required")
			}
			return upload(cmd.Context(), host, args[0], project, name, mimeType)
		},
	}
	command.Flags().StringVar(&project, "project", "", "project id")
	command.Flags().StringVar(&name, "name", "", "file name to store (default: the local file name)")
	command.Flags().StringVar(&mimeType, "mime-type", "", "media type (default: from the file extension)")
	return command
}

func upload(ctx context.Context, host Host, path, project, name, mimeType string) error {
	const label = "files.upload"
	session, err := host.Open(ctx, label)
	if err != nil {
		return err
	}
	file, err := session.OpenFile(path)
	if err != nil {
		return err
	}
	defer file.Close()
	info, err := file.Stat()
	if err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "upload_read_failed", err)
	}
	if name == "" {
		name = filepath.Base(path)
	}
	if mimeType == "" {
		mimeType = mime.TypeByExtension(filepath.Ext(name))
	}
	if mimeType == "" {
		mimeType = "application/octet-stream"
	}
	begin, _ := json.Marshal(map[string]any{"fileName": name, "sizeBytes": info.Size(), "mimeType": mimeType})
	projectParam := "projectId=" + project
	digest := sha256.New()
	if _, err := io.Copy(digest, io.NewSectionReader(file, 0, info.Size())); err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "upload_read_failed", err)
	}
	keySum := sha256.Sum256(append([]byte(project+"\n"+string(begin)+"\n"), digest.Sum(nil)...))
	beginOptions := CallOptions{Params: []string{projectParam}, Raw: begin, IdempotencyKey: "rb-upload-" + hex.EncodeToString(keySum[:])[:40]}
	if session.DryRun() {
		preview, err := session.Preview("files.upload.begin", beginOptions)
		if err != nil {
			return err
		}
		return host.Emit(label, preview)
	}
	reply, err := session.Send(ctx, "files.upload.begin", beginOptions)
	if err != nil {
		return err
	}
	var started uploadBegin
	if json.Unmarshal(reply.Body, &started) != nil || started.UploadID == "" || len(started.Parts) == 0 {
		return exitcode.New(exitcode.Network, "upload_begin_unreadable", "the upload answer carried no upload id or part address")
	}
	if err := validateBegin(started, info.Size()); err != nil {
		return err
	}
	fmt.Fprintf(host.Stderr(), "uploading %s (%d bytes, %d part(s))\n", name, info.Size(), len(started.Parts))
	completed, err := sendParts(ctx, host, session, file, info.Size(), started)
	if err != nil {
		return err
	}
	finish := []byte(`{}`)
	if started.Mode == "multipart" {
		finish, _ = json.Marshal(map[string]any{"parts": completed})
	}
	done, err := session.Send(ctx, "files.upload.complete", CallOptions{Params: []string{projectParam, "uploadId=" + started.UploadID}, Raw: finish})
	if err != nil {
		return err
	}
	return host.Emit(label, done.Result)
}

func validateBegin(started uploadBegin, size int64) error {
	invalid := func(message string) error { return exitcode.New(exitcode.Network, "upload_begin_invalid", message) }
	if started.Mode != "multipart" {
		if len(started.Parts) != 1 {
			return invalid("a single upload must carry exactly one part address")
		}
		return nil
	}
	if started.PartSizeBytes <= 0 || started.PartSizeBytes > maxPartSize {
		return invalid("the upload answer carries an unusable partSizeBytes")
	}
	want := (size + started.PartSizeBytes - 1) / started.PartSizeBytes
	if int64(len(started.Parts)) != want || want > maxParts {
		return invalid("the number of part addresses does not match the file size and part size")
	}
	return nil
}

func sendParts(ctx context.Context, host Host, session Session, file io.ReaderAt, size int64, started uploadBegin) ([]completedPart, error) {
	var completed []completedPart
	for index, part := range started.Parts {
		offset, length := int64(0), size
		if started.Mode == "multipart" {
			offset = int64(index) * started.PartSizeBytes
			length = min(started.PartSizeBytes, size-offset)
		}
		reply, err := session.Put(ctx, part.URL, started.Headers, io.NewSectionReader(file, offset, length), length)
		if err != nil {
			return nil, err
		}
		if reply.Status >= 300 {
			return nil, exitcode.New(exitcode.Network, "upload_put_failed", "the storage address answered HTTP "+strconv.Itoa(reply.Status))
		}
		number := part.PartNumber
		if number == 0 {
			number = index + 1
		}
		completed = append(completed, completedPart{PartNumber: number, ETag: reply.ETag})
		fmt.Fprintf(host.Stderr(), "sent part %d of %d\n", index+1, len(started.Parts))
	}
	return completed, nil
}
