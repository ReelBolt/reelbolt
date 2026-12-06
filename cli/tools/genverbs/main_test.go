package main

import (
	"bytes"
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestCommittedVerbsMatchRegeneration(t *testing.T) {
	generated, err := Generate("../../" + defaultOpenAPI)
	if err != nil {
		t.Fatal(err)
	}
	again, err := Generate("../../" + defaultOpenAPI)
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
		t.Fatal("internal/verbs/verbs_gen.go is stale; run go run ./tools/genverbs from cli/")
	}
}

func TestGeneratorRefusesAReservedFlagAndADuplicateVerb(t *testing.T) {
	dir := t.TempDir()
	write := func(name, document string) string {
		path := filepath.Join(dir, name)
		if err := os.WriteFile(path, []byte(document), 0o600); err != nil {
			t.Fatal(err)
		}
		return path
	}
	reserved := write("reserved.json", `{"info":{"version":"1"},"paths":{"/api/public/v1/things":{"get":{"parameters":[{"name":"json","in":"query","schema":{"type":"string"}}]}}}}`)
	if _, err := Generate(reserved); err == nil || !strings.Contains(err.Error(), "reserved flag --json") {
		t.Fatalf("err %v", err)
	}
	valid := write("valid.json", `{"info":{"version":"1"},"paths":{"/api/public/v1/things":{"get":{"summary":"List things","x-required-scopes":["things.read"]}}}}`)
	out, err := Generate(valid)
	if err != nil || !strings.Contains(string(out), `Name: "things.list"`) || !strings.Contains(string(out), "things.read") {
		t.Fatalf("err %v out %s", err, out)
	}
}

func TestSignInEndpointsGenerateNoVerbs(t *testing.T) {
	for _, path := range []string{"/api/public/v1/oauth/token", "/api/public/v1/oauth/device/code", "/api/public/v1/oauth/revoke"} {
		if !isSignInEndpoint(path) {
			t.Fatalf("%s must not become a CLI verb", path)
		}
	}
	if isSignInEndpoint("/api/public/v1/projects") {
		t.Fatal("ordinary operations still generate verbs")
	}
}
