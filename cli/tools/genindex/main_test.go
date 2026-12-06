package main

import (
	"bytes"
	"os"
	"testing"
)

func TestCommittedIndexMatchesRegeneration(t *testing.T) {
	generated, err := Generate("../../"+defaultOpenAPI, "../../"+defaultDocs)
	if err != nil {
		t.Fatal(err)
	}
	again, err := Generate("../../"+defaultOpenAPI, "../../"+defaultDocs)
	if err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(generated, again) {
		t.Fatal("generation is not deterministic")
	}
	committed, err := os.ReadFile("../../" + defaultOut)
	if err != nil {
		t.Fatal(err)
	}
	if !bytes.Equal(generated, committed) {
		t.Fatal("docs-site/static/api/index.json is stale; run go run ./tools/genindex from cli/")
	}
}
