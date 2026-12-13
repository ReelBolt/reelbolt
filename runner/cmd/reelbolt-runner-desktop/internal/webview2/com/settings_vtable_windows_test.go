//go:build windows

package com

import (
	"testing"
	"unsafe"
)

func TestDerivedSettingsVtablesPlaceMethodsAfterTheirBaseInterfaces(t *testing.T) {
	word := unsafe.Sizeof(uintptr(0))
	const (
		settingsSlots  = 3 + 18
		settings2Slots = settingsSlots + 2
		settings3Slots = settings2Slots + 2
		settings4Slots = settings3Slots + 4
		settings5Slots = settings4Slots + 2
	)
	var v3 ICoreWebView2Settings3Vtbl
	var v4 ICoreWebView2Settings4Vtbl
	var v6 ICoreWebView2Settings6Vtbl
	cases := []struct {
		name   string
		offset uintptr
		slot   uintptr
	}{
		{"Settings.PutIsScriptEnabled", unsafe.Offsetof(ICoreWebView2SettingsVtbl{}.PutIsScriptEnabled), 4},
		{"Settings3.GetAreBrowserAcceleratorKeysEnabled", unsafe.Offsetof(v3.GetAreBrowserAcceleratorKeysEnabled), settings2Slots},
		{"Settings3.PutAreBrowserAcceleratorKeysEnabled", unsafe.Offsetof(v3.PutAreBrowserAcceleratorKeysEnabled), settings2Slots + 1},
		{"Settings4.GetIsPasswordAutosaveEnabled", unsafe.Offsetof(v4.GetIsPasswordAutosaveEnabled), settings3Slots},
		{"Settings4.PutIsPasswordAutosaveEnabled", unsafe.Offsetof(v4.PutIsPasswordAutosaveEnabled), settings3Slots + 1},
		{"Settings4.GetIsGeneralAutofillEnabled", unsafe.Offsetof(v4.GetIsGeneralAutofillEnabled), settings3Slots + 2},
		{"Settings4.PutIsGeneralAutofillEnabled", unsafe.Offsetof(v4.PutIsGeneralAutofillEnabled), settings3Slots + 3},
		{"Settings6.GetIsSwipeNavigationEnabled", unsafe.Offsetof(v6.GetIsSwipeNavigationEnabled), settings5Slots},
	}
	for _, c := range cases {
		if c.offset != c.slot*word {
			t.Errorf("%s sits in slot %d, want %d", c.name, c.offset/word, c.slot)
		}
	}
}
