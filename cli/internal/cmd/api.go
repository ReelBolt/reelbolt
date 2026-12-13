package cmd

import (
	"bytes"
	"context"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/http"
	"net/url"
	"runtime"
	"sort"
	"strings"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
	"github.com/ReelBolt/reelbolt/cli/internal/payload"
	"github.com/ReelBolt/reelbolt/cli/internal/targets"
	"github.com/ReelBolt/reelbolt/cli/internal/verbs"
)

type apiListEntry struct {
	Name   string   `json:"name"`
	Method string   `json:"method"`
	Path   string   `json:"path"`
	Scopes []string `json:"scopes"`
}

type apiDetail struct {
	Name        string              `json:"name"`
	Method      string              `json:"method"`
	Path        string              `json:"path"`
	Summary     string              `json:"summary,omitempty"`
	Description string              `json:"description,omitempty"`
	Tags        []string            `json:"tags,omitempty"`
	Scopes      []string            `json:"scopes"`
	Parameters  []openapi.Parameter `json:"parameters"`
	Body        json.RawMessage     `json:"body,omitempty"`
	BodyNeeded  bool                `json:"bodyRequired,omitempty"`
	Call        string              `json:"call,omitempty"`
}

type callOptions struct {
	params         []string
	queries        []string
	file           string
	stdin          bool
	body           string
	idempotencyKey string
	raw            []byte
}

func (a *app) apiCommand() *cobra.Command {
	root := &cobra.Command{Use: "api", Short: "List, describe and call any operation of the public API"}
	root.AddCommand(&cobra.Command{
		Use:     "list",
		Short:   "List every operation: name, method, path, scopes",
		Example: "reelbolt api list",
		Args:    cobra.NoArgs,
		RunE: func(cmd *cobra.Command, _ []string) error {
			return a.runAPIList(cmd.Context())
		},
	})
	root.AddCommand(&cobra.Command{
		Use:     "describe <operation>",
		Short:   "Describe one operation: parameters, body and scopes",
		Example: "reelbolt api describe runs.create",
		Args:    cobra.ExactArgs(1),
		RunE: func(cmd *cobra.Command, args []string) error {
			return a.runDescribe(cmd.Context(), "api.describe", args[0], true)
		},
	})
	options := &callOptions{}
	call := &cobra.Command{
		Use:     "call <operation>",
		Short:   "Call one operation with path parameters, query and a JSON body",
		Example: "reelbolt api call projects.get --param projectId=<id>",
		Args:    cobra.ExactArgs(1),
		RunE: func(cmd *cobra.Command, args []string) error {
			return a.runCall(cmd.Context(), args[0], *options)
		},
	}
	flags := call.Flags()
	flags.StringArrayVar(&options.params, "param", nil, "path parameter as name=value (repeatable)")
	flags.StringArrayVar(&options.queries, "query", nil, "query parameter as name=value (repeatable)")
	flags.StringVar(&options.file, "file", "", "read the JSON body from a file")
	flags.BoolVar(&options.stdin, "stdin", false, "read the JSON body from standard input")
	flags.StringVar(&options.body, "body", "", "the JSON body inline")
	flags.StringVar(&options.idempotencyKey, "idempotency-key", "", "override the derived Idempotency-Key of a mutation")
	root.AddCommand(call)
	return root
}

func (a *app) schemaCommand() *cobra.Command {
	return &cobra.Command{
		Use:     "schema <operation>",
		Short:   "Print the live request schema of exactly one operation",
		Example: "reelbolt schema runs.create",
		Args:    cobra.ExactArgs(1),
		RunE: func(cmd *cobra.Command, args []string) error {
			a.defaultJSONWhenPiped()
			return a.runDescribe(cmd.Context(), "schema", args[0], false)
		},
	}
}

