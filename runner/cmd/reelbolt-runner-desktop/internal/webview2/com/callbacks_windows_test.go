//go:build windows

package com

import (
	"reflect"
	"testing"
	"unsafe"
)

func callbackTable() map[string]interface{} {
	return map[string]interface{}{
		"ICoreWebView2DownloadStartingEventHandlerIUnknownQueryInterface":                        ICoreWebView2DownloadStartingEventHandlerIUnknownQueryInterface,
		"ICoreWebView2DownloadStartingEventHandlerIUnknownAddRef":                                ICoreWebView2DownloadStartingEventHandlerIUnknownAddRef,
		"ICoreWebView2DownloadStartingEventHandlerIUnknownRelease":                               ICoreWebView2DownloadStartingEventHandlerIUnknownRelease,
		"ICoreWebView2DownloadStartingEventHandlerInvoke":                                        ICoreWebView2DownloadStartingEventHandlerInvoke,
		"ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerIUnknownQueryInterface": ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerIUnknownQueryInterface,
		"ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerIUnknownAddRef":         ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerIUnknownAddRef,
		"ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerIUnknownRelease":        ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerIUnknownRelease,
		"ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerInvoke":                 ICoreWebView2AddScriptToExecuteOnDocumentCreatedCompletedHandlerInvoke,
		"ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerIUnknownQueryInterface":          ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerIUnknownQueryInterface,
		"ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerIUnknownAddRef":                  ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerIUnknownAddRef,
		"ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerIUnknownRelease":                 ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerIUnknownRelease,
		"ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerInvoke":                          ICoreWebView2CallDevToolsProtocolMethodCompletedHandlerInvoke,
		"ICoreWebView2NavigationCompletedEventHandlerIUnknownQueryInterface":                     ICoreWebView2NavigationCompletedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2NavigationCompletedEventHandlerIUnknownAddRef":                             ICoreWebView2NavigationCompletedEventHandlerIUnknownAddRef,
		"ICoreWebView2NavigationCompletedEventHandlerIUnknownRelease":                            ICoreWebView2NavigationCompletedEventHandlerIUnknownRelease,
		"ICoreWebView2NavigationCompletedEventHandlerInvoke":                                     ICoreWebView2NavigationCompletedEventHandlerInvoke,
		"ICoreWebView2AcceleratorKeyPressedEventHandlerIUnknownQueryInterface":                   ICoreWebView2AcceleratorKeyPressedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2AcceleratorKeyPressedEventHandlerIUnknownAddRef":                           ICoreWebView2AcceleratorKeyPressedEventHandlerIUnknownAddRef,
		"ICoreWebView2AcceleratorKeyPressedEventHandlerIUnknownRelease":                          ICoreWebView2AcceleratorKeyPressedEventHandlerIUnknownRelease,
		"ICoreWebView2AcceleratorKeyPressedEventHandlerInvoke":                                   ICoreWebView2AcceleratorKeyPressedEventHandlerInvoke,
		"ICoreWebView2CapturePreviewCompletedHandlerIUnknownQueryInterface":                      ICoreWebView2CapturePreviewCompletedHandlerIUnknownQueryInterface,
		"ICoreWebView2CapturePreviewCompletedHandlerIUnknownAddRef":                              ICoreWebView2CapturePreviewCompletedHandlerIUnknownAddRef,
		"ICoreWebView2CapturePreviewCompletedHandlerIUnknownRelease":                             ICoreWebView2CapturePreviewCompletedHandlerIUnknownRelease,
		"ICoreWebView2CapturePreviewCompletedHandlerInvoke":                                      ICoreWebView2CapturePreviewCompletedHandlerInvoke,
		"ICoreWebView2NavigationStartingEventHandlerIUnknownQueryInterface":                      ICoreWebView2NavigationStartingEventHandlerIUnknownQueryInterface,
		"ICoreWebView2NavigationStartingEventHandlerIUnknownAddRef":                              ICoreWebView2NavigationStartingEventHandlerIUnknownAddRef,
		"ICoreWebView2NavigationStartingEventHandlerIUnknownRelease":                             ICoreWebView2NavigationStartingEventHandlerIUnknownRelease,
		"ICoreWebView2NavigationStartingEventHandlerInvoke":                                      ICoreWebView2NavigationStartingEventHandlerInvoke,
		"ICoreWebView2ContainsFullScreenElementChangedEventHandlerIUnknownQueryInterface":        ICoreWebView2ContainsFullScreenElementChangedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2ContainsFullScreenElementChangedEventHandlerIUnknownAddRef":                ICoreWebView2ContainsFullScreenElementChangedEventHandlerIUnknownAddRef,
		"ICoreWebView2ContainsFullScreenElementChangedEventHandlerIUnknownRelease":               ICoreWebView2ContainsFullScreenElementChangedEventHandlerIUnknownRelease,
		"ICoreWebView2ContainsFullScreenElementChangedEventHandlerInvoke":                        ICoreWebView2ContainsFullScreenElementChangedEventHandlerInvoke,
		"ICoreWebView2MoveFocusRequestedEventHandlerIUnknownQueryInterface":                      ICoreWebView2MoveFocusRequestedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2MoveFocusRequestedEventHandlerIUnknownAddRef":                              ICoreWebView2MoveFocusRequestedEventHandlerIUnknownAddRef,
		"ICoreWebView2MoveFocusRequestedEventHandlerIUnknownRelease":                             ICoreWebView2MoveFocusRequestedEventHandlerIUnknownRelease,
		"ICoreWebView2MoveFocusRequestedEventHandlerInvoke":                                      ICoreWebView2MoveFocusRequestedEventHandlerInvoke,
		"ICoreWebView2NewBrowserVersionAvailableEventHandlerIUnknownQueryInterface":              ICoreWebView2NewBrowserVersionAvailableEventHandlerIUnknownQueryInterface,
		"ICoreWebView2NewBrowserVersionAvailableEventHandlerIUnknownAddRef":                      ICoreWebView2NewBrowserVersionAvailableEventHandlerIUnknownAddRef,
		"ICoreWebView2NewBrowserVersionAvailableEventHandlerIUnknownRelease":                     ICoreWebView2NewBrowserVersionAvailableEventHandlerIUnknownRelease,
		"ICoreWebView2NewBrowserVersionAvailableEventHandlerInvoke":                              ICoreWebView2NewBrowserVersionAvailableEventHandlerInvoke,
		"ICoreWebView2ContentLoadingEventHandlerIUnknownQueryInterface":                          ICoreWebView2ContentLoadingEventHandlerIUnknownQueryInterface,
		"ICoreWebView2ContentLoadingEventHandlerIUnknownAddRef":                                  ICoreWebView2ContentLoadingEventHandlerIUnknownAddRef,
		"ICoreWebView2ContentLoadingEventHandlerIUnknownRelease":                                 ICoreWebView2ContentLoadingEventHandlerIUnknownRelease,
		"ICoreWebView2ContentLoadingEventHandlerInvoke":                                          ICoreWebView2ContentLoadingEventHandlerInvoke,
		"ICoreWebView2NewWindowRequestedEventHandlerIUnknownQueryInterface":                      ICoreWebView2NewWindowRequestedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2NewWindowRequestedEventHandlerIUnknownAddRef":                              ICoreWebView2NewWindowRequestedEventHandlerIUnknownAddRef,
		"ICoreWebView2NewWindowRequestedEventHandlerIUnknownRelease":                             ICoreWebView2NewWindowRequestedEventHandlerIUnknownRelease,
		"ICoreWebView2NewWindowRequestedEventHandlerInvoke":                                      ICoreWebView2NewWindowRequestedEventHandlerInvoke,
		"ICoreWebView2ProcessFailedEventHandlerIUnknownQueryInterface":                           ICoreWebView2ProcessFailedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2ProcessFailedEventHandlerIUnknownAddRef":                                   ICoreWebView2ProcessFailedEventHandlerIUnknownAddRef,
		"ICoreWebView2ProcessFailedEventHandlerIUnknownRelease":                                  ICoreWebView2ProcessFailedEventHandlerIUnknownRelease,
		"ICoreWebView2ProcessFailedEventHandlerInvoke":                                           ICoreWebView2ProcessFailedEventHandlerInvoke,
		"ICoreWebView2ScriptDialogOpeningEventHandlerIUnknownQueryInterface":                     ICoreWebView2ScriptDialogOpeningEventHandlerIUnknownQueryInterface,
		"ICoreWebView2ScriptDialogOpeningEventHandlerIUnknownAddRef":                             ICoreWebView2ScriptDialogOpeningEventHandlerIUnknownAddRef,
		"ICoreWebView2ScriptDialogOpeningEventHandlerIUnknownRelease":                            ICoreWebView2ScriptDialogOpeningEventHandlerIUnknownRelease,
		"ICoreWebView2ScriptDialogOpeningEventHandlerInvoke":                                     ICoreWebView2ScriptDialogOpeningEventHandlerInvoke,
		"ICoreWebView2ZoomFactorChangedEventHandlerIUnknownQueryInterface":                       ICoreWebView2ZoomFactorChangedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2ZoomFactorChangedEventHandlerIUnknownAddRef":                               ICoreWebView2ZoomFactorChangedEventHandlerIUnknownAddRef,
		"ICoreWebView2ZoomFactorChangedEventHandlerIUnknownRelease":                              ICoreWebView2ZoomFactorChangedEventHandlerIUnknownRelease,
		"ICoreWebView2ZoomFactorChangedEventHandlerInvoke":                                       ICoreWebView2ZoomFactorChangedEventHandlerInvoke,
		"ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerIUnknownQueryInterface":        ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerIUnknownQueryInterface,
		"ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerIUnknownAddRef":                ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerIUnknownAddRef,
		"ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerIUnknownRelease":               ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerIUnknownRelease,
		"ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerInvoke":                        ICoreWebView2CreateCoreWebView2ControllerCompletedHandlerInvoke,
		"ICoreWebView2PermissionRequestedEventHandlerIUnknownQueryInterface":                     ICoreWebView2PermissionRequestedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2PermissionRequestedEventHandlerIUnknownAddRef":                             ICoreWebView2PermissionRequestedEventHandlerIUnknownAddRef,
		"ICoreWebView2PermissionRequestedEventHandlerIUnknownRelease":                            ICoreWebView2PermissionRequestedEventHandlerIUnknownRelease,
		"ICoreWebView2PermissionRequestedEventHandlerInvoke":                                     ICoreWebView2PermissionRequestedEventHandlerInvoke,
		"ICoreWebView2DevToolsProtocolEventReceivedEventHandlerIUnknownQueryInterface":           ICoreWebView2DevToolsProtocolEventReceivedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2DevToolsProtocolEventReceivedEventHandlerIUnknownAddRef":                   ICoreWebView2DevToolsProtocolEventReceivedEventHandlerIUnknownAddRef,
		"ICoreWebView2DevToolsProtocolEventReceivedEventHandlerIUnknownRelease":                  ICoreWebView2DevToolsProtocolEventReceivedEventHandlerIUnknownRelease,
		"ICoreWebView2DevToolsProtocolEventReceivedEventHandlerInvoke":                           ICoreWebView2DevToolsProtocolEventReceivedEventHandlerInvoke,
		"ICoreWebView2SourceChangedEventHandlerIUnknownQueryInterface":                           ICoreWebView2SourceChangedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2SourceChangedEventHandlerIUnknownAddRef":                                   ICoreWebView2SourceChangedEventHandlerIUnknownAddRef,
		"ICoreWebView2SourceChangedEventHandlerIUnknownRelease":                                  ICoreWebView2SourceChangedEventHandlerIUnknownRelease,
		"ICoreWebView2SourceChangedEventHandlerInvoke":                                           ICoreWebView2SourceChangedEventHandlerInvoke,
		"ICoreWebView2ExecuteScriptCompletedHandlerIUnknownQueryInterface":                       ICoreWebView2ExecuteScriptCompletedHandlerIUnknownQueryInterface,
		"ICoreWebView2ExecuteScriptCompletedHandlerIUnknownAddRef":                               ICoreWebView2ExecuteScriptCompletedHandlerIUnknownAddRef,
		"ICoreWebView2ExecuteScriptCompletedHandlerIUnknownRelease":                              ICoreWebView2ExecuteScriptCompletedHandlerIUnknownRelease,
		"ICoreWebView2ExecuteScriptCompletedHandlerInvoke":                                       ICoreWebView2ExecuteScriptCompletedHandlerInvoke,
		"ICoreWebView2DocumentTitleChangedEventHandlerIUnknownQueryInterface":                    ICoreWebView2DocumentTitleChangedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2DocumentTitleChangedEventHandlerIUnknownAddRef":                            ICoreWebView2DocumentTitleChangedEventHandlerIUnknownAddRef,
		"ICoreWebView2DocumentTitleChangedEventHandlerIUnknownRelease":                           ICoreWebView2DocumentTitleChangedEventHandlerIUnknownRelease,
		"ICoreWebView2DocumentTitleChangedEventHandlerInvoke":                                    ICoreWebView2DocumentTitleChangedEventHandlerInvoke,
		"ICoreWebView2WebResourceRequestedEventHandlerIUnknownQueryInterface":                    ICoreWebView2WebResourceRequestedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2WebResourceRequestedEventHandlerIUnknownAddRef":                            ICoreWebView2WebResourceRequestedEventHandlerIUnknownAddRef,
		"ICoreWebView2WebResourceRequestedEventHandlerIUnknownRelease":                           ICoreWebView2WebResourceRequestedEventHandlerIUnknownRelease,
		"ICoreWebView2WebResourceRequestedEventHandlerInvoke":                                    ICoreWebView2WebResourceRequestedEventHandlerInvoke,
		"ICoreWebView2FocusChangedEventHandlerIUnknownQueryInterface":                            ICoreWebView2FocusChangedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2FocusChangedEventHandlerIUnknownAddRef":                                    ICoreWebView2FocusChangedEventHandlerIUnknownAddRef,
		"ICoreWebView2FocusChangedEventHandlerIUnknownRelease":                                   ICoreWebView2FocusChangedEventHandlerIUnknownRelease,
		"ICoreWebView2FocusChangedEventHandlerInvoke":                                            ICoreWebView2FocusChangedEventHandlerInvoke,
		"ICoreWebView2WebMessageReceivedEventHandlerIUnknownQueryInterface":                      ICoreWebView2WebMessageReceivedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2WebMessageReceivedEventHandlerIUnknownAddRef":                              ICoreWebView2WebMessageReceivedEventHandlerIUnknownAddRef,
		"ICoreWebView2WebMessageReceivedEventHandlerIUnknownRelease":                             ICoreWebView2WebMessageReceivedEventHandlerIUnknownRelease,
		"ICoreWebView2WebMessageReceivedEventHandlerInvoke":                                      ICoreWebView2WebMessageReceivedEventHandlerInvoke,
		"ICoreWebView2HistoryChangedEventHandlerIUnknownQueryInterface":                          ICoreWebView2HistoryChangedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2HistoryChangedEventHandlerIUnknownAddRef":                                  ICoreWebView2HistoryChangedEventHandlerIUnknownAddRef,
		"ICoreWebView2HistoryChangedEventHandlerIUnknownRelease":                                 ICoreWebView2HistoryChangedEventHandlerIUnknownRelease,
		"ICoreWebView2HistoryChangedEventHandlerInvoke":                                          ICoreWebView2HistoryChangedEventHandlerInvoke,
		"ICoreWebView2WindowCloseRequestedEventHandlerIUnknownQueryInterface":                    ICoreWebView2WindowCloseRequestedEventHandlerIUnknownQueryInterface,
		"ICoreWebView2WindowCloseRequestedEventHandlerIUnknownAddRef":                            ICoreWebView2WindowCloseRequestedEventHandlerIUnknownAddRef,
		"ICoreWebView2WindowCloseRequestedEventHandlerIUnknownRelease":                           ICoreWebView2WindowCloseRequestedEventHandlerIUnknownRelease,
		"ICoreWebView2WindowCloseRequestedEventHandlerInvoke":                                    ICoreWebView2WindowCloseRequestedEventHandlerInvoke,
	}
}

