package index

import (
	"math"
	"sort"
	"strings"
	"unicode"
)

const (
	bm25K1 = 1.2
	bm25B  = 0.75
)

var stopwords = map[string]bool{
	"a": true, "an": true, "the": true, "to": true, "of": true, "for": true, "in": true,
	"on": true, "and": true, "or": true, "my": true, "how": true, "do": true, "i": true,
	"with": true, "is": true, "it": true,
}

type Hit struct {
	Index int
	Score float64
}

func Tokens(text string) []string {
	fields := strings.FieldsFunc(strings.ToLower(text), func(r rune) bool {
		return !unicode.IsLetter(r) && !unicode.IsDigit(r)
	})
	tokens := make([]string, 0, len(fields))
	for _, field := range fields {
		if stopwords[field] {
			continue
		}
		tokens = append(tokens, stem(field))
	}
	return tokens
}

func stem(word string) string {
	switch {
	case len(word) > 4 && strings.HasSuffix(word, "ies"):
		return word[:len(word)-3] + "y"
	case len(word) > 3 && strings.HasSuffix(word, "s") && !strings.HasSuffix(word, "ss"):
		return word[:len(word)-1]
	}
	return word
}

func Rank(query string, documents [][]string, limit int) []Hit {
	terms := Tokens(query)
	if len(terms) == 0 || len(documents) == 0 {
		return nil
	}
	frequency := make([]map[string]int, len(documents))
	containing := map[string]int{}
	total := 0
	for i, tokens := range documents {
		frequency[i] = map[string]int{}
		for _, token := range tokens {
			frequency[i][token]++
		}
		for token := range frequency[i] {
			containing[token]++
		}
		total += len(tokens)
	}
	average := float64(total) / float64(len(documents))
	if average == 0 {
		return nil
	}
	count := float64(len(documents))
	hits := []Hit{}
	for i, tokens := range documents {
		score := 0.0
		for _, term := range terms {
			tf := float64(frequency[i][term])
			if tf == 0 {
				continue
			}
			df := float64(containing[term])
			idf := math.Log(1 + (count-df+0.5)/(df+0.5))
			score += idf * tf * (bm25K1 + 1) / (tf + bm25K1*(1-bm25B+bm25B*float64(len(tokens))/average))
		}
		if score > 0 {
			hits = append(hits, Hit{Index: i, Score: score})
		}
	}
	sort.SliceStable(hits, func(a, b int) bool {
		if hits[a].Score != hits[b].Score {
			return hits[a].Score > hits[b].Score
		}
		return hits[a].Index < hits[b].Index
	})
	if limit > 0 && len(hits) > limit {
		hits = hits[:limit]
	}
	return hits
}

func (i *Index) SearchOperations(query string, limit int) []Operation {
	documents := make([][]string, len(i.Operations))
	for n, operation := range i.Operations {
		name := Tokens(operation.Name)
		tokens := append(append([]string{}, name...), name...)
		tokens = append(tokens, Tokens(operation.Summary+" "+operation.Path+" "+strings.Join(operation.Scopes, " "))...)
		documents[n] = tokens
	}
	found := []Operation{}
	for _, hit := range Rank(query, documents, limit) {
		found = append(found, i.Operations[hit.Index])
	}
	return found
}

func (i *Index) SearchPages(query string, limit int) []Page {
	documents := make([][]string, len(i.Pages))
	for n, page := range i.Pages {
		title := Tokens(page.Title)
		documents[n] = append(append(append([]string{}, title...), title...), Tokens(page.Summary)...)
	}
	found := []Page{}
	for _, hit := range Rank(query, documents, limit) {
		found = append(found, i.Pages[hit.Index])
	}
	return found
}
