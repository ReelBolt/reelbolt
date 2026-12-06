package index

import (
	"os"
	"testing"

	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
)

func fixtureIndex(t *testing.T) *Index {
	t.Helper()
	body, err := os.ReadFile("../openapi/testdata/openapi-v1.json")
	if err != nil {
		t.Fatal(err)
	}
	document, err := openapi.Parse(body)
	if err != nil {
		t.Fatal(err)
	}
	pages, err := LoadPages("../../../docs/user-guide/api")
	if err != nil {
		t.Fatal(err)
	}
	return Build(document, pages)
}

func TestSearchIsDeterministicAndFindsTheOperation(t *testing.T) {
	built := fixtureIndex(t)
	first := built.SearchOperations("stop a run", 5)
	second := built.SearchOperations("stop a run", 5)
	if len(first) == 0 || first[0].Name != "runs.stop" {
		t.Fatalf("top hit = %+v", first)
	}
	for i := range first {
		if first[i].Name != second[i].Name {
			t.Fatal("ranking is not deterministic")
		}
	}
	if hits := built.SearchOperations("qqqq", 5); len(hits) != 0 {
		t.Fatalf("hits = %+v", hits)
	}
	if pages := built.SearchPages("webhook signature", 3); len(pages) == 0 || pages[0].Title != "Webhooks" {
		t.Fatalf("pages = %+v", pages)
	}
}
