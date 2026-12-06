package openapi

import "strings"

const pathPrefix = "/api/public/v1"

var verbByMethod = map[string]string{
	"PUT":    "replace",
	"PATCH":  "update",
	"DELETE": "delete",
}

// DeriveName builds the stable operation name "entity.operation" from an HTTP
// method and a path when the document carries no operationId.
//
// The rules, applied to the path after the /api/public/v1 prefix:
//  1. Static segments become the dotted entity; path parameters are dropped.
//     A leading "projects" is dropped when other static segments follow.
//  2. A path ending in a parameter names one item: GET get, PATCH update,
//     PUT replace, DELETE delete.
//  3. A path ending in a static segment: GET is "list" for a collection and
//     "get" for a singleton under an item; POST under an item is an action
//     named by its last segment, and otherwise "create"; PUT, PATCH and
//     DELETE are replace, update and delete.
//  4. nameOverrides, keyed by "METHOD path", wins over every rule.
func DeriveName(method, path string) string {
	trimmed := strings.TrimPrefix(path, pathPrefix)
	method = strings.ToUpper(method)
	if override, ok := nameOverrides[method+" "+trimmed]; ok {
		return override
	}
	var statics []string
	lastIsParam := false
	afterParam := false
	previousParam := false
	for _, segment := range strings.Split(strings.Trim(trimmed, "/"), "/") {
		if segment == "" {
			continue
		}
		if strings.HasPrefix(segment, "{") {
			lastIsParam = true
			previousParam = !(len(statics) == 1 && statics[0] == "projects")
			continue
		}
		lastIsParam = false
		afterParam = previousParam
		previousParam = false
		statics = append(statics, segment)
	}
	if len(statics) > 1 && statics[0] == "projects" {
		statics = statics[1:]
	}
	verb := verbFor(method, lastIsParam, afterParam)
	if verb != "" {
		statics = append(statics, verb)
	}
	return strings.Join(statics, ".")
}

func verbFor(method string, lastIsParam, afterParam bool) string {
	switch {
	case method == "GET" && (lastIsParam || afterParam):
		return "get"
	case method == "GET":
		return "list"
	case method == "POST" && lastIsParam:
		return "create"
	case method == "POST" && afterParam:
		return ""
	case method == "POST":
		return "create"
	}
	if verb, ok := verbByMethod[method]; ok {
		return verb
	}
	return strings.ToLower(method)
}
