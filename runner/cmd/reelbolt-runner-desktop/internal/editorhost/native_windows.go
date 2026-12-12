//go:build windows

package editorhost

import (
	"errors"
	"fmt"
	"os"
	"runtime"
	"sync"
	"sync/atomic"
	"time"
	"unsafe"

	"golang.org/x/sys/windows"

	"github.com/ReelBolt/reelbolt/runner/cmd/reelbolt-runner-desktop/internal/webview2/com"
	"github.com/ReelBolt/reelbolt/runner/cmd/reelbolt-runner-desktop/internal/webview2/loader"
)

const (
	wmDestroy         = 0x0002
	wmSize            = 0x0005
	wmSetFocus        = 0x0007
	wmClose           = 0x0010
	wmTimer           = 0x0113
	probeTimerID      = 1
	probeTimerMillis  = 5000
	probeTimerTicks   = 2
	wsOverlappedFrame = 0x00CF0000
	swShow            = 5
	idcArrow          = 32512
	colorWindow       = 5
	cwUseDefault      = 0x80000000
	startupDeadline   = 60 * time.Second
	hrNoInterface     = 0x80004002
	hrInvalidPointer  = 0x80004003
	blockedStatus     = 403
)

var (
	user32              = windows.NewLazySystemDLL("user32.dll")
	ole32               = windows.NewLazySystemDLL("ole32.dll")
	procRegisterClassEx = user32.NewProc("RegisterClassExW")
	procCreateWindowEx  = user32.NewProc("CreateWindowExW")
	procDefWindowProc   = user32.NewProc("DefWindowProcW")
	procShowWindow      = user32.NewProc("ShowWindow")
	procSetForeground   = user32.NewProc("SetForegroundWindow")
	procGetMessage      = user32.NewProc("GetMessageW")
	procTranslateMsg    = user32.NewProc("TranslateMessage")
	procDispatchMsg     = user32.NewProc("DispatchMessageW")
	procPostMessage     = user32.NewProc("PostMessageW")
	procPostQuit        = user32.NewProc("PostQuitMessage")
	procSetTimer        = user32.NewProc("SetTimer")
	procKillTimer       = user32.NewProc("KillTimer")
	procGetClientRect   = user32.NewProc("GetClientRect")
	procLoadCursor      = user32.NewProc("LoadCursorW")
	procCoInitializeEx  = ole32.NewProc("CoInitializeEx")
)

func call(proc *windows.LazyProc, args ...uintptr) uintptr {
	result, _, _ := proc.Call(args...)
	return result
}

var iidIUnknown = windows.GUID{Data4: [8]byte{0xC0, 0, 0, 0, 0, 0, 0, 0x46}}

type wndClassEx struct {
	size       uint32
	style      uint32
	wndProc    uintptr
	clsExtra   int32
	wndExtra   int32
	instance   windows.Handle
	icon       uintptr
	cursor     uintptr
	background uintptr
	menuName   *uint16
	className  *uint16
	iconSmall  uintptr
}

type winMsg struct {
	hwnd    uintptr
	message uint32
	wParam  uintptr
	lParam  uintptr
	time    uint32
	pt      [2]int32
}

type winRect struct{ left, top, right, bottom int32 }

var activeHost atomic.Pointer[nativeHost]

var stages = newStageLog(os.Stderr)

func stage(name, format string, args ...any) { stages.Stage(name, format, args...) }

type nativeHost struct {
	target  string
	dataDir string
	hwnd    uintptr

	env        *com.ICoreWebView2Environment
	controller *com.ICoreWebView2Controller
	webview    *com.ICoreWebView2
	keep       []any
	probes     int
	ticks      int

	mu     sync.Mutex
	runErr error
	ready  atomic.Bool
}

func HostAvailable() bool {
	if archRefusal(runtime.GOOS, runtime.GOARCH) != nil {
		return false
	}
	_, err := loader.GetAvailableCoreWebView2BrowserVersionString("")
	return err == nil
}