func (a *app) loadSpec(ctx context.Context, operation string) (config configHolder, document *openapi.Document, err error) {
	cfg, client, err := a.setup(operation)
	if err != nil {
		return configHolder{}, nil, err
	}
	document, err = a.specs.Fetch(ctx, client, cfg.Server.String())
	return configHolder{cfg: cfg, client: client}, document, err
}

func (a *app) runAPIList(ctx context.Context) error {
	_, document, err := a.loadSpec(ctx, "api.list")
	if err != nil {
		return err
	}
	entries := make([]apiListEntry, 0, len(document.Operations))
	var text strings.Builder
	for _, op := range document.Operations {
		entries = append(entries, apiListEntry{Name: op.Name, Method: op.Method, Path: op.Path, Scopes: op.Scopes})
		fmt.Fprintf(&text, "%s  %s %s  %s\n", op.Name, op.Method, op.Path, strings.Join(op.Scopes, ","))
	}
	if a.flags.JSON {
		return a.out.Result("api.list", entries)
	}
	return a.out.Result("api.list", strings.TrimRight(text.String(), "\n"))
}

func (a *app) runDescribe(ctx context.Context, operation, name string, full bool) error {
	holder, document, err := a.loadSpec(ctx, operation)
	if err != nil {
		return err
	}
	op, err := a.findServed(holder.cfg, document, name)
	if err != nil {
		return err
	}
	detail := apiDetail{
		Name:       op.Name,
		Method:     op.Method,
		Path:       op.Path,
		Scopes:     op.Scopes,
		Parameters: op.Parameters,
		Body:       document.Resolve(op.BodySchema),
		BodyNeeded: op.BodyRequired,
	}
	if full {
		detail.Summary = op.Summary
		detail.Description = op.Description
		detail.Tags = op.Tags
		detail.Call = "reelbolt api call " + op.Name
	}
	if detail.Parameters == nil {
		detail.Parameters = []openapi.Parameter{}
	}
	return a.out.Result(operation, detail)
}

func (a *app) findServed(cfg config.Config, document *openapi.Document, name string) (openapi.Operation, error) {
	op, err := findOperation(document, name)
	if err == nil || cfg.Target.Kind != targets.KindLocal {
		return op, err
	}
	for _, known := range verbs.Operations {
		if known.Name == name {
			return openapi.Operation{}, exitcode.New(exitcode.Unavailable, "NOT_AVAILABLE_LOCALLY", fmt.Sprintf("%s is not served by the local engine; use --target %s", name, a.hostedSuggestion()))
		}
	}
	return op, err
}

func (a *app) hostedSuggestion() string {
	file, err := targets.Load(targets.Path(a.env.Getenv, runtime.GOOS))
	if err == nil {
		for _, name := range file.Names() {
			if file.Targets[name].Kind == targets.KindHosted {
				return name
			}
		}
	}
	return "<a hosted target>"
}

func findOperation(document *openapi.Document, name string) (openapi.Operation, error) {
	if op, ok := document.Find(name); ok {
		return op, nil
	}
	return openapi.Operation{}, exitcode.New(exitcode.Usage, "unknown_operation", fmt.Sprintf("no operation named %q; run reelbolt api list or reelbolt search", name))
}

func (a *app) runCall(ctx context.Context, name string, options callOptions) error {
	session, err := a.openSession(ctx, "api.call")
	if err != nil {
		return err
	}
	if session.cfg.DryRun {
		preview, err := session.preview(ctx, name, options)
		if err != nil {
			return err
		}
		return a.out.Result("api.call", preview)
	}
	response, err := session.send(ctx, name, options)
	if err != nil {
		return err
	}
	return a.out.Result("api.call", callResult(response))
}

func callResult(response *httpx.Response) any {
	switch {
	case len(bytes.TrimSpace(response.Body)) == 0:
		return json.RawMessage(fmt.Sprintf(`{"status":%d}`, response.Status))
	case !json.Valid(response.Body):
		return strings.TrimSuffix(string(response.Body), "\n")
	}
	return json.RawMessage(response.Body)
}

