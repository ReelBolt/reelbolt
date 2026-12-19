package oauth

import (
	"net/url"
	"strings"

	"github.com/ReelBolt/reelbolt/config"
)

// mcpListingNames is the closed set of connector-directory listing ids and the name the consent
// screen shows for each.
var mcpListingNames = map[string]string{
	"claude":    "Claude",
	"chatgpt":   "ChatGPT",
	"microsoft": "Microsoft",
	"gemini":    "Gemini",
	"cursor":    "Cursor",
	"vscode":    "VS Code",
	"community": "Community",
}

// diagnosticResourceListings maps each diagnostic MCP endpoint, as a path under the public MCP URL,
// to the listing its tokens are bound to. The set is closed and must match the MCP server's variants.
var diagnosticResourceListings = map[string]string{
	"microsoft/t5-flat":  "microsoft",
	"microsoft/t5-full":  "microsoft",
	"microsoft/all-flat": "microsoft",
	"microsoft/all-json": "microsoft",
	"microsoft/all":      "microsoft",
}

// listingDisplayName is the consent-screen name of a listing id, empty for none or unknown.
func listingDisplayName(id string) string { return mcpListingNames[id] }

// parseResource interprets an RFC 8707 `resource` value against the configured public MCP URL.
// Valid: exactly that URL (listing ""), exactly "{url}/{id}" with id in the closed set, or exactly
// "{url}/{path}" for a path in diagnosticResourceListings. The
// comparison is an exact string compare against constructed values, so a trailing slash, different
// case, query, fragment or another host can never match. An absent resource is valid (no listing).
func parseResource(raw string, present bool) (listing string, ok bool) {
	if !present {
		return "", true
	}
	base := config.Cfg.MCPPublicURL
	if base == "" {
		return "", false
	}
	if raw == base {
		return "", true
	}
	id, found := strings.CutPrefix(raw, base+"/")
	if !found {
		return "", false
	}
	if listing, known := diagnosticResourceListings[id]; known {
		return listing, true
	}
	if _, known := mcpListingNames[id]; !known {
		return "", false
	}
	return id, true
}

// listingPtr maps "" to nil for the nullable column.
func listingPtr(id string) *string {
	if id == "" {
		return nil
	}
	return &id
}

func listingValue(p *string) string {
	if p == nil {
		return ""
	}
	return *p
}

// resourceMatches reports whether the token request's resource (if any) names the listing the grant
// is bound to. An absent resource always matches; a present one must be valid and equal.
func resourceMatches(params url.Values, bound string) bool {
	vals, present := params["resource"]
	if len(vals) > 1 {
		return false
	}
	listing, ok := parseResource(params.Get("resource"), present)
	return ok && (!present || listing == bound)
}