func RunNative(target string) error {
	if err := archRefusal(runtime.GOOS, runtime.GOARCH); err != nil {
		return err
	}
	policy, err := newEditorPolicy(target)
	if err != nil {
		return err
	}
	stage("start", "origin=%s", policy.origin)
	version, versionErr := loader.GetAvailableCoreWebView2BrowserVersionString("")
	stage("runtime", "version=%q err=%v", version, versionErr)
	runtime.LockOSThread()
	defer runtime.UnlockOSThread()
	dataDir, err := prepareUserDataDir()
	if err != nil {
		return fmt.Errorf("editor_window_data_dir_failed: %w", err)
	}
	hr, _, _ := procCoInitializeEx.Call(0, windows.COINIT_APARTMENTTHREADED)
	stage("com_init", "hresult=0x%08x", uint32(hr))
	if int32(hr) < 0 {
		return fmt.Errorf("editor_window_com_failed: HRESULT 0x%08x", uint32(hr))
	}
	host := &nativeHost{target: target, dataDir: dataDir}
	activeHost.Store(host)
	if err := host.createWindow(); err != nil {
		return err
	}
	watchdog := time.AfterFunc(startupDeadline, func() {
		if !host.ready.Load() {
			host.fail(errors.New("editor_window_webview2_failed: startup timed out"))
		}
	})
	defer watchdog.Stop()
	arguments, argumentsErr := browserArguments(policy.origin)
	if argumentsErr != nil {
		return argumentsErr
	}
	envErr := loader.CreateCoreWebView2EnvironmentWithOptions(&environmentCompleted{host: host}, loader.WithUserDataFolder(dataDir), loader.WithAdditionalBrowserArguments(arguments))
	stage("environment_requested", "err=%v", envErr)
	if envErr != nil {
		return fmt.Errorf("editor_window_webview2_failed: %w", envErr)
	}
	stage("message_loop", "started")
	host.messageLoop()
	stage("message_loop", "ended")
	host.mu.Lock()
	defer host.mu.Unlock()
	return host.runErr
}

func prepareUserDataDir() (string, error) {
	base, err := os.UserCacheDir()
	if err != nil {
		return "", err
	}
	dir := editorWebViewDataDir(base)
	if err := os.MkdirAll(dir, 0o700); err != nil {
		stage("data_dir", "create failed: %v", err)
		return "", err
	}
	if err := restrictToOwner(dir); err != nil {
		stage("data_dir", "restrict failed: %v", err)
		return "", err
	}
	stage("data_dir", "ready")
	return dir, nil
}

func restrictToOwner(dir string) error {
	user, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		return err
	}
	acl, err := windows.ACLFromEntries([]windows.EXPLICIT_ACCESS{{
		AccessPermissions: windows.GENERIC_ALL,
		AccessMode:        windows.GRANT_ACCESS,
		Inheritance:       windows.SUB_CONTAINERS_AND_OBJECTS_INHERIT,
		Trustee: windows.TRUSTEE{
			TrusteeForm:  windows.TRUSTEE_IS_SID,
			TrusteeType:  windows.TRUSTEE_IS_USER,
			TrusteeValue: windows.TrusteeValueFromSID(user.User.Sid),
		},
	}}, nil)
	if err != nil {
		return err
	}
	return windows.SetNamedSecurityInfo(dir, windows.SE_FILE_OBJECT,
		windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION,
		nil, nil, acl, nil)
}

func (h *nativeHost) createWindow() error {
	var instance windows.Handle
	if err := windows.GetModuleHandleEx(0, nil, &instance); err != nil {
		return fmt.Errorf("editor_window_create_failed: %w", err)
	}
	className, _ := windows.UTF16PtrFromString("ReelBoltEditorWindow")
	title, _ := windows.UTF16PtrFromString("ReelBolt Editor")
	cursor, _, _ := procLoadCursor.Call(0, idcArrow)
	class := wndClassEx{
		wndProc:    windows.NewCallback(windowProc),
		instance:   instance,
		cursor:     cursor,
		background: colorWindow + 1,
		className:  className,
	}
	class.size = uint32(unsafe.Sizeof(class))
	if atom, _, callErr := procRegisterClassEx.Call(uintptr(unsafe.Pointer(&class))); atom == 0 {
		return fmt.Errorf("editor_window_create_failed: %w", callErr)
	}
	hwnd, _, callErr := procCreateWindowEx.Call(0,
		uintptr(unsafe.Pointer(className)), uintptr(unsafe.Pointer(title)),
		wsOverlappedFrame, cwUseDefault, cwUseDefault, 1440, 900,
		0, 0, uintptr(instance), 0)
	if hwnd == 0 {
		return fmt.Errorf("editor_window_create_failed: %w", callErr)
	}
	h.hwnd = hwnd
	call(procShowWindow, hwnd, swShow)
	foreground := call(procSetForeground, hwnd)
	var r winRect
	call(procGetClientRect, hwnd, uintptr(unsafe.Pointer(&r)))
	stage("window", "created hwnd=0x%x shown client=%dx%d foreground=%d", hwnd, r.right-r.left, r.bottom-r.top, foreground)
	return nil
}

