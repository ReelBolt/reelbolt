package update

import (
	"archive/tar"
	"compress/gzip"
	"errors"
	"fmt"
	"io"
	"os"
	"path"
	"path/filepath"
	"sort"
	"strings"

	"golang.org/x/text/unicode/norm"
)

// ErrUnsafeArchive means a bundle archive tried something an install must not
// do: leave its folder, link outside it, carry a device, or exceed the limits.
var ErrUnsafeArchive = errors.New("update: the bundle archive is not safe to extract")

const (
	bundlePrevDir    = ".reelbolt-update-prev"
	bundleNewDir     = ".reelbolt-update-new"
	bundleFailedDir  = ".reelbolt-update-failed"
	bundleAddedList  = ".added"
	maxBundleEntries = 50000
	maxBundleBytes   = int64(4) << 30
)

type bundleLimits struct {
	entries int
	bytes   int64
}

var defaultBundleLimits = bundleLimits{entries: maxBundleEntries, bytes: maxBundleBytes}

var renameEntry = os.Rename

func reservedBundleName(name string) bool {
	switch name {
	case bundlePrevDir, bundleNewDir, bundleFailedDir:
		return true
	}
	return false
}

// extractBundle unpacks a .tar.gz with exactly one top folder into dest,
// without that folder. dest must not exist.
func extractBundle(archive, dest string, lim bundleLimits) error {
	f, err := os.Open(archive)
	if err != nil {
		return fmt.Errorf("update: open %s: %w", archive, err)
	}
	defer func() { _ = f.Close() }()
	gz, err := gzip.NewReader(f)
	if err != nil {
		return fmt.Errorf("%w: %w", ErrUnsafeArchive, err)
	}
	defer func() { _ = gz.Close() }()
	if err := os.Mkdir(dest, 0o755); err != nil {
		return fmt.Errorf("update: create %s: %w", dest, err)
	}
	root, err := os.OpenRoot(dest)
	if err != nil {
		return fmt.Errorf("update: open %s: %w", dest, err)
	}
	defer func() { _ = root.Close() }()
	tr := tar.NewReader(gz)
	var (
		top      string
		entries  int
		written  int64
		symlinks = map[string]string{}
		links    []bundleLink
		names    = map[string]string{}
	)
	for {
		hdr, err := tr.Next()
		if errors.Is(err, io.EOF) {
			break
		}
		if err != nil {
			return fmt.Errorf("%w: %w", ErrUnsafeArchive, err)
		}
		entries++
		if entries > lim.entries {
			return fmt.Errorf("%w: more than %d entries", ErrUnsafeArchive, lim.entries)
		}
		rel, entryTop, err := bundleEntryPath(hdr.Name)
		if err != nil {
			return err
		}
		if top == "" {
			top = entryTop
		} else if entryTop != top {
			return fmt.Errorf("%w: %q is outside the single top folder %q", ErrUnsafeArchive, hdr.Name, top)
		}
		if rel == "" {
			if hdr.Typeflag != tar.TypeDir {
				return fmt.Errorf("%w: the top entry %q is not a folder", ErrUnsafeArchive, hdr.Name)
			}
			continue
		}
		if reservedBundleName(strings.SplitN(rel, "/", 2)[0]) {
			return fmt.Errorf("%w: %q uses a name the updater reserves", ErrUnsafeArchive, hdr.Name)
		}
		if err := claimBundleName(names, rel, hdr.Typeflag == tar.TypeDir); err != nil {
			return err
		}
		for p := path.Dir(rel); p != "."; p = path.Dir(p) {
			if _, ok := symlinks[foldKey(p)]; ok {
				return fmt.Errorf("%w: %q is below a link", ErrUnsafeArchive, hdr.Name)
			}
		}
		target, err := localBundlePath(rel)
		if err != nil {
			return err
		}
		switch hdr.Typeflag {
		case tar.TypeDir:
			if err := root.MkdirAll(target, 0o755); err != nil {
				return fmt.Errorf("update: %w", err)
			}
		case tar.TypeReg:
			if hdr.Size < 0 || hdr.Size > lim.bytes-written {
				return fmt.Errorf("%w: the archive expands past %d bytes", ErrUnsafeArchive, lim.bytes)
			}
			n, err := writeBundleFile(root, target, tr, hdr)
			written += n
			if err != nil {
				return err
			}
		case tar.TypeSymlink:
			if err := checkBundleLink(rel, hdr.Linkname); err != nil {
				return err
			}
			symlinks[foldKey(rel)] = hdr.Linkname
			links = append(links, bundleLink{path: target, target: filepath.FromSlash(hdr.Linkname)})
		default:
			return fmt.Errorf("%w: %q is a %q entry, not a file, folder or link", ErrUnsafeArchive, hdr.Name, string(hdr.Typeflag))
		}
	}
	if top == "" {
		return fmt.Errorf("%w: the archive is empty", ErrUnsafeArchive)
	}
	for key := range symlinks {
		if err := resolveLinkInside(key, symlinks); err != nil {
			return err
		}
	}
	if err := createBundleLinks(root, links); err != nil {
		return err
	}
	return verifyExtracted(dest)
}

