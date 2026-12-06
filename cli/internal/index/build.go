package index

import (
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strings"

	"github.com/ReelBolt/reelbolt/cli/internal/openapi"
)

const (
	docsURLPrefix   = "/docs/api/"
	summaryMaxRunes = 140
)

func Build(document *openapi.Document, pages []Page) *Index {
	built := &Index{
		Version:       Version,
		GeneratedFrom: document.Digest,
		Operations:    make([]Operation, 0, len(document.Operations)),
		Pages:         pages,
	}
	slugs := map[string]string{}
	for _, page := range pages {
		slugs[strings.TrimPrefix(page.URL, docsURLPrefix)] = page.URL
	}
	for _, operation := range document.Operations {
		entity := strings.SplitN(operation.Name, ".", 2)[0]
		built.Operations = append(built.Operations, Operation{
			Name:    operation.Name,
			Command: "reelbolt api call " + operation.Name,
			Summary: Summarize(operation),
			Method:  operation.Method,
			Path:    operation.Path,
			Scopes:  operation.Scopes,
			Docs:    slugs[entity],
		})
	}
	return built
}

func Summarize(operation openapi.Operation) string {
	if operation.Summary != "" {
		return operation.Summary
	}
	parts := strings.Split(operation.Name, ".")
	text := strings.ReplaceAll(strings.Join(parts, " "), "-", " ")
	return strings.ToUpper(text[:1]) + text[1:]
}

func LoadPages(directory string) ([]Page, error) {
	var pages []Page
	entries, err := filepath.Glob(filepath.Join(directory, "*.md"))
	if err != nil {
		return nil, err
	}
	sort.Strings(entries)
	for _, entry := range entries {
		raw, err := os.ReadFile(entry)
		if err != nil {
			return nil, err
		}
		front := frontMatter(string(raw))
		title := front["title"]
		if title == "" {
			title = firstHeading(string(raw))
		}
		if title == "" {
			return nil, fmt.Errorf("%s has no title", entry)
		}
		slug := strings.TrimSuffix(filepath.Base(entry), ".md")
		url := docsURLPrefix + slug
		if slug == "index" {
			url = docsURLPrefix
		}
		pages = append(pages, Page{Title: title, Summary: firstSentence(front["description"]), URL: url})
	}
	return pages, nil
}

func firstHeading(text string) string {
	for _, line := range strings.Split(strings.ReplaceAll(text, "\r\n", "\n"), "\n") {
		if heading, found := strings.CutPrefix(line, "# "); found {
			return strings.TrimSpace(heading)
		}
	}
	return ""
}

func frontMatter(text string) map[string]string {
	values := map[string]string{}
	lines := strings.Split(strings.ReplaceAll(text, "\r\n", "\n"), "\n")
	if len(lines) == 0 || lines[0] != "---" {
		return values
	}
	for _, line := range lines[1:] {
		if line == "---" {
			break
		}
		key, value, found := strings.Cut(line, ":")
		if found {
			values[strings.TrimSpace(key)] = strings.Trim(strings.TrimSpace(value), `"'`)
		}
	}
	return values
}

func firstSentence(text string) string {
	if cut := strings.Index(text, ". "); cut >= 0 {
		text = text[:cut+1]
	}
	runes := []rune(text)
	if len(runes) > summaryMaxRunes {
		return strings.TrimSpace(string(runes[:summaryMaxRunes-1])) + "…"
	}
	return text
}