func (a *app) buildCall(cfg config.Config, document *openapi.Document, op openapi.Operation, options callOptions) (httpx.Request, error) {
	params, err := parsePairs("--param", options.params)
	if err != nil {
		return httpx.Request{}, err
	}
	queries, err := parsePairs("--query", options.queries)
	if err != nil {
		return httpx.Request{}, err
	}
	path, err := substitutePath(op, params)
	if err != nil {
		return httpx.Request{}, err
	}
	body, err := a.readBody(cfg, document, op, options)
	if err != nil {
		return httpx.Request{}, err
	}
	if err := requireBodyFields(op.Name, body); err != nil {
		return httpx.Request{}, err
	}
	request := httpx.Request{Method: op.Method, Path: path, Body: body}
	if len(queries) > 0 {
		request.Query = url.Values{}
		for _, pair := range queries {
			request.Query.Add(pair[0], pair[1])
		}
	}
	if op.Method != http.MethodGet && op.Method != http.MethodHead {
		key := options.idempotencyKey
		if key != "" && !validIdempotencyKey(key) {
			return httpx.Request{}, exitcode.New(exitcode.Usage, "idempotency_key_invalid", "--idempotency-key must be printable ASCII of at most 255 characters")
		}
		if key == "" {
			key = IdempotencyKey(op.Name, path, request.Query, body)
		}
		request.Header = http.Header{"Idempotency-Key": []string{key}}
	}
	return request, nil
}

func IdempotencyKey(operation, path string, query url.Values, body []byte) string {
	canonical := body
	var compact bytes.Buffer
	if json.Compact(&compact, body) == nil {
		canonical = compact.Bytes()
	}
	digest := sha256.New()
	digest.Write([]byte(operation + "\n" + path + "\n" + query.Encode() + "\n"))
	digest.Write(canonical)
	return "rb-" + hex.EncodeToString(digest.Sum(nil))[:40]
}

func parsePairs(flag string, values []string) ([][2]string, error) {
	pairs := make([][2]string, 0, len(values))
	for _, value := range values {
		key, rest, found := strings.Cut(value, "=")
		if !found || key == "" {
			return nil, exitcode.New(exitcode.Usage, "pair_invalid", fmt.Sprintf("%s expects name=value, got %q", flag, value))
		}
		pairs = append(pairs, [2]string{key, rest})
	}
	return pairs, nil
}

func safeSegment(value string) bool {
	candidates := []string{value}
	if decoded, err := url.PathUnescape(value); err == nil {
		candidates = append(candidates, decoded)
	}
	for _, candidate := range candidates {
		if candidate == "" || candidate == "." || candidate == ".." || strings.ContainsAny(candidate, "/\\") {
			return false
		}
	}
	return true
}

func substitutePath(op openapi.Operation, params [][2]string) (string, error) {
	values := map[string]string{}
	for _, pair := range params {
		values[pair[0]] = pair[1]
	}
	declared := map[string]bool{}
	path := op.Path
	for _, parameter := range op.Parameters {
		if parameter.In != "path" {
			continue
		}
		declared[parameter.Name] = true
		value, ok := values[parameter.Name]
		if !ok || value == "" {
			return "", exitcode.New(exitcode.Usage, "missing_param", fmt.Sprintf("path parameter %q is required: --param %s=<value>", parameter.Name, parameter.Name))
		}
		if !safeSegment(value) {
			return "", exitcode.New(exitcode.Usage, "param_invalid", fmt.Sprintf("path parameter %q must be a single path segment", parameter.Name))
		}
		path = strings.ReplaceAll(path, "{"+parameter.Name+"}", url.PathEscape(value))
	}
	unknown := []string{}
	for key := range values {
		if !declared[key] {
			unknown = append(unknown, key)
		}
	}
	if len(unknown) > 0 {
		sort.Strings(unknown)
		return "", exitcode.New(exitcode.Usage, "unknown_param", fmt.Sprintf("%s has no path parameter %s; use --query for query parameters", op.Name, strings.Join(unknown, ", ")))
	}
	return path, nil
}