type bundleLink struct {
	path   string
	target string
}

func createBundleLinks(root *os.Root, links []bundleLink) error {
	for _, l := range links {
		if !filepath.IsLocal(filepath.Join(filepath.Dir(l.path), l.target)) {
			return fmt.Errorf("%w: link %q -> %q leaves the folder", ErrUnsafeArchive, l.path, l.target)
		}
		if err := root.MkdirAll(filepath.Dir(l.path), 0o755); err != nil {
			return fmt.Errorf("update: %w", err)
		}
		if err := root.Symlink(l.target, l.path); err != nil {
			return fmt.Errorf("update: %w", err)
		}
	}
	return nil
}

func localBundlePath(rel string) (string, error) {
	p := filepath.Clean(filepath.FromSlash(rel))
	if !filepath.IsLocal(p) {
		return "", fmt.Errorf("%w: %q is not inside the folder", ErrUnsafeArchive, rel)
	}
	return p, nil
}

// foldKey is how a case-insensitive or normalising filesystem sees a path:
// two names with the same key are one file there.
func foldKey(p string) string { return norm.NFC.String(strings.ToLower(norm.NFC.String(p))) }

// claimBundleName refuses an entry whose path, or any parent of it, folds to
// the same key as a differently spelled path already in the archive. A folder
// may be listed again under the same spelling; nothing else may.
func claimBundleName(names map[string]string, rel string, isDir bool) error {
	for p := path.Dir(rel); p != "."; p = path.Dir(p) {
		key := foldKey(p)
		if seen, ok := names[key]; ok && seen != p+"/" {
			return fmt.Errorf("%w: %q collides with %q", ErrUnsafeArchive, p, strings.TrimSuffix(seen, "/"))
		}
		names[key] = p + "/"
	}
	spelled := rel
	if isDir {
		spelled += "/"
	}
	key := foldKey(rel)
	if seen, ok := names[key]; ok && (!isDir || seen != spelled) {
		return fmt.Errorf("%w: %q collides with %q", ErrUnsafeArchive, rel, strings.TrimSuffix(seen, "/"))
	}
	names[key] = spelled
	return nil
}

// verifyExtracted resolves every extracted entry through the real filesystem
// and refuses the tree if any of them lands outside it or cannot be resolved.
func verifyExtracted(dest string) error {
	root, err := filepath.EvalSymlinks(dest)
	if err != nil {
		return fmt.Errorf("update: resolve %s: %w", dest, err)
	}
	prefix := root + string(filepath.Separator)
	return filepath.WalkDir(dest, func(p string, _ os.DirEntry, walkErr error) error {
		if walkErr != nil {
			return walkErr
		}
		real, err := filepath.EvalSymlinks(p)
		if err != nil {
			return fmt.Errorf("%w: %s does not resolve: %w", ErrUnsafeArchive, p, err)
		}
		if real != root && !strings.HasPrefix(real, prefix) {
			return fmt.Errorf("%w: %s resolves to %s, outside the folder", ErrUnsafeArchive, p, real)
		}
		return nil
	})
}

const maxLinkHops = 40

// resolveLinkInside follows a link through every other link of the archive and
// refuses it when any step of the chain leaves the folder.
func resolveLinkInside(key string, links map[string]string) error {
	rel := key
	parts := strings.Split(path.Dir(rel), "/")
	if parts[0] == "." {
		parts = nil
	}
	queue := strings.Split(links[key], "/")
	for hops := 0; len(queue) > 0; {
		seg := queue[0]
		queue = queue[1:]
		switch seg {
		case "", ".":
			continue
		case "..":
			if len(parts) == 0 {
				return fmt.Errorf("%w: link %q resolves outside the folder", ErrUnsafeArchive, rel)
			}
			parts = parts[:len(parts)-1]
			continue
		}
		parts = append(parts, seg)
		target, isLink := links[foldKey(strings.Join(parts, "/"))]
		if !isLink {
			continue
		}
		if hops++; hops > maxLinkHops || strings.HasPrefix(target, "/") {
			return fmt.Errorf("%w: link %q does not resolve inside the folder", ErrUnsafeArchive, rel)
		}
		parts = parts[:len(parts)-1]
		queue = append(strings.Split(target, "/"), queue...)
	}
	return nil
}

