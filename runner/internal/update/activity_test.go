package update

import (
	"errors"
	"strings"
	"testing"
)

func TestOnlyAnIdleSiblingMayBeStopped(t *testing.T) {
	// Given one idle, one busy and one silent sibling
	dir := t.TempDir()
	if err := writeActivity(dir, 11, false); err != nil {
		t.Fatal(err)
	}
	if err := writeActivity(dir, 12, true); err != nil {
		t.Fatal(err)
	}
	// When the siblings are checked
	busy := busySiblings(dir, []int{10, 11, 12, 13}, 10)
	// Then the busy and the unknown one hold the update
	if len(busy) != 2 || busy[0] != 12 || busy[1] != 13 {
		t.Fatalf("got %v", busy)
	}
	err := errSiblingsBusy(busy)
	if !errors.Is(err, ErrJobRunning) || !strings.Contains(err.Error(), "deferred") {
		t.Fatalf("got %v", err)
	}
}

func TestIdleSiblingsDoNotHoldTheUpdate(t *testing.T) {
	dir := t.TempDir()
	if err := writeActivity(dir, 11, true); err != nil {
		t.Fatal(err)
	}
	if err := writeActivity(dir, 11, false); err != nil {
		t.Fatal(err)
	}
	if err := errSiblingsBusy(busySiblings(dir, []int{10, 11}, 10)); err != nil {
		t.Fatalf("got %v", err)
	}
}
