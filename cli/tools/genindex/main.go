package main

import (
	"encoding/json"
	"flag"
	"fmt"
	"os"

	"github.com/ReelBolt/reelbolt/cli/internal/index"
	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
)

const (
	defaultOpenAPI = "internal/openapi/testdata/openapi-v1.json"
	defaultDocs    = "../docs/user-guide/api"
	defaultOut     = "../docs-site/static/api/index.json"
)

func Generate(openAPIPath, docsDirectory string) ([]byte, error) {
	body, err := os.ReadFile(openAPIPath)
	if err != nil {
		return nil, err
	}
	document, err := openapi.Parse(body)
	if err != nil {
		return nil, err
	}
	pages, err := index.LoadPages(docsDirectory)
	if err != nil {
		return nil, err
	}
	encoded, err := json.MarshalIndent(index.Build(document, pages), "", "  ")
	if err != nil {
		return nil, err
	}
	return append(encoded, '\n'), nil
}

func main() {
	openAPIPath := flag.String("openapi", defaultOpenAPI, "OpenAPI document to index")
	docsDirectory := flag.String("docs", defaultDocs, "directory of API user-guide pages")
	out := flag.String("out", defaultOut, "index file to write")
	flag.Parse()
	encoded, err := Generate(*openAPIPath, *docsDirectory)
	if err == nil {
		err = os.WriteFile(*out, encoded, 0o644)
	}
	if err != nil {
		fmt.Fprintln(os.Stderr, "genindex:", err)
		os.Exit(1)
	}
}