func (a *app) readBody(cfg config.Config, document *openapi.Document, op openapi.Operation, options callOptions) ([]byte, error) {
	sources := 0
	for _, used := range []bool{options.file != "", options.stdin, options.body != ""} {
		if used {
			sources++
		}
	}
	if sources > 1 {
		return nil, exitcode.New(exitcode.Usage, "body_conflict", "use only one of --file, --stdin and --body")
	}
	var body []byte
	var err error
	expand := false
	if options.raw != nil {
		return options.raw, nil
	}
	switch {
	case options.file != "":
		body, err = readPayloadFile(cfg, options.file)
	case options.stdin:
		body, err = payload.ReadStdin(a.stdin(), payload.MaxBytes)
	case options.body != "":
		body = []byte(options.body)
		expand = true
	default:
		return nil, nil
	}
	if err != nil {
		return nil, err
	}
	if !json.Valid(body) {
		return nil, exitcode.New(exitcode.Usage, "body_invalid", "the request body is not valid JSON")
	}
	if !expand {
		return body, nil
	}
	return expandFileFields(cfg, document, op, body)
}

func readPayloadFile(cfg config.Config, rel string) ([]byte, error) {
	root, err := payload.Root(cfg)
	if err != nil {
		return nil, err
	}
	return payload.Resolve(root, rel)
}

func expandFileFields(cfg config.Config, document *openapi.Document, op openapi.Operation, body []byte) ([]byte, error) {
	var fields map[string]json.RawMessage
	if json.Unmarshal(body, &fields) != nil {
		return body, nil
	}
	var schema struct {
		Properties map[string]struct {
			Type       string          `json:"type"`
			Properties json.RawMessage `json:"properties"`
			Items      json.RawMessage `json:"items"`
		} `json:"properties"`
	}
	_ = json.Unmarshal(document.Resolve(op.BodySchema), &schema)
	root := ""
	changed := false
	for name, raw := range fields {
		var text string
		if json.Unmarshal(raw, &text) != nil || !strings.HasPrefix(text, "@") {
			continue
		}
		if strings.HasPrefix(text, "@@") {
			fields[name], _ = json.Marshal(text[1:])
			changed = true
			continue
		}
		property := schema.Properties[name]
		structured := property.Type == "object" || property.Type == "array" || len(property.Properties) > 0 || len(property.Items) > 0
		if !structured {
			if _, err := payload.ExpandArg("", text, false); err != nil {
				return nil, err
			}
		}
		if root == "" {
			resolved, err := payload.Root(cfg)
			if err != nil {
				return nil, err
			}
			root = resolved
		}
		expanded, err := payload.ExpandArg(root, text, true)
		if err != nil {
			return nil, err
		}
		if !json.Valid([]byte(expanded)) {
			return nil, exitcode.New(exitcode.Usage, "body_invalid", "the file for field "+name+" is not valid JSON")
		}
		fields[name] = json.RawMessage(expanded)
		changed = true
	}
	if !changed {
		return body, nil
	}
	return json.Marshal(fields)
}

func validIdempotencyKey(key string) bool {
	if len(key) > 255 {
		return false
	}
	for _, r := range key {
		if r < 0x20 || r > 0x7e {
			return false
		}
	}
	return true
}

var requiredBodyFields = map[string][]string{
	"timelines.ops.apply": {"baseRevision"},
}

func requireBodyFields(operation string, body []byte) error {
	fields := requiredBodyFields[operation]
	if len(fields) == 0 {
		return nil
	}
	var present map[string]json.RawMessage
	if json.Unmarshal(body, &present) != nil {
		present = nil
	}
	for _, field := range fields {
		if value, ok := present[field]; !ok || string(value) == "null" {
			return exitcode.New(exitcode.Usage, "base_revision_required", operation+" needs "+field+" in the body: read the timeline first and send the revision you saw")
		}
	}
	return nil
}
