package openapi

import (
	"os"
	"testing"
)

func TestFixtureNamesAreUniqueAndPrintable(t *testing.T) {
	body, err := os.ReadFile("testdata/openapi-v1.json")
	if err != nil {
		t.Fatal(err)
	}
	document, err := Parse(body)
	if err != nil {
		t.Fatal(err)
	}
	seen := map[string]string{}
	for _, op := range document.Operations {
		t.Logf("%-40s %-6s %s", op.Name, op.Method, op.Path)
		if previous, dup := seen[op.Name]; dup {
			t.Errorf("name %s used by %s and %s %s", op.Name, previous, op.Method, op.Path)
		}
		seen[op.Name] = op.Method + " " + op.Path
	}
}
