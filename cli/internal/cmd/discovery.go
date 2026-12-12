package cmd

import (
	"context"
	"fmt"
	"os"
	"strings"

	"github.com/spf13/cobra"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
	"github.com/ReelBolt/reelbolt/cli/internal/index"
	"github.com/ReelBolt/reelbolt/cli/internal/targets"
)

const (
	maxOperationHits = 5
	maxDocHits       = 3
	maxDocsCommand   = 5
)

type configHolder struct {
	cfg    config.Config
	client *httpx.Client
}

type toolHit struct {
	Name    string `json:"name"`
	Summary string `json:"summary"`
	Next    string `json:"next"`
}

type docHit struct {
	Title   string `json:"title"`
	Summary string `json:"summary"`
	URL     string `json:"url,omitempty"`
	Next    string `json:"next"`
}

type searchResult struct {
	Tools []toolHit `json:"tools"`
	Docs  []docHit  `json:"docs"`
}

func (a *app) searchCommand() *cobra.Command {
	return &cobra.Command{
		Use:     "search <task>",
		Short:   "Find the operations and docs for a task",
		Example: `reelbolt search "start a run from a template"`,
		Args:    cobra.ExactArgs(1),
		RunE: func(cmd *cobra.Command, args []string) error {
			a.defaultJSONWhenPiped()
			return a.runSearch(cmd.Context(), args[0])
		},
	}
}

func (a *app) docsCommand() *cobra.Command {
	return &cobra.Command{
		Use:     "docs <topic>",
		Short:   "Find the documentation pages for a topic",
		Example: `reelbolt docs "webhook signatures"`,
		Args:    cobra.ExactArgs(1),
		RunE: func(cmd *cobra.Command, args []string) error {
			a.defaultJSONWhenPiped()
			return a.runDocs(cmd.Context(), args[0])
		},
	}
}

func (a *app) defaultJSONWhenPiped() {
	if !a.flags.JSON && !isTerminalWriter(a.env.Stdout) {
		a.flags.JSON = true
	}
}

func isTerminalWriter(writer any) bool {
	file, ok := writer.(*os.File)
	if !ok {
		return false
	}
	info, err := file.Stat()
	return err == nil && info.Mode()&os.ModeCharDevice != 0
}

func (a *app) fetchIndex(ctx context.Context, operation string) (*index.Index, configHolder, error) {
	cfg, _, err := a.setup(operation)
	if err != nil {
		return nil, configHolder{}, err
	}
	client, err := httpx.New(httpx.Options{Server: cfg.Server, Proxy: cfg.Proxy, NoProxy: cfg.NoProxy, CACert: cfg.CACert})
	if err != nil {
		return nil, configHolder{}, err
	}
	if cfg.DryRun {
		return nil, configHolder{cfg: cfg, client: client}, nil
	}
	published, err := index.Fetch(ctx, client)
	return published, configHolder{cfg: cfg, client: client}, err
}

func (a *app) runSearch(ctx context.Context, query string) error {
	published, holder, err := a.fetchIndex(ctx, "search")
	if err != nil {
		return err
	}
	if holder.cfg.DryRun {
		return a.dryRunIndex(holder, "search")
	}
	result := searchResult{Tools: []toolHit{}, Docs: []docHit{}}
	var lines []string
	operations, err := a.servedOperations(ctx, holder, published, query)
	if err != nil {
		return err
	}
	for _, operation := range operations {
		next := "reelbolt schema " + operation.Name
		result.Tools = append(result.Tools, toolHit{Name: operation.Name, Summary: operation.Summary, Next: next})
		lines = append(lines, fmt.Sprintf("%s  %s  -> %s", operation.Name, operation.Summary, next))
	}
	for _, page := range published.SearchPages(query, maxDocHits) {
		next := fmt.Sprintf("reelbolt docs %q", page.Title)
		result.Docs = append(result.Docs, docHit{Title: page.Title, Summary: page.Summary, URL: page.URL, Next: next})
		lines = append(lines, fmt.Sprintf("doc: %s  %s  -> %s", page.Title, page.Summary, next))
	}
	if a.flags.JSON {
		return a.out.Result("search", result)
	}
	return a.writeLines("search", lines)
}

func (a *app) runDocs(ctx context.Context, topic string) error {
	published, holder, err := a.fetchIndex(ctx, "docs")
	if err != nil {
		return err
	}
	if holder.cfg.DryRun {
		return a.dryRunIndex(holder, "docs")
	}
	hits := []docHit{}
	var lines []string
	for _, page := range published.SearchPages(topic, maxDocsCommand) {
		hits = append(hits, docHit{Title: page.Title, Summary: page.Summary, URL: page.URL, Next: page.URL})
		lines = append(lines, fmt.Sprintf("%s  %s  %s", page.Title, page.Summary, holder.cfg.Server.String()+page.URL))
	}
	if a.flags.JSON {
		return a.out.Result("docs", map[string][]docHit{"docs": hits})
	}
	return a.writeLines("docs", lines)
}

func (a *app) writeLines(operation string, lines []string) error {
	if len(lines) == 0 {
		return nil
	}
	return a.out.Result(operation, strings.Join(lines, "\n"))
}

func (a *app) dryRunIndex(holder configHolder, operation string) error {
	preview, err := holder.client.Preview(httpx.Request{Method: "GET", Path: index.Path})
	if err != nil {
		return err
	}
	return a.out.Result(operation, preview)
}

func (a *app) servedOperations(ctx context.Context, holder configHolder, published *index.Index, query string) ([]index.Operation, error) {
	if holder.cfg.Target.Kind != targets.KindLocal {
		return published.SearchOperations(query, maxOperationHits), nil
	}
	document, err := a.specs.Fetch(ctx, holder.client, holder.cfg.Server.String())
	if err != nil {
		return nil, err
	}
	var served []index.Operation
	for _, operation := range published.SearchOperations(query, len(published.Operations)) {
		if _, ok := document.Find(operation.Name); ok {
			served = append(served, operation)
		}
	}
	if len(served) > maxOperationHits {
		served = served[:maxOperationHits]
	}
	return served, nil
}
