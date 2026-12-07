package verbs

import (
	_ "embed"
	"sort"
	"strings"
)

//go:embed required_operations.txt
var requiredOperationsFile string

func RequiredOperations() []string {
	var names []string
	for _, line := range strings.Split(requiredOperationsFile, "\n") {
		if name := strings.TrimSpace(line); name != "" {
			names = append(names, name)
		}
	}
	return names
}

func MissingOperations(required, live []string) []string {
	present := make(map[string]bool, len(live))
	for _, name := range live {
		present[name] = true
	}
	var missing []string
	for _, name := range required {
		if !present[name] {
			missing = append(missing, name)
		}
	}
	sort.Strings(missing)
	return missing
}
