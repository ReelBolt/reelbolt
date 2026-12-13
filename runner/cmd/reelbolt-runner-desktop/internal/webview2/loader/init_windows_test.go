//go:build windows

package loader

import "testing"

func TestLoaderPackageInitRegistersVTables(t *testing.T) {
	if !UsingGoWebview2Loader {
		t.Fatal("loader init did not run")
	}
}
