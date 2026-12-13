//go:build windows

package com

import (
	"testing"
	"unicode/utf16"
	"unsafe"
)

func slotIndex(offset uintptr) uintptr { return offset / unsafe.Sizeof(uintptr(0)) }

func TestHostVtableSlotsMatchTheWebView2Idl(t *testing.T) {
	var (
		wv  ICoreWebView2Vtbl
		ctl ICoreWebView2ControllerVtbl
		env ICoreWebView2EnvironmentVtbl
		nst ICoreWebView2NavigationStartingEventArgsVtbl
		ncp ICoreWebView2NavigationCompletedEventArgsVtbl
		nwr ICoreWebView2NewWindowRequestedEventArgsVtbl
		prf ICoreWebView2ProcessFailedEventArgsVtbl
		set ICoreWebView2SettingsVtbl
		wrq ICoreWebView2WebResourceRequestedEventArgsVtbl
		w4  ICoreWebView2_4Vtbl
		dls ICoreWebView2DownloadStartingEventArgsVtbl
		prq ICoreWebView2PermissionRequestedEventArgsVtbl
		dop ICoreWebView2DownloadOperationVtbl
	)
	cases := []struct {
		name string
		got  uintptr
		want uintptr
	}{
		{"ICoreWebView2.get_Settings", unsafe.Offsetof(wv.GetSettings), 3},
		{"ICoreWebView2.get_Source", unsafe.Offsetof(wv.GetSource), 4},
		{"ICoreWebView2.Navigate", unsafe.Offsetof(wv.Navigate), 5},
		{"ICoreWebView2.add_NavigationStarting", unsafe.Offsetof(wv.AddNavigationStarting), 7},
		{"ICoreWebView2.add_SourceChanged", unsafe.Offsetof(wv.AddSourceChanged), 11},
		{"ICoreWebView2.add_NavigationCompleted", unsafe.Offsetof(wv.AddNavigationCompleted), 15},
		{"ICoreWebView2.add_FrameNavigationStarting", unsafe.Offsetof(wv.AddFrameNavigationStarting), 17},
		{"ICoreWebView2.add_FrameNavigationCompleted", unsafe.Offsetof(wv.AddFrameNavigationCompleted), 19},
		{"ICoreWebView2.add_ProcessFailed", unsafe.Offsetof(wv.AddProcessFailed), 25},
		{"ICoreWebView2.AddScriptToExecuteOnDocumentCreated", unsafe.Offsetof(wv.AddScriptToExecuteOnDocumentCreated), 27},
		{"ICoreWebView2.ExecuteScript", unsafe.Offsetof(wv.ExecuteScript), 29},
		{"ICoreWebView2.add_WebMessageReceived", unsafe.Offsetof(wv.AddWebMessageReceived), 34},
		{"ICoreWebView2.add_NewWindowRequested", unsafe.Offsetof(wv.AddNewWindowRequested), 44},
		{"ICoreWebView2.add_DocumentTitleChanged", unsafe.Offsetof(wv.AddDocumentTitleChanged), 46},
		{"ICoreWebView2.get_DocumentTitle", unsafe.Offsetof(wv.GetDocumentTitle), 48},
		{"ICoreWebView2.add_WebResourceRequested", unsafe.Offsetof(wv.AddWebResourceRequested), 55},
		{"ICoreWebView2.AddWebResourceRequestedFilter", unsafe.Offsetof(wv.AddWebResourceRequestedFilter), 57},
		{"ICoreWebView2Controller.put_IsVisible", unsafe.Offsetof(ctl.PutIsVisible), 4},
		{"ICoreWebView2Controller.put_Bounds", unsafe.Offsetof(ctl.PutBounds), 6},
		{"ICoreWebView2Controller.MoveFocus", unsafe.Offsetof(ctl.MoveFocus), 12},
		{"ICoreWebView2Controller.Close", unsafe.Offsetof(ctl.Close), 24},
		{"ICoreWebView2Controller.get_CoreWebView2", unsafe.Offsetof(ctl.GetCoreWebView2), 25},
		{"ICoreWebView2Environment.CreateCoreWebView2Controller", unsafe.Offsetof(env.CreateCoreWebView2Controller), 3},
		{"ICoreWebView2Environment.CreateWebResourceResponse", unsafe.Offsetof(env.CreateWebResourceResponse), 4},
		{"ICoreWebView2WebResourceRequestedEventArgs.get_Request", unsafe.Offsetof(wrq.GetRequest), 3},
		{"ICoreWebView2WebResourceRequestedEventArgs.put_Response", unsafe.Offsetof(wrq.PutResponse), 5},
		{"ICoreWebView2.add_PermissionRequested", unsafe.Offsetof(wv.AddPermissionRequested), 23},
		{"ICoreWebView2.Stop", unsafe.Offsetof(wv.Stop), 43},
		{"ICoreWebView2_4.add_DownloadStarting", unsafe.Offsetof(w4.AddDownloadStarting), 75},
		{"ICoreWebView2DownloadStartingEventArgs.put_Cancel", unsafe.Offsetof(dls.PutCancel), 5},
		{"ICoreWebView2DownloadStartingEventArgs.get_DownloadOperation", unsafe.Offsetof(dls.GetDownloadOperation), 3},
		{"ICoreWebView2DownloadOperation.get_Uri", unsafe.Offsetof(dop.GetUri), 9},
		{"ICoreWebView2PermissionRequestedEventArgs.put_State", unsafe.Offsetof(prq.PutState), 7},
		{"ICoreWebView2Environment.get_BrowserVersionString", unsafe.Offsetof(env.GetBrowserVersionString), 5},
		{"ICoreWebView2NavigationStartingEventArgs.get_Uri", unsafe.Offsetof(nst.GetUri), 3},
		{"ICoreWebView2NavigationStartingEventArgs.get_IsRedirected", unsafe.Offsetof(nst.GetIsRedirected), 5},
		{"ICoreWebView2NavigationStartingEventArgs.put_Cancel", unsafe.Offsetof(nst.PutCancel), 8},
		{"ICoreWebView2NavigationCompletedEventArgs.get_IsSuccess", unsafe.Offsetof(ncp.GetIsSuccess), 3},
		{"ICoreWebView2NavigationCompletedEventArgs.get_WebErrorStatus", unsafe.Offsetof(ncp.GetWebErrorStatus), 4},
		{"ICoreWebView2NewWindowRequestedEventArgs.put_Handled", unsafe.Offsetof(nwr.PutHandled), 6},
		{"ICoreWebView2ProcessFailedEventArgs.get_ProcessFailedKind", unsafe.Offsetof(prf.GetProcessFailedKind), 3},
		{"ICoreWebView2Settings.get_IsScriptEnabled", unsafe.Offsetof(set.GetIsScriptEnabled), 3},
		{"ICoreWebView2Settings.put_IsWebMessageEnabled", unsafe.Offsetof(set.PutIsWebMessageEnabled), 6},
		{"ICoreWebView2Settings.put_IsStatusBarEnabled", unsafe.Offsetof(set.PutIsStatusBarEnabled), 10},
		{"ICoreWebView2Settings.put_AreDevToolsEnabled", unsafe.Offsetof(set.PutAreDevToolsEnabled), 12},
		{"ICoreWebView2Settings.put_AreDefaultContextMenusEnabled", unsafe.Offsetof(set.PutAreDefaultContextMenusEnabled), 14},
		{"ICoreWebView2Settings.put_AreHostObjectsAllowed", unsafe.Offsetof(set.PutAreHostObjectsAllowed), 16},
	}
	for _, c := range cases {
		if slotIndex(c.got) != c.want {
			t.Errorf("%s is in slot %d, the IDL says %d", c.name, slotIndex(c.got), c.want)
		}
	}
}