func (h *nativeHost) messageLoop() {
	var msg winMsg
	for {
		got, _, _ := procGetMessage.Call(uintptr(unsafe.Pointer(&msg)), 0, 0, 0)
		if int32(got) <= 0 {
			return
		}
		call(procTranslateMsg, uintptr(unsafe.Pointer(&msg)))
		call(procDispatchMsg, uintptr(unsafe.Pointer(&msg)))
	}
}

func (h *nativeHost) abort(err error) {
	stage("abort", "%v", err)
	fmt.Fprintf(os.Stderr, "reelbolt-runner-desktop: %v\n", err)
	os.Exit(1)
}

func (h *nativeHost) fail(err error) {
	stage("fail", "%v", err)
	h.mu.Lock()
	if h.runErr == nil {
		h.runErr = err
	}
	h.mu.Unlock()
	call(procPostMessage, h.hwnd, wmClose, 0, 0)
}

func (h *nativeHost) resize() {
	if h.controller == nil {
		return
	}
	var r winRect
	call(procGetClientRect, h.hwnd, uintptr(unsafe.Pointer(&r)))
	err := h.controller.PutBounds(com.RECT{Left: r.left, Top: r.top, Right: r.right, Bottom: r.bottom})
	stage("bounds", "set %dx%d err=%v", r.right-r.left, r.bottom-r.top, err)
	if err != nil {
		h.fail(fmt.Errorf("editor_window_resize_failed: %w", err))
	}
}

func (h *nativeHost) shutdown() {
	if h.controller != nil {
		_ = h.controller.PutIsVisible(false)
		_ = h.controller.Close()
	}
}

func windowProc(hwnd, msg, wparam, lparam uintptr) uintptr {
	h := activeHost.Load()
	switch msg {
	case wmSize:
		stage("window_message", "size")
		if h != nil {
			h.resize()
		}
		return 0
	case wmSetFocus:
		if h != nil && h.controller != nil && h.ready.Load() {
			_ = h.controller.MoveFocus(0)
		}
		return 0
	case wmTimer:
		if h != nil {
			h.probeTick()
		}
		return 0
	case wmClose:
		stage("window_message", "close")
	case wmDestroy:
		stage("window_message", "destroy")
		if h != nil {
			h.shutdown()
		}
		call(procPostQuit, 0)
		return 0
	}
	ret, _, _ := procDefWindowProc.Call(hwnd, msg, wparam, lparam)
	return ret
}

func orMissing(err error, what string) error {
	if err != nil {
		return err
	}
	return errors.New(what)
}

func pointerFromAddress(address uintptr) unsafe.Pointer {
	return *(*unsafe.Pointer)(unsafe.Pointer(&address))
}

type comObject struct {
	refs atomic.Int32
	self unsafe.Pointer
}

func (o *comObject) QueryInterface(refiid, object uintptr) uintptr {
	if object == 0 {
		return hrInvalidPointer
	}
	out := (*unsafe.Pointer)(pointerFromAddress(object))
	if refiid != 0 && *(*windows.GUID)(pointerFromAddress(refiid)) == iidIUnknown {
		*out = o.self
		o.refs.Add(1)
		return 0
	}
	*out = nil
	return hrNoInterface
}

func (o *comObject) AddRef() uintptr { return uintptr(o.refs.Add(1)) }

func (o *comObject) Release() uintptr {
	n := o.refs.Add(-1)
	if n < 0 {
		o.refs.Store(0)
		return 0
	}
	return uintptr(n)
}

type environmentCompleted struct{ host *nativeHost }

