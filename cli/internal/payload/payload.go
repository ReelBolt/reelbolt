package payload

import (
	"errors"
	"io"
	"os"
	"path/filepath"
	"strings"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

const MaxBytes int64 = 8 << 20

const (
	CodeAbsolute      = "PAYLOAD_PATH_ABSOLUTE_REFUSED"
	CodeOutsideRoot   = "PAYLOAD_PATH_OUTSIDE_ROOT"
	CodeRootOutside   = "PAYLOAD_ROOT_OUTSIDE_REPO"
	CodeSymlink       = "PAYLOAD_SYMLINK_REFUSED"
	CodeCredential    = "PAYLOAD_CREDENTIAL_PATH_REFUSED"
	CodeNotRegular    = "PAYLOAD_NOT_REGULAR_FILE"
	CodeTooLarge      = "PAYLOAD_TOO_LARGE"
	CodeRootMissing   = "PAYLOAD_ROOT_REQUIRED"
	CodeScalarRefused = "PAYLOAD_SCALAR_FIELD_REFUSED"
	CodeNotFound      = "PAYLOAD_NOT_FOUND"
)

var credentialNames = []string{".git", ".ssh", ".aws", ".kube", ".docker", ".netrc", ".npmrc", ".git-credentials", ".gnupg", ".pypirc", ".azure"}

func refuse(code, message string) error {
	return exitcode.New(exitcode.Usage, code, message)
}

func Root(cfg config.Config) (string, error) {
	if strings.TrimSpace(cfg.PayloadRoot) == "" {
		return "", refuse(CodeRootMissing, "a payload root is required: pass --payload-root or set it in the config")
	}
	cwd, err := os.Getwd()
	if err != nil {
		return "", exitcode.Wrap(exitcode.Unexpected, "PAYLOAD_CWD_UNAVAILABLE", err)
	}
	return resolveRoot(cfg.PayloadRoot, cwd)
}

func resolveRoot(configured, cwd string) (string, error) {
	abs, err := filepath.Abs(configured)
	if err != nil {
		return "", refuse(CodeRootOutside, "the payload root cannot be resolved")
	}
	root, err := filepath.EvalSymlinks(abs)
	if err != nil {
		return "", refuse(CodeRootOutside, "the payload root cannot be resolved")
	}
	info, err := os.Stat(root)
	if err != nil || !info.IsDir() {
		return "", refuse(CodeRootOutside, "the payload root is not a directory")
	}
	realCwd, err := filepath.EvalSymlinks(cwd)
	if err != nil {
		return "", refuse(CodeRootOutside, "the working directory cannot be resolved")
	}
	repo, ok := gitAncestor(realCwd)
	if !ok || !within(repo, root) {
		return "", refuse(CodeRootOutside, "the payload root must be inside the repository that contains the current directory")
	}
	return root, nil
}

func gitAncestor(dir string) (string, bool) {
	for {
		if _, err := os.Lstat(filepath.Join(dir, ".git")); err == nil {
			return dir, true
		}
		parent := filepath.Dir(dir)
		if parent == dir {
			return "", false
		}
		dir = parent
	}
}

func within(parent, child string) bool {
	rel, err := filepath.Rel(parent, child)
	if err != nil {
		return false
	}
	return rel == "." || (rel != ".." && !strings.HasPrefix(rel, ".."+string(filepath.Separator)))
}

func Resolve(root, rel string) ([]byte, error) {
	return ResolveLimit(root, rel, MaxBytes)
}

func ResolveLimit(root, rel string, limit int64) ([]byte, error) {
	if limit <= 0 || limit > MaxBytes {
		limit = MaxBytes
	}
	file, err := OpenFile(root, rel)
	if err != nil {
		return nil, err
	}
	defer file.Close()
	return readLimited(file, limit)
}

func OpenFile(root, rel string) (*os.File, error) {
	parts, err := splitRelative(rel)
	if err != nil {
		return nil, err
	}
	canonicalRoot, err := filepath.EvalSymlinks(root)
	if err != nil {
		return nil, refuse(CodeRootOutside, "the payload root cannot be resolved")
	}
	if err := checkCredential(canonicalRoot, parts); err != nil {
		return nil, err
	}
	return openConfined(canonicalRoot, parts)
}

func splitRelative(rel string) ([]string, error) {
	if rel == "" {
		return nil, refuse(CodeOutsideRoot, "the payload path is empty")
	}
	if filepath.IsAbs(rel) || filepath.VolumeName(rel) != "" || strings.HasPrefix(rel, "/") || strings.HasPrefix(rel, `\`) {
		return nil, refuse(CodeAbsolute, "absolute payload paths are refused")
	}
	var parts []string
	for _, part := range strings.FieldsFunc(rel, func(r rune) bool { return r == '/' || r == filepath.Separator }) {
		switch part {
		case "..":
			return nil, refuse(CodeOutsideRoot, "payload paths may not contain '..'")
		case ".":
		default:
			parts = append(parts, part)
		}
	}
	if len(parts) == 0 {
		return nil, refuse(CodeOutsideRoot, "the payload path names no file")
	}
	return parts, nil
}

func checkCredential(root string, parts []string) error {
	rootParts := splitAny(root)
	if credentialPathDenied(rootParts) || credentialPathDenied(parts) || credentialPathDenied(append(rootParts, parts...)) {
		return refuse(CodeCredential, "the payload path points into a credential store")
	}
	target := filepath.Join(append([]string{root}, parts...)...)
	for _, denied := range credentialDirs() {
		if within(denied, target) || within(denied, root) {
			return refuse(CodeCredential, "the payload path points into a credential store")
		}
	}
	return nil
}

func splitAny(p string) []string {
	return strings.FieldsFunc(p, func(r rune) bool { return r == '/' || r == '\\' })
}

var deniedSequences = [][]string{{".config", "gh"}, {".config", "gcloud"}}

func credentialPathDenied(components []string) bool {
	for i, part := range components {
		if isCredentialName(part) {
			return true
		}
		for _, seq := range deniedSequences {
			if i+len(seq) <= len(components) && sequenceMatches(components[i:i+len(seq)], seq) {
				return true
			}
		}
	}
	return false
}

func sequenceMatches(got, want []string) bool {
	for i := range want {
		if !strings.EqualFold(got[i], want[i]) {
			return false
		}
	}
	return true
}

func isCredentialName(name string) bool {
	if hasPrefixFold(name, ".env") {
		return true
	}
	for _, candidate := range credentialNames {
		if strings.EqualFold(name, candidate) {
			return true
		}
	}
	return false
}

func hasPrefixFold(name, prefix string) bool {
	want := []rune(prefix)
	got := []rune(name)
	if len(got) < len(want) {
		return false
	}
	return strings.EqualFold(string(got[:len(want)]), prefix)
}

var errLongPath = errors.New("the long form of the payload path could not be determined")

func trimVerbatim(p string) string {
	if strings.HasPrefix(p, `\\?\UNC\`) {
		return `\\` + strings.TrimPrefix(p, `\\?\UNC\`)
	}
	return strings.TrimPrefix(p, `\\?\`)
}

func expandLongPath(p string, resolve func(string) (string, error)) (string, error) {
	long, err := resolve(trimVerbatim(p))
	if err != nil || long == "" {
		return "", errLongPath
	}
	return long, nil
}

func credentialDirs() []string {
	var dirs []string
	add := func(p string) {
		if p == "" {
			return
		}
		if real, err := filepath.EvalSymlinks(p); err == nil {
			dirs = append(dirs, real)
		}
		dirs = append(dirs, filepath.Clean(p))
	}
	if cfgDir, err := os.UserConfigDir(); err == nil {
		add(filepath.Join(cfgDir, "reelbolt"))
		add(filepath.Join(cfgDir, "gcloud"))
		add(filepath.Join(cfgDir, "gh"))
	}
	if home, err := os.UserHomeDir(); err == nil {
		add(filepath.Join(home, ".config", "reelbolt"))
		add(filepath.Join(home, ".config", "gcloud"))
		add(filepath.Join(home, ".config", "gh"))
		for _, name := range credentialNames {
			add(filepath.Join(home, name))
		}
	}
	add(os.Getenv("CLAUDE_PLUGIN_DATA"))
	add(os.Getenv("REELBOLT_CONFIG_DIR"))
	return dirs
}

func readLimited(r io.Reader, limit int64) ([]byte, error) {
	data, err := io.ReadAll(io.LimitReader(r, limit+1))
	if err != nil {
		return nil, exitcode.Wrap(exitcode.Unexpected, "PAYLOAD_READ_FAILED", errors.New("the payload file could not be read"))
	}
	if int64(len(data)) > limit {
		return nil, refuse(CodeTooLarge, "the payload exceeds the size limit")
	}
	return data, nil
}

func ReadStdin(r io.Reader, limit int64) ([]byte, error) {
	if limit <= 0 || limit > MaxBytes {
		limit = MaxBytes
	}
	return readLimited(r, limit)
}

func ExpandArg(root, value string, structured bool) (string, error) {
	if strings.HasPrefix(value, "@@") {
		return value[1:], nil
	}
	if !strings.HasPrefix(value, "@") {
		return value, nil
	}
	if !structured {
		return "", refuse(CodeScalarRefused, "@PATH is only accepted for object or array fields; write scalar values inline")
	}
	data, err := Resolve(root, value[1:])
	if err != nil {
		return "", err
	}
	return string(data), nil
}
