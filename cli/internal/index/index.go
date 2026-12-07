package index

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
	"github.com/ReelBolt/reelbolt/cli/internal/httpx"
)

const (
	Path    = "/docs/api/index.json"
	Version = 1
)

type Operation struct {
	Name    string   `json:"name"`
	Command string   `json:"command"`
	Summary string   `json:"summary"`
	Method  string   `json:"method"`
	Path    string   `json:"path"`
	Scopes  []string `json:"scopes"`
	Docs    string   `json:"docs"`
}

type Page struct {
	Title   string `json:"title"`
	Summary string `json:"summary"`
	URL     string `json:"url"`
}

type Index struct {
	Version       int         `json:"version"`
	GeneratedFrom string      `json:"generatedFrom"`
	Operations    []Operation `json:"operations"`
	Pages         []Page      `json:"pages"`
}

func Fetch(ctx context.Context, client *httpx.Client) (*Index, error) {
	response, err := client.Do(ctx, httpx.Request{Method: http.MethodGet, Path: Path})
	if err != nil {
		typed := exitcode.Ensure(err)
		return nil, exitcode.New(exitcode.Network, "index_unreachable", "the published index could not be reached: "+typed.Message)
	}
	if response.Status != http.StatusOK {
		return nil, exitcode.New(exitcode.Network, "index_unreachable", fmt.Sprintf("the published index answered HTTP %d at %s", response.Status, Path))
	}
	var parsed Index
	if err := json.Unmarshal(response.Body, &parsed); err != nil || parsed.Version != Version {
		return nil, exitcode.New(exitcode.Network, "index_invalid", "the published index is not a version 1 index")
	}
	return &parsed, nil
}
