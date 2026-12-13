package daemon

import (
	"reflect"
	"testing"
)

func TestActivityReportsOnlyBusyTransitions(t *testing.T) {
	// Given an activity counter that reports changes
	var seen []bool
	a := &activity{onChange: func(busy bool) { seen = append(seen, busy) }}
	// When two jobs overlap and both end
	a.begin()
	a.begin()
	a.end()
	a.end()
	// Then it reported busy once and idle once
	if !reflect.DeepEqual(seen, []bool{true, false}) {
		t.Fatalf("got %v", seen)
	}
}
