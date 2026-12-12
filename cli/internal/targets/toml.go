package targets

import (
	"fmt"
	"sort"
	"strings"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func invalid(line int, format string, args ...any) error {
	return exitcode.New(exitcode.Usage, "config_invalid", fmt.Sprintf("line %d: ", line)+fmt.Sprintf(format, args...))
}

func Parse(data []byte) (File, error) {
	file := File{Targets: map[string]Target{}}
	var current *Target
	seen := map[string]bool{}
	haveDefault := false
	firstLine := map[string]int{}
	flush := func() error {
		if current == nil {
			return nil
		}
		if err := Validate(*current); err != nil {
			return invalid(firstLine[current.Name], "%s", err.Error())
		}
		file.Targets[current.Name] = *current
		current = nil
		return nil
	}
	text := strings.ReplaceAll(string(data), "\r\n", "\n")
	for index, raw := range strings.Split(text, "\n") {
		number := index + 1
		line, err := stripComment(raw, number)
		if err != nil {
			return File{}, err
		}
		line = strings.TrimSpace(line)
		if line == "" {
			continue
		}
		if strings.HasPrefix(line, "[") {
			if err := flush(); err != nil {
				return File{}, err
			}
			name, ok := tableName(line)
			if !ok {
				return File{}, invalid(number, "only [targets.<name>] tables are supported")
			}
			if !ValidName(name) {
				return File{}, invalid(number, "invalid target name %q", name)
			}
			if _, dup := file.Targets[name]; dup || (current != nil && current.Name == name) {
				return File{}, invalid(number, "target %q is defined twice", name)
			}
			current = &Target{Name: name}
			firstLine[name] = number
			seen = map[string]bool{}
			continue
		}
		key, value, err := keyValue(line, number)
		if err != nil {
			return File{}, err
		}
		if current == nil {
			if key != "default" {
				return File{}, invalid(number, "unknown key %q", key)
			}
			if haveDefault {
				return File{}, invalid(number, "default is set twice")
			}
			if value != "" && !ValidName(value) {
				return File{}, invalid(number, "invalid default target name %q", value)
			}
			haveDefault = true
			file.Default = value
			continue
		}
		if seen[key] {
			return File{}, invalid(number, "key %q is set twice", key)
		}
		seen[key] = true
		switch key {
		case "kind":
			current.Kind = value
		case "server":
			current.Server = value
		case "root":
			current.Root = value
		case "engine":
			current.Engine = value
		default:
			return File{}, invalid(number, "unknown key %q", key)
		}
	}
	if err := flush(); err != nil {
		return File{}, err
	}
	return file, nil
}

func tableName(line string) (string, bool) {
	if !strings.HasSuffix(line, "]") || strings.HasPrefix(line, "[[") {
		return "", false
	}
	inner := strings.TrimSpace(line[1 : len(line)-1])
	name, ok := strings.CutPrefix(inner, "targets.")
	if !ok || name == "" {
		return "", false
	}
	return name, true
}

func stripComment(line string, number int) (string, error) {
	var quote rune
	escaped := false
	for position, r := range line {
		switch {
		case quote == '"' && escaped:
			escaped = false
		case quote == '"' && r == '\\':
			escaped = true
		case quote != 0 && r == quote:
			quote = 0
		case quote == 0 && (r == '"' || r == '\''):
			quote = r
		case quote == 0 && r == '#':
			return line[:position], nil
		}
	}
	if quote != 0 {
		return "", invalid(number, "unterminated string")
	}
	return line, nil
}

func keyValue(line string, number int) (string, string, error) {
	key, rest, ok := strings.Cut(line, "=")
	if !ok {
		return "", "", invalid(number, "expected key = value")
	}
	key = strings.TrimSpace(key)
	if key == "" || strings.ContainsAny(key, " \t.\"'[]") {
		return "", "", invalid(number, "unsupported key %q", key)
	}
	value, err := parseValue(strings.TrimSpace(rest), number)
	if err != nil {
		return "", "", err
	}
	return key, value, nil
}

func parseValue(raw string, number int) (string, error) {
	if raw == "" {
		return "", invalid(number, "missing value")
	}
	switch raw[0] {
	case '"':
		if len(raw) < 2 || raw[len(raw)-1] != '"' {
			return "", invalid(number, "unsupported string syntax")
		}
		inner := raw[1 : len(raw)-1]
		var builder strings.Builder
		for i := 0; i < len(inner); i++ {
			c := inner[i]
			if c == '"' {
				return "", invalid(number, "unsupported string syntax")
			}
			if c != '\\' {
				builder.WriteByte(c)
				continue
			}
			i++
			if i >= len(inner) || (inner[i] != '\\' && inner[i] != '"') {
				return "", invalid(number, "only \\\\ and \\\" escapes are supported")
			}
			builder.WriteByte(inner[i])
		}
		return builder.String(), nil
	case '\'':
		if len(raw) < 2 || raw[len(raw)-1] != '\'' || strings.Contains(raw[1:len(raw)-1], "'") {
			return "", invalid(number, "unsupported string syntax")
		}
		return raw[1 : len(raw)-1], nil
	}
	if strings.ContainsAny(raw, " \t[]{}=,\"'") {
		return "", invalid(number, "unsupported value %q", raw)
	}
	return raw, nil
}

func Marshal(file File) []byte {
	var builder strings.Builder
	if file.Default != "" {
		fmt.Fprintf(&builder, "default = %s\n", quote(file.Default))
	}
	names := make([]string, 0, len(file.Targets))
	for name := range file.Targets {
		names = append(names, name)
	}
	sort.Strings(names)
	for _, name := range names {
		target := file.Targets[name]
		if builder.Len() > 0 {
			builder.WriteString("\n")
		}
		fmt.Fprintf(&builder, "[targets.%s]\nkind = %s\n", name, quote(target.Kind))
		if target.Server != "" {
			fmt.Fprintf(&builder, "server = %s\n", quote(target.Server))
		}
		if target.Root != "" {
			fmt.Fprintf(&builder, "root = %s\n", quote(target.Root))
		}
		if target.Engine != "" {
			fmt.Fprintf(&builder, "engine = %s\n", quote(target.Engine))
		}
	}
	return []byte(builder.String())
}

func quote(value string) string {
	escaped := strings.NewReplacer(`\`, `\\`, `"`, `\"`).Replace(value)
	return `"` + escaped + `"`
}