func bundleEntryPath(name string) (rel, top string, err error) {
	switch {
	case name == "", strings.Contains(name, "\\"), strings.ContainsRune(name, 0):
		return "", "", fmt.Errorf("%w: entry name %q", ErrUnsafeArchive, name)
	case strings.HasPrefix(name, "/"), filepath.IsAbs(name), len(name) > 1 && name[1] == ':':
		return "", "", fmt.Errorf("%w: %q is an absolute path", ErrUnsafeArchive, name)
	}
	for _, part := range strings.Split(name, "/") {
		if part == ".." {
			return "", "", fmt.Errorf("%w: %q climbs out of the folder", ErrUnsafeArchive, name)
		}
	}
	clean := path.Clean(strings.TrimPrefix(name, "./"))
	if clean == "." {
		return "", "", fmt.Errorf("%w: entry name %q", ErrUnsafeArchive, name)
	}
	top, rel, _ = strings.Cut(clean, "/")
	return rel, top, nil
}

func checkBundleLink(rel, link string) error {
	if link == "" || strings.HasPrefix(link, "/") || filepath.IsAbs(link) || strings.Contains(link, "\\") {
		return fmt.Errorf("%w: link %q -> %q", ErrUnsafeArchive, rel, link)
	}
	resolved := path.Clean(path.Join(path.Dir(rel), link))
	if resolved == "." || !filepath.IsLocal(filepath.FromSlash(resolved)) {
		return fmt.Errorf("%w: link %q -> %q leaves the folder", ErrUnsafeArchive, rel, link)
	}
	return nil
}

func writeBundleFile(root *os.Root, target string, r io.Reader, hdr *tar.Header) (int64, error) {
	if err := root.MkdirAll(filepath.Dir(target), 0o755); err != nil {
		return 0, fmt.Errorf("update: %w", err)
	}
	perm := os.FileMode(hdr.Mode).Perm()&0o755 | 0o600
	out, err := root.OpenFile(target, os.O_CREATE|os.O_EXCL|os.O_WRONLY, perm)
	if err != nil {
		return 0, fmt.Errorf("%w: %q: %w", ErrUnsafeArchive, hdr.Name, err)
	}
	n, err := io.CopyN(out, r, hdr.Size)
	if err != nil {
		_ = out.Close()
		return n, fmt.Errorf("%w: %q: %w", ErrUnsafeArchive, hdr.Name, err)
	}
	if err := out.Close(); err != nil {
		return n, fmt.Errorf("update: %w", err)
	}
	return n, nil
}

// applyBundle extracts a verified bundle next to the installation and swaps
// in, one rename each, only the top-level entries the archive contains. The
// entries it replaces are kept in bundlePrevDir for a rollback, and any
// failure puts every one of them back.
func applyBundle(root, archive string, kind InstallKind) error {
	staged := filepath.Join(root, bundleNewDir)
	if err := os.RemoveAll(staged); err != nil {
		return fmt.Errorf("update: clear %s: %w", staged, err)
	}
	defer func() { _ = os.RemoveAll(staged) }()
	if err := extractBundle(archive, staged, defaultBundleLimits); err != nil {
		return err
	}
	if got := readBundleMarker(staged); got != kind {
		return fmt.Errorf("%w: the archive is a %s bundle, this installation is %s", ErrFormatMismatch, got, kind)
	}
	if info, err := os.Lstat(filepath.Join(staged, kind.mainExecutable())); err != nil || !info.Mode().IsRegular() {
		return fmt.Errorf("%w: the archive has no %s", ErrFormatMismatch, kind.mainExecutable())
	}
	names, err := topLevelNames(staged)
	if err != nil {
		return err
	}
	return swapBundle(root, staged, names)
}

func topLevelNames(dir string) ([]string, error) {
	entries, err := os.ReadDir(dir)
	if err != nil {
		return nil, fmt.Errorf("update: read %s: %w", dir, err)
	}
	names := make([]string, 0, len(entries))
	for _, e := range entries {
		names = append(names, e.Name())
	}
	sort.Strings(names)
	return names, nil
}