func (e *environmentCompleted) EnvironmentCompleted(code loader.HRESULT, created *loader.ICoreWebView2Environment) loader.HRESULT {
	h := e.host
	stage("environment", "hresult=0x%08x created=%t", uint32(code), created != nil)
	if code < 0 || created == nil {
		h.fail(fmt.Errorf("editor_window_webview2_failed: environment HRESULT 0x%08x", uint32(code)))
		return 0
	}
	env := (*com.ICoreWebView2Environment)(unsafe.Pointer(created))
	env.AddRef()
	h.env = env
	handler := &controllerCompleted{host: h}
	object := com.NewICoreWebView2CreateCoreWebView2ControllerCompletedHandler(handler)
	handler.self = unsafe.Pointer(object)
	h.keep = append(h.keep, handler, object)
	if err := env.CreateCoreWebView2Controller(com.HWND(h.hwnd), object); err != nil {
		h.fail(fmt.Errorf("editor_window_webview2_failed: controller: %w", err))
	}
	return 0
}

type controllerCompleted struct {
	comObject
	host *nativeHost
}

func (c *controllerCompleted) CreateCoreWebView2ControllerCompleted(code uintptr, controller *com.ICoreWebView2Controller) uintptr {
	h := c.host
	stage("controller", "hresult=0x%08x created=%t", uint32(code), controller != nil)
	if int32(code) < 0 || controller == nil {
		h.fail(fmt.Errorf("editor_window_webview2_failed: controller HRESULT 0x%08x", uint32(code)))
		return 0
	}
	controller.AddRef()
	h.controller = controller
	webview, err := controller.GetCoreWebView2()
	if err != nil || webview == nil {
		h.fail(fmt.Errorf("editor_window_webview2_failed: core webview: %w", orMissing(err, "no core webview")))
		return 0
	}
	webview.AddRef()
	h.webview = webview
	stage("webview", "obtained")
	if err := controller.PutIsVisible(false); err != nil {
		h.fail(fmt.Errorf("editor_window_webview2_failed: hide: %w", err))
		return 0
	}
	h.resize()
	h.registerDiagnostics()
	surface := &webviewSurface{host: h}
	if err := lockDownAndNavigate(surface, h.target); err != nil {
		h.fail(err)
		return 0
	}
	surface.logSettingsState()
	showErr := controller.PutIsVisible(true)
	stage("visible", "put_IsVisible(true) err=%v", showErr)
	if showErr != nil {
		h.fail(fmt.Errorf("editor_window_webview2_failed: show: %w", showErr))
		return 0
	}
	h.ready.Store(true)
	call(procSetTimer, h.hwnd, probeTimerID, probeTimerMillis, 0)
	stage("ready", "lockdown applied and navigation started")
	_ = controller.MoveFocus(0)
	return 0
}

type webviewSurface struct {
	host     *nativeHost
	settings *com.ICoreWebView2Settings
}

var errSettingUnavailable = errors.New("the WebView2 runtime does not offer this setting")

func (s *webviewSurface) loadSettings() (*com.ICoreWebView2Settings, error) {
	if s.settings != nil {
		return s.settings, nil
	}
	settings, err := s.host.webview.GetSettings()
	if err != nil || settings == nil {
		return nil, fmt.Errorf("settings unavailable: %w", orMissing(err, "no settings object"))
	}
	s.settings = settings
	return settings, nil
}

func (s *webviewSurface) DisableSetting(name editorSetting) error {
	err := s.disableSetting(name)
	stage("setting", "%s disabled hresult=%s err=%v", name, hexResult(err), err)
	return err
}

func (s *webviewSurface) disableSetting(name editorSetting) error {
	settings, err := s.loadSettings()
	if err != nil {
		return err
	}
	switch name {
	case settingHostObjects:
		return settings.PutAreHostObjectsAllowed(false)
	case settingWebMessages:
		return settings.PutIsWebMessageEnabled(false)
	case settingDevTools:
		return settings.PutAreDevToolsEnabled(false)
	case settingContextMenus:
		return settings.PutAreDefaultContextMenusEnabled(false)
	case settingStatusBar:
		return settings.PutIsStatusBarEnabled(false)
	case settingAutofill:
		extended := settings.GetICoreWebView2Settings4()
		if extended == nil {
			return errSettingUnavailable
		}
		return extended.PutIsGeneralAutofillEnabled(false)
	case settingPasswordSave:
		extended := settings.GetICoreWebView2Settings4()
		if extended == nil {
			return errSettingUnavailable
		}
		return extended.PutIsPasswordAutosaveEnabled(false)
	case settingAcceleratorKeys:
		extended := settings.GetICoreWebView2Settings3()
		if extended == nil {
			return errSettingUnavailable
		}
		return extended.PutAreBrowserAcceleratorKeysEnabled(false)
	}
	return fmt.Errorf("unknown setting %q", name)
}