func TestHandlerInvokeSitsRightAfterIUnknown(t *testing.T) {
	invokes := map[string]uintptr{
		"DownloadStarting":          unsafe.Offsetof(ICoreWebView2DownloadStartingEventHandlerVtbl{}.Invoke),
		"PermissionRequested":       unsafe.Offsetof(ICoreWebView2PermissionRequestedEventHandlerVtbl{}.Invoke),
		"NavigationStarting":        unsafe.Offsetof(ICoreWebView2NavigationStartingEventHandlerVtbl{}.Invoke),
		"NavigationCompleted":       unsafe.Offsetof(ICoreWebView2NavigationCompletedEventHandlerVtbl{}.Invoke),
		"NewWindowRequested":        unsafe.Offsetof(ICoreWebView2NewWindowRequestedEventHandlerVtbl{}.Invoke),
		"SourceChanged":             unsafe.Offsetof(ICoreWebView2SourceChangedEventHandlerVtbl{}.Invoke),
		"DocumentTitleChanged":      unsafe.Offsetof(ICoreWebView2DocumentTitleChangedEventHandlerVtbl{}.Invoke),
		"ProcessFailed":             unsafe.Offsetof(ICoreWebView2ProcessFailedEventHandlerVtbl{}.Invoke),
		"ExecuteScriptCompleted":    unsafe.Offsetof(ICoreWebView2ExecuteScriptCompletedHandlerVtbl{}.Invoke),
		"CreateControllerCompleted": unsafe.Offsetof(ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerVtbl{}.Invoke),
	}
	for name, offset := range invokes {
		if slotIndex(offset) != 3 {
			t.Errorf("%s handler Invoke is in slot %d, want 3", name, slotIndex(offset))
		}
	}
}

func TestInputStringsAreNulTerminatedUtf16(t *testing.T) {
	const uri = "http://127.0.0.1:8771/app/bootstrap"
	ptr, err := UTF16PtrFromString(uri)
	if err != nil {
		t.Fatal(err)
	}
	units := unsafe.Slice(ptr, len(uri)+1)
	if units[len(uri)] != 0 {
		t.Fatalf("not NUL terminated: last unit %d", units[len(uri)])
	}
	if got := string(utf16.Decode(units[:len(uri)])); got != uri {
		t.Fatalf("round trip %q", got)
	}
}
