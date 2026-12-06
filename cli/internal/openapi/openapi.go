package openapi

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"sort"
	"strings"
)

const maxResolveDepth = 8

var methodOrder = []string{"get", "post", "put", "patch", "delete"}

type Parameter struct {
	Name        string          `json:"name"`
	In          string          `json:"in"`
	Required    bool            `json:"required"`
	Description string          `json:"description,omitempty"`
	Schema      json.RawMessage `json:"schema,omitempty"`
}

type Operation struct {
	Name         string
	Method       string
	Path         string
	Summary      string
	Description  string
	Tags         []string
	Scopes       []string
	Security     []string
	Parameters   []Parameter
	BodySchema   json.RawMessage
	BodyRequired bool
}

type Document struct {
	Version    string
	Digest     string
	Operations []Operation
	schemas    map[string]json.RawMessage
}

type rawParameter struct {
	Ref string `json:"$ref"`
	Parameter
}

type rawOperation struct {
	OperationID string                `json:"operationId"`
	Summary     string                `json:"summary"`
	Description string                `json:"description"`
	Tags        []string              `json:"tags"`
	Scopes      []string              `json:"x-required-scopes"`
	Security    []map[string][]string `json:"security"`
	Parameters  []rawParameter        `json:"parameters"`
	RequestBody *struct {
		Required bool `json:"required"`
		Content  map[string]struct {
			Schema json.RawMessage `json:"schema"`
		} `json:"content"`
	} `json:"requestBody"`
}

type rawDocument struct {
	Info struct {
		Version string `json:"version"`
	} `json:"info"`
	Paths      map[string]map[string]json.RawMessage `json:"paths"`
	Components struct {
		Schemas    map[string]json.RawMessage `json:"schemas"`
		Parameters map[string]Parameter       `json:"parameters"`
	} `json:"components"`
}

func Digest(body []byte) string {
	sum := sha256.Sum256(body)
	return "sha256:" + hex.EncodeToString(sum[:])
}

func Parse(body []byte) (*Document, error) {
	var raw rawDocument
	if err := json.Unmarshal(body, &raw); err != nil {
		return nil, fmt.Errorf("the OpenAPI document is not valid JSON: %w", err)
	}
	if len(raw.Paths) == 0 {
		return nil, fmt.Errorf("the OpenAPI document has no paths")
	}
	document := &Document{Version: raw.Info.Version, Digest: Digest(body), schemas: raw.Components.Schemas}
	paths := make([]string, 0, len(raw.Paths))
	for path := range raw.Paths {
		paths = append(paths, path)
	}
	sort.Strings(paths)
	used := map[string]int{}
	for _, path := range paths {
		item := raw.Paths[path]
		var shared []rawParameter
		if encoded, ok := item["parameters"]; ok {
			if err := json.Unmarshal(encoded, &shared); err != nil {
				return nil, fmt.Errorf("path %s: parameters are malformed: %w", path, err)
			}
		}
		for _, method := range methodOrder {
			encoded, ok := item[method]
			if !ok {
				continue
			}
			var op rawOperation
			if err := json.Unmarshal(encoded, &op); err != nil {
				return nil, fmt.Errorf("%s %s is malformed: %w", strings.ToUpper(method), path, err)
			}
			operation := buildOperation(method, path, op, shared, raw.Components.Parameters)
			used[operation.Name]++
			if used[operation.Name] > 1 {
				operation.Name = fmt.Sprintf("%s-%d", operation.Name, used[operation.Name])
			}
			document.Operations = append(document.Operations, operation)
		}
	}
	sort.SliceStable(document.Operations, func(i, j int) bool {
		return document.Operations[i].Name < document.Operations[j].Name
	})
	return document, nil
}

func buildOperation(method, path string, op rawOperation, shared []rawParameter, components map[string]Parameter) Operation {
	name := op.OperationID
	if name == "" {
		name = DeriveName(method, path)
	}
	operation := Operation{
		Name:        name,
		Method:      strings.ToUpper(method),
		Path:        path,
		Summary:     op.Summary,
		Description: op.Description,
		Tags:        op.Tags,
		Scopes:      append([]string{}, op.Scopes...),
		Security:    securityNames(op.Security),
	}
	index := map[string]int{}
	for _, candidate := range append(append([]rawParameter{}, shared...), op.Parameters...) {
		parameter := candidate.Parameter
		if candidate.Ref != "" {
			resolved, ok := components[candidate.Ref[strings.LastIndex(candidate.Ref, "/")+1:]]
			if !ok {
				continue
			}
			parameter = resolved
		}
		key := parameter.In + ":" + parameter.Name
		if at, seen := index[key]; seen {
			operation.Parameters[at] = parameter
			continue
		}
		index[key] = len(operation.Parameters)
		operation.Parameters = append(operation.Parameters, parameter)
	}
	if op.RequestBody != nil {
		operation.BodyRequired = op.RequestBody.Required
		content, ok := op.RequestBody.Content["application/json"]
		if !ok {
			keys := make([]string, 0, len(op.RequestBody.Content))
			for key := range op.RequestBody.Content {
				keys = append(keys, key)
			}
			sort.Strings(keys)
			if len(keys) > 0 {
				content = op.RequestBody.Content[keys[0]]
			}
		}
		operation.BodySchema = content.Schema
	}
	return operation
}

func securityNames(requirements []map[string][]string) []string {
	names := []string{}
	for _, requirement := range requirements {
		for name := range requirement {
			names = append(names, name)
		}
	}
	sort.Strings(names)
	return names
}

func (d *Document) Find(name string) (Operation, bool) {
	for _, operation := range d.Operations {
		if operation.Name == name {
			return operation, true
		}
	}
	return Operation{}, false
}

func (d *Document) Resolve(schema json.RawMessage) json.RawMessage {
	if len(schema) == 0 {
		return nil
	}
	var value any
	if err := json.Unmarshal(schema, &value); err != nil {
		return schema
	}
	encoded, err := json.Marshal(d.inline(value, nil, 0))
	if err != nil {
		return schema
	}
	return encoded
}

func (d *Document) inline(value any, stack []string, depth int) any {
	switch typed := value.(type) {
	case map[string]any:
		if ref, ok := typed["$ref"].(string); ok {
			name := ref[strings.LastIndex(ref, "/")+1:]
			target, found := d.schemas[name]
			if !found || depth >= maxResolveDepth || contains(stack, name) {
				return map[string]any{"$ref": ref}
			}
			var resolved any
			if json.Unmarshal(target, &resolved) != nil {
				return map[string]any{"$ref": ref}
			}
			return d.inline(resolved, append(append([]string{}, stack...), name), depth+1)
		}
		result := make(map[string]any, len(typed))
		for key, child := range typed {
			if key == "example" || key == "examples" {
				continue
			}
			result[key] = d.inline(child, stack, depth)
		}
		return result
	case []any:
		result := make([]any, len(typed))
		for i, child := range typed {
			result[i] = d.inline(child, stack, depth)
		}
		return result
	}
	return value
}

func contains(values []string, target string) bool {
	for _, value := range values {
		if value == target {
			return true
		}
	}
	return false
}
