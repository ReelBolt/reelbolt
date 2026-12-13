//go:build windows

package editorhost

import (
	"unsafe"

	"github.com/ReelBolt/reelbolt/runner/cmd/reelbolt-runner-desktop/internal/webview2/com"
)

const (
	pageStateScript    = `JSON.stringify({readyState:document.readyState,title:document.title.slice(0,80),origin:location.origin})`
	pageDetailScript   = `JSON.stringify({scripts:document.scripts.length,errors:window.__errors||null,loadedFlag:window.__loaded||null,body:document.body&&document.body.innerText.slice(0,80)})`
	pageStateMaxProbes = 6
	titleLogLimit      = 80
	pageStateLogLimit  = 300
)

func (h *nativeHost) registerDiagnostics() {
	h.registerNavigationCompleted(false)
	h.registerNavigationCompleted(true)
	h.registerSourceChanged()
	h.registerTitleChanged()
	h.registerProcessFailed()
}

func (h *nativeHost) registerNavigationCompleted(frame bool) {
	handler := &navigationCompletedHandler{host: h, frame: frame}
	object := com.NewICoreWebView2NavigationCompletedEventHandler(handler)
	handler.self = unsafe.Pointer(object)
	h.keep = append(h.keep, handler, object)
	var err error
	if frame {
		_, err = h.webview.AddFrameNavigationCompleted(object)
	} else {
		_, err = h.webview.AddNavigationCompleted(object)
	}
	stage("handler", "navigation_completed frame=%t registered err=%v", frame, err)
}

func (h *nativeHost) registerSourceChanged() {
	handler := &sourceChangedHandler{host: h}
	object := com.NewICoreWebView2SourceChangedEventHandler(handler)
	handler.self = unsafe.Pointer(object)
	h.keep = append(h.keep, handler, object)
	_, err := h.webview.AddSourceChanged(object)
	stage("handler", "source_changed registered err=%v", err)
}

func (h *nativeHost) registerTitleChanged() {
	handler := &titleChangedHandler{host: h}
	object := com.NewICoreWebView2DocumentTitleChangedEventHandler(handler)
	handler.self = unsafe.Pointer(object)
	h.keep = append(h.keep, handler, object)
	_, err := h.webview.AddDocumentTitleChanged(object)
	stage("handler", "document_title_changed registered err=%v", err)
}

func (h *nativeHost) registerProcessFailed() {
	handler := &processFailedHandler{host: h}
	object := com.NewICoreWebView2ProcessFailedEventHandler(handler)
	handler.self = unsafe.Pointer(object)
	h.keep = append(h.keep, handler, object)
	_, err := h.webview.AddProcessFailed(object)
	stage("handler", "process_failed registered err=%v", err)
}

func (h *nativeHost) probeTick() {
	h.ticks++
	if h.ticks >= probeTimerTicks {
		call(procKillTimer, h.hwnd, probeTimerID)
	}
	h.probePageState()
}

func (h *nativeHost) probePageState() {
	if h.probes >= pageStateMaxProbes {
		return
	}
	h.probes++
	h.runProbe("page_state", pageStateScript)
	h.runProbe("page_detail", pageDetailScript)
}

func (h *nativeHost) runProbe(name, script string) {
	handler := &pageStateHandler{name: name}
	object := com.NewICoreWebView2ExecuteScriptCompletedHandler(handler)
	handler.self = unsafe.Pointer(object)
	h.keep = append(h.keep, handler, object)
	err := h.webview.ExecuteScript(script, object)
	stage(name, "script requested err=%v", err)
}

func (s *webviewSurface) logSettingsState() {
	settings, err := s.loadSettings()
	if err != nil {
		stage("settings_state", "unavailable: %v", err)
		return
	}
	script, scriptErr := settings.GetIsScriptEnabled()
	webMessage, webMessageErr := settings.GetIsWebMessageEnabled()
	hostObjects, hostObjectsErr := settings.GetAreHostObjectsAllowed()
	devTools, devToolsErr := settings.GetAreDevToolsEnabled()
	stage("settings_state", "script=%t(%v) web_message=%t(%v) host_objects=%t(%v) dev_tools=%t(%v)",
		script, scriptErr, webMessage, webMessageErr, hostObjects, hostObjectsErr, devTools, devToolsErr)
}

type navigationCompletedHandler struct {
	comObject
	host  *nativeHost
	frame bool
}

func (n *navigationCompletedHandler) NavigationCompleted(_ *com.ICoreWebView2, args *com.ICoreWebView2NavigationCompletedEventArgs) uintptr {
	if args == nil {
		stage("navigation_completed", "frame=%t without arguments", n.frame)
		return 0
	}
	success, successErr := args.GetIsSuccess()
	status, statusErr := args.GetWebErrorStatus()
	stage("navigation_completed", "frame=%t success=%t web_error_status=%d success_err=%v status_err=%v", n.frame, success, status, successErr, statusErr)
	if !n.frame {
		n.host.probePageState()
	}
	return 0
}

type sourceChangedHandler struct {
	comObject
	host *nativeHost
}

func (s *sourceChangedHandler) SourceChanged(_ *com.ICoreWebView2, _ *com.ICoreWebView2SourceChangedEventArgs) uintptr {
	source, err := s.host.webview.GetSource()
	stage("source_changed", "origin=%s err=%v", originOf(source), err)
	return 0
}

type titleChangedHandler struct {
	comObject
	host *nativeHost
}

func (t *titleChangedHandler) DocumentTitleChanged(_ *com.ICoreWebView2, _ *com.IUnknown) uintptr {
	title, err := t.host.webview.GetDocumentTitle()
	stage("document_title_changed", "title=%q err=%v", truncateText(title, titleLogLimit), err)
	return 0
}

type processFailedHandler struct {
	comObject
	host *nativeHost
}

func (p *processFailedHandler) ProcessFailed(_ *com.ICoreWebView2, args *com.ICoreWebView2ProcessFailedEventArgs) uintptr {
	if args == nil {
		stage("process_failed", "without arguments")
		return 0
	}
	kind, err := args.GetProcessFailedKind()
	stage("process_failed", "kind=%d err=%v", kind, err)
	return 0
}

type pageStateHandler struct {
	comObject
	name string
}

func (p *pageStateHandler) ExecuteScriptCompleted(code uintptr, result string) uintptr {
	stage(p.name, "hresult=0x%08x result=%s", uint32(code), truncateText(result, pageStateLogLimit))
	return 0
}