func (s *webviewSurface) Subscribe(kind navKind, decide func(navEvent) navVerdict) error {
	err := s.subscribe(kind, decide)
	stage("handler", "%s registered hresult=%s err=%v", kind, hexResult(err), err)
	return err
}

func (s *webviewSurface) subscribe(kind navKind, decide func(navEvent) navVerdict) error {
	h := s.host
	switch kind {
	case navTopLevel, navFrame:
		handler := &navigationStartingHandler{host: h, kind: kind, decide: decide}
		object := com.NewICoreWebView2NavigationStartingEventHandler(handler)
		handler.self = unsafe.Pointer(object)
		h.keep = append(h.keep, handler, object)
		if kind == navTopLevel {
			_, err := h.webview.AddNavigationStarting(object)
			return err
		}
		_, err := h.webview.AddFrameNavigationStarting(object)
		return err
	case navResource:
		handler := &resourceHandler{host: h, decide: decide}
		object := com.NewICoreWebView2WebResourceRequestedEventHandler(handler)
		handler.self = unsafe.Pointer(object)
		h.keep = append(h.keep, handler, object)
		if _, err := h.webview.AddWebResourceRequested(object); err != nil {
			return err
		}
		return h.webview.AddWebResourceRequestedFilter("*", com.COREWEBVIEW2_WEB_RESOURCE_CONTEXT_ALL)
	case navPermission:
		handler := &permissionHandler{host: h, decide: decide}
		object := com.NewICoreWebView2PermissionRequestedEventHandler(handler)
		handler.self = unsafe.Pointer(object)
		h.keep = append(h.keep, handler, object)
		_, err := h.webview.AddPermissionRequested(object)
		return err
	case navDownload:
		extended := h.webview.GetICoreWebView2_4()
		if extended == nil {
			return errSettingUnavailable
		}
		handler := &downloadHandler{host: h, decide: decide}
		object := com.NewICoreWebView2DownloadStartingEventHandler(handler)
		handler.self = unsafe.Pointer(object)
		h.keep = append(h.keep, handler, object)
		_, err := extended.AddDownloadStarting(object)
		return err
	case navNewWindow:
		handler := &newWindowHandler{host: h, decide: decide}
		object := com.NewICoreWebView2NewWindowRequestedEventHandler(handler)
		handler.self = unsafe.Pointer(object)
		h.keep = append(h.keep, handler, object)
		_, err := h.webview.AddNewWindowRequested(object)
		return err
	}
	return fmt.Errorf("unknown handler kind %d", int(kind))
}

func (s *webviewSurface) Navigate(uri string) error {
	err := s.host.webview.Navigate(uri)
	slot := unsafe.Offsetof(com.ICoreWebView2Vtbl{}.Navigate) / unsafe.Sizeof(uintptr(0))
	if err != nil {
		stage("navigate", "failed hresult=%s origin=%s %s vtable_slot=%d err=%v", hexResult(err), originOf(uri), uriShape(uri), slot, err)
		return err
	}
	stage("navigate", "started hresult=0x00000000 origin=%s", originOf(uri))
	return nil
}

type navigationStartingHandler struct {
	comObject
	host   *nativeHost
	kind   navKind
	decide func(navEvent) navVerdict
}

func (n *navigationStartingHandler) NavigationStarting(_ *com.ICoreWebView2, args *com.ICoreWebView2NavigationStartingEventArgs) uintptr {
	if args == nil {
		n.host.abort(fmt.Errorf("editor_window_event_failed: %s without arguments", n.kind))
		return 0
	}
	uri, uriErr := args.GetUri()
	redirected, _ := args.GetIsRedirected()
	verdict := n.decide(navEvent{Kind: n.kind, URI: uri, URIErr: uriErr})
	stage("navigation_starting", "kind=%s origin=%s redirected=%t cancel=%t uri_err=%v", n.kind, originOf(uri), redirected, verdict.Cancel, uriErr)
	if verdict.Cancel {
		if err := args.PutCancel(true); err != nil {
			n.host.abort(fmt.Errorf("editor_window_event_failed: %s cancel: %w", n.kind, err))
		}
	}
	return 0
}

type newWindowHandler struct {
	comObject
	host   *nativeHost
	decide func(navEvent) navVerdict
}