func TestEveryComCallbackTakesOnlyWordSizedArguments(t *testing.T) {
	word := unsafe.Sizeof(uintptr(0))
	callbacks := callbackTable()
	if len(callbacks) < 100 {
		t.Fatalf("callback table lists %d entries, want every handler", len(callbacks))
	}
	for name, fn := range callbacks {
		ft := reflect.TypeOf(fn)
		if ft.NumOut() != 1 || ft.Out(0).Size() != word {
			t.Errorf("%s: want a single word-sized result, got %v", name, ft)
		}
		for i := 0; i < ft.NumIn(); i++ {
			arg := ft.In(i)
			switch arg.Kind() {
			case reflect.Struct, reflect.Array, reflect.String, reflect.Slice, reflect.Interface, reflect.Complex64, reflect.Complex128:
				t.Errorf("%s: argument %d is %v, not a word-sized scalar", name, i, arg)
			default:
				if arg.Size() > word {
					t.Errorf("%s: argument %d is %v, wider than uintptr", name, i, arg)
				}
			}
		}
	}
}

func TestEveryComCallbackRegistersWithoutPanic(t *testing.T) {
	for name, fn := range callbackTable() {
		if proc := NewComProc(fn); proc == 0 {
			t.Errorf("%s: NewComProc returned a null procedure", name)
		}
	}
}
