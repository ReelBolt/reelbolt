//go:build windows

package targets

import "os"

func ownedByCurrentUser(os.FileInfo) bool { return true }

func checksFileAccess() bool { return false }