type bundleStep struct {
	name  string
	saved bool
}

func swapBundle(root, staged string, names []string) error {
	prev := filepath.Join(root, bundlePrevDir)
	if err := os.RemoveAll(prev); err != nil {
		return fmt.Errorf("update: clear %s: %w", prev, err)
	}
	if err := os.Mkdir(prev, 0o755); err != nil {
		return fmt.Errorf("update: create %s: %w", prev, err)
	}
	var done []bundleStep
	var added []string
	for _, name := range names {
		cur := filepath.Join(root, name)
		step := bundleStep{name: name}
		if _, err := os.Lstat(cur); err == nil {
			if err := os.Rename(cur, filepath.Join(prev, name)); err != nil {
				return undoBundle(root, prev, done, fmt.Errorf("move %s aside: %w", name, err))
			}
			step.saved = true
		} else {
			added = append(added, name)
		}
		if err := renameEntry(filepath.Join(staged, name), cur); err != nil {
			done = append(done, bundleStep{name: name, saved: step.saved})
			return undoBundle(root, prev, done, fmt.Errorf("put %s in place: %w", name, err))
		}
		done = append(done, step)
	}
	list := strings.Join(added, "\n")
	if err := os.WriteFile(filepath.Join(prev, bundleAddedList), []byte(list), 0o600); err != nil {
		return undoBundle(root, prev, done, fmt.Errorf("record the new entries: %w", err))
	}
	return nil
}

func undoBundle(root, prev string, done []bundleStep, cause error) error {
	var failed []string
	for i := len(done) - 1; i >= 0; i-- {
		s := done[i]
		cur := filepath.Join(root, s.name)
		saved := filepath.Join(prev, s.name)
		if _, err := os.Lstat(cur); err == nil {
			if s.saved {
				if _, err := os.Lstat(saved); err != nil {
					continue
				}
			}
			if err := os.RemoveAll(cur); err != nil {
				failed = append(failed, s.name)
				continue
			}
		}
		if s.saved {
			if err := os.Rename(saved, cur); err != nil {
				failed = append(failed, s.name)
			}
		}
	}
	if len(failed) > 0 {
		return fmt.Errorf("update: installing into %s failed (%w) and restoring %s failed too; the previous files are in %s",
			root, cause, strings.Join(failed, ", "), prev)
	}
	_ = os.RemoveAll(prev)
	return fmt.Errorf("update: installing into %s: %w (rolled back)", root, cause)
}

// rollbackBundle restores the entries the last bundle update replaced and
// removes the ones it added.
func rollbackBundle(root string) error {
	prev := filepath.Join(root, bundlePrevDir)
	addedRaw, err := os.ReadFile(filepath.Join(prev, bundleAddedList))
	if err != nil {
		return fmt.Errorf("update: no previous release is kept in %s", prev)
	}
	saved, err := topLevelNames(prev)
	if err != nil {
		return err
	}
	failed := filepath.Join(root, bundleFailedDir)
	if err := os.RemoveAll(failed); err != nil {
		return fmt.Errorf("update: clear %s: %w", failed, err)
	}
	if err := os.Mkdir(failed, 0o755); err != nil {
		return fmt.Errorf("update: create %s: %w", failed, err)
	}
	moveOut := func(name string) error {
		cur := filepath.Join(root, name)
		if _, err := os.Lstat(cur); errors.Is(err, os.ErrNotExist) {
			return nil
		}
		return os.Rename(cur, filepath.Join(failed, name))
	}
	for _, name := range strings.Split(string(addedRaw), "\n") {
		if name = strings.TrimSpace(name); name == "" || reservedBundleName(name) || strings.ContainsAny(name, "/\\") || name == ".." {
			continue
		}
		if err := moveOut(name); err != nil {
			return fmt.Errorf("update: rollback: %w", err)
		}
	}
	for _, name := range saved {
		if name == bundleAddedList {
			continue
		}
		if err := moveOut(name); err != nil {
			return fmt.Errorf("update: rollback: %w", err)
		}
		if err := os.Rename(filepath.Join(prev, name), filepath.Join(root, name)); err != nil {
			return fmt.Errorf("update: rollback %s: %w; the release that replaced it is in %s", name, err, failed)
		}
	}
	_ = os.RemoveAll(failed)
	_ = os.RemoveAll(prev)
	return nil
}
