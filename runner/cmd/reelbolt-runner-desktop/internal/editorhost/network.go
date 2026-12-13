package editorhost

import (
	"net/url"
	"strings"

	"github.com/ReelBolt/reelbolt/runner/internal/ui"
)

const blackholeProxy = "http://127.0.0.1:1"

func browserArguments(origin string) (string, error) {
	u, err := url.Parse(origin)
	if err != nil || u.Host == "" {
		return "", errBadOrigin
	}
	disabledFeatures := []string{
		"NetworkPrediction", "PrefetchProxy", "SpeculationRulesPrefetch", "NoStatePrefetch",
		"OptimizationHints", "Translate", "WebRtcHideLocalIpsWithMdns", "WebRtcUseGpuMemoryBufferVideoFrames",
	}
	return strings.Join([]string{
		"--proxy-server=" + blackholeProxy,
		"--proxy-bypass-list=<-loopback>;" + u.Host,
		"--disable-features=" + strings.Join(disabledFeatures, ","),
		"--no-pings",
		"--force-webrtc-ip-handling-policy=disable_non_proxied_udp",
		"--webrtc-ip-handling-policy=disable_non_proxied_udp",
		"--enforce-webrtc-ip-permission-check",
		"--dns-prefetch-disable",
	}, " "), nil
}

func resourceAllowed(origin, uri string) bool {
	u, err := url.Parse(uri)
	if err != nil {
		return false
	}
	switch strings.ToLower(u.Scheme) {
	case "data":
		return true
	case "blob":
		return ui.NavigationAllowed(origin, u.Opaque)
	case "ws":
		return ui.NavigationAllowed(origin, "http:"+strings.TrimPrefix(uri, u.Scheme+":"))
	case "wss":
		return ui.NavigationAllowed(origin, "https:"+strings.TrimPrefix(uri, u.Scheme+":"))
	}
	return ui.NavigationAllowed(origin, uri)
}

func downloadAllowed(origin, uri string) bool {
	u, err := url.Parse(uri)
	if err != nil {
		return false
	}
	if strings.EqualFold(u.Scheme, "blob") {
		return ui.NavigationAllowed(origin, u.Opaque)
	}
	return ui.NavigationAllowed(origin, uri)
}