func (n *newWindowHandler) NewWindowRequested(_ *com.ICoreWebView2, args *com.ICoreWebView2NewWindowRequestedEventArgs) uintptr {
	if args == nil {
		n.host.abort(errors.New("editor_window_event_failed: new_window_requested without arguments"))
		return 0
	}
	verdict := n.decide(navEvent{Kind: navNewWindow})
	stage("new_window_requested", "handled=%t", verdict.Handled)
	if err := args.PutHandled(verdict.Handled); err != nil {
		n.host.abort(fmt.Errorf("editor_window_event_failed: new_window_requested handled: %w", err))
	}
	return 0
}

type resourceHandler struct {
	comObject
	host   *nativeHost
	decide func(navEvent) navVerdict
}

func (r *resourceHandler) WebResourceRequested(_ *com.ICoreWebView2, args *com.ICoreWebView2WebResourceRequestedEventArgs) uintptr {
	if args == nil {
		r.host.abort(errors.New("editor_window_event_failed: web_resource_requested without arguments"))
		return 0
	}
	request, requestErr := args.GetRequest()
	uri := ""
	uriErr := requestErr
	if requestErr == nil && request != nil {
		uri, uriErr = request.GetUri()
	} else if requestErr == nil {
		uriErr = errors.New("no request")
	}
	if !r.decide(navEvent{Kind: navResource, URI: uri, URIErr: uriErr}).Cancel {
		return 0
	}
	response, err := r.host.env.CreateWebResourceResponse(nil, blockedStatus, "Blocked", "")
	if err == nil {
		err = args.PutResponse(response)
	}
	stage("web_resource_blocked", "origin=%s hresult=%s err=%v", originOf(uri), hexResult(err), err)
	if err != nil {
		r.host.abort(fmt.Errorf("editor_window_event_failed: web_resource_requested block: %w", err))
	}
	return 0
}

type permissionHandler struct {
	comObject
	host   *nativeHost
	decide func(navEvent) navVerdict
}

func (p *permissionHandler) PermissionRequested(_ *com.ICoreWebView2, args *com.ICoreWebView2PermissionRequestedEventArgs) uintptr {
	if args == nil {
		p.host.abort(errors.New("editor_window_event_failed: permission_requested without arguments"))
		return 0
	}
	kind, kindErr := args.GetPermissionKind()
	uri, uriErr := args.GetUri()
	if kindErr != nil {
		uriErr = kindErr
	}
	verdict := p.decide(navEvent{Kind: navPermission, URI: uri, URIErr: uriErr, Permission: uint32(kind)})
	state := com.COREWEBVIEW2_PERMISSION_STATE(com.COREWEBVIEW2_PERMISSION_STATE_ALLOW)
	outcome := "permission_allowed"
	if verdict.Cancel {
		state = com.COREWEBVIEW2_PERMISSION_STATE(com.COREWEBVIEW2_PERMISSION_STATE_DENY)
		outcome = "permission_denied"
	}
	err := args.PutState(state)
	stage(outcome, "kind=%d origin=%s hresult=%s err=%v", kind, originOf(uri), hexResult(err), err)
	if err != nil {
		p.host.abort(fmt.Errorf("editor_window_event_failed: permission_requested %s: %w", outcome, err))
	}
	return 0
}

type downloadHandler struct {
	comObject
	host   *nativeHost
	decide func(navEvent) navVerdict
}

func (d *downloadHandler) DownloadStarting(_ *com.ICoreWebView2, args *com.ICoreWebView2DownloadStartingEventArgs) uintptr {
	if args == nil {
		d.host.abort(errors.New("editor_window_event_failed: download_starting without arguments"))
		return 0
	}
	uri, uriErr := downloadURI(args)
	verdict := d.decide(navEvent{Kind: navDownload, URI: uri, URIErr: uriErr})
	if !verdict.Cancel {
		stage("download_allowed", "origin=%s", originOf(uri))
		return 0
	}
	err := args.PutCancel(true)
	stage("download_cancelled", "origin=%s uri_err=%v hresult=%s err=%v", originOf(uri), uriErr, hexResult(err), err)
	if err != nil {
		d.host.abort(fmt.Errorf("editor_window_event_failed: download_starting cancel: %w", err))
	}
	return 0
}

func downloadURI(args *com.ICoreWebView2DownloadStartingEventArgs) (string, error) {
	operation, err := args.GetDownloadOperation()
	if err != nil || operation == nil {
		return "", orMissing(err, "no download operation")
	}
	return operation.GetUri()
}
