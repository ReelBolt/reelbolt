package editorhost

import (
	"strings"
	"testing"
)

func TestBrowserArgumentsBlackholeEverythingButTheEditorOrigin(t *testing.T) {
	args, err := browserArguments("http://127.0.0.1:4100")
	if err != nil {
		t.Fatal(err)
	}
	for _, want := range []string{"--proxy-server=http://127.0.0.1:1", "--proxy-bypass-list=<-loopback>;127.0.0.1:4100", "--dns-prefetch-disable", "--force-webrtc-ip-handling-policy=disable_non_proxied_udp", "--webrtc-ip-handling-policy=disable_non_proxied_udp"} {
		if !strings.Contains(args, want) {
			t.Errorf("missing %q in %q", want, args)
		}
	}
	if n := strings.Count(args, "--disable-features="); n != 1 {
		t.Errorf("--disable-features appears %d times in %q; Chromium keeps only one", n, args)
	}
	for _, feature := range []string{"NetworkPrediction", "SpeculationRulesPrefetch", "WebRtcHideLocalIpsWithMdns", "WebRtcUseGpuMemoryBufferVideoFrames"} {
		if !strings.Contains(args, feature) {
			t.Errorf("feature %q is not disabled in %q", feature, args)
		}
	}
	if _, err := browserArguments("nothing"); err == nil {
		t.Fatal("accepted an origin without a host")
	}
}

func TestResourcePolicyAllowsOnlyTheEditorOrigin(t *testing.T) {
	const origin = "http://127.0.0.1:4100"
	cases := map[string]bool{
		origin + "/app/editor/local/":          true,
		origin + "/assets/a.js":                true,
		"ws://127.0.0.1:4100/socket":           true,
		"ws://127.0.0.1:4200/socket":           false,
		"wss://127.0.0.1:4100/socket":          false,
		"data:image/png;base64,AAAA":           true,
		"blob:http://127.0.0.1:4100/1b2c":      true,
		"blob:http://127.0.0.1:4200/1b2c":      false,
		"http://127.0.0.1:4200/hit?via=iframe": false,
		"http://localhost:4100/":               false,
		"https://example.com/x":                false,
		"http://user@127.0.0.1:4100/":          false,
		"file:///c:/windows/win.ini":           false,
		"ftp://127.0.0.1:4100/x":               false,
	}
	for uri, want := range cases {
		if got := resourceAllowed(origin, uri); got != want {
			t.Errorf("resourceAllowed(%q) = %v want %v", uri, got, want)
		}
	}
}

func TestDownloadsAreAllowedOnlyFromTheEngineOrigin(t *testing.T) {
	const origin = "http://127.0.0.1:4100"
	cases := map[string]bool{
		origin + "/api/v1/projects/1/files/2/content": true,
		"blob:" + origin + "/1b2c":                    true,
		"blob:http://127.0.0.1:4200/1b2c":             false,
		"data:text/plain,x":                           false,
		"http://127.0.0.1:4200/x":                     false,
		"file:///c:/x":                                false,
	}
	for uri, want := range cases {
		if got := downloadAllowed(origin, uri); got != want {
			t.Errorf("downloadAllowed(%q) = %v want %v", uri, got, want)
		}
	}
}

func TestResourceRequestsAreCancelledWhenForeign(t *testing.T) {
	policy, err := newEditorPolicy(testTarget)
	if err != nil {
		t.Fatal(err)
	}
	verdict, reason := policy.explain(navEvent{Kind: navResource, URI: "http://127.0.0.1:4200/hit"})
	if !verdict.Cancel || reason != "foreign_origin" {
		t.Fatalf("%+v %q", verdict, reason)
	}
	verdict, _ = policy.explain(navEvent{Kind: navResource, URI: "http://127.0.0.1:4100/app/editor/local/"})
	if verdict.Cancel {
		t.Fatal("blocked the editor origin")
	}
}
