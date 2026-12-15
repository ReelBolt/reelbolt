package config

import (
	"fmt"
	"net"
	"net/url"
	"strconv"
	"strings"
	"unicode"
)

const (
	DefaultTranscriptionModel = "whisper-1"
	maxTranscriptionFieldLen  = 300
	maxTranscriptionModelLen  = 128
)

type Transcription struct {
	Endpoint string `json:"endpoint,omitempty"`
	Model    string `json:"model,omitempty"`
}

func (t Transcription) ModelOr() string {
	if m := strings.TrimSpace(t.Model); m != "" {
		return m
	}
	return DefaultTranscriptionModel
}

func ParseTranscriptionEndpoint(raw string) (*url.URL, error) {
	raw = strings.TrimSpace(raw)
	if len(raw) > maxTranscriptionFieldLen {
		return nil, fmt.Errorf("endpoint is longer than %d bytes", maxTranscriptionFieldLen)
	}
	u, err := url.Parse(raw)
	if err != nil {
		return nil, fmt.Errorf("endpoint is not a valid URL: %w", err)
	}
	if u.Scheme != "http" && u.Scheme != "https" {
		return nil, fmt.Errorf("endpoint must start with http:// or https://")
	}
	if u.Hostname() == "" {
		return nil, fmt.Errorf("endpoint needs a host")
	}
	if u.User != nil {
		return nil, fmt.Errorf("endpoint must not contain credentials")
	}
	if u.RawQuery != "" || u.Fragment != "" {
		return nil, fmt.Errorf("endpoint must not contain a query or fragment")
	}
	host := u.Hostname()
	ip := net.ParseIP(host)
	if u.Scheme == "http" && !isLocalHTTPHost(host, ip) {
		return nil, fmt.Errorf("endpoint must use https unless it is on this machine")
	}
	if ip != nil && strings.Contains(host, ":") && ip.To4() != nil {
		return nil, fmt.Errorf("endpoint must not be an IPv4-mapped IPv6 address")
	}
	if IsInternalIP(ip) {
		return nil, fmt.Errorf("endpoint must not be a private or link-local address")
	}
	if port := u.Port(); port != "" {
		n, err := strconv.Atoi(port)
		if err != nil || n < 1 || n > 65535 {
			return nil, fmt.Errorf("endpoint port is not valid")
		}
	}
	return u, nil
}

func IsInternalIP(ip net.IP) bool {
	if ip == nil {
		return false
	}
	if ip.IsLoopback() {
		return false
	}
	if embedded := embeddedIPv4(ip); embedded != nil {
		return embedded.IsLoopback() || isInternalV4(embedded)
	}
	if v4 := ip.To4(); v4 != nil {
		return isInternalV4(v4)
	}
	return ip.IsUnspecified() || ip.IsLinkLocalUnicast() || (ip[0] == 0xfe && ip[1]&0xc0 == 0xc0) || ip[0]&0xfe == 0xfc
}

func embeddedIPv4(ip net.IP) net.IP {
	if ip.To4() != nil {
		return nil
	}
	b := ip.To16()
	if b == nil {
		return nil
	}
	zero := func(from, to int) bool {
		for _, x := range b[from:to] {
			if x != 0 {
				return false
			}
		}
		return true
	}
	switch {
	case b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && zero(4, 12):
		return net.IPv4(b[12], b[13], b[14], b[15])
	case zero(0, 12) && !zero(12, 16) && !(zero(12, 15) && b[15] == 1):
		return net.IPv4(b[12], b[13], b[14], b[15])
	case b[0] == 0x20 && b[1] == 0x02:
		return net.IPv4(b[2], b[3], b[4], b[5])
	}
	return nil
}

func isInternalV4(v4 net.IP) bool {
	v4 = v4.To4()
	return v4[0] == 0 || v4[0] == 10 || v4[0] == 127 ||
		(v4[0] == 100 && v4[1] >= 64 && v4[1] <= 127) ||
		(v4[0] == 169 && v4[1] == 254) ||
		(v4[0] == 172 && v4[1] >= 16 && v4[1] <= 31) ||
		(v4[0] == 192 && v4[1] == 168)
}

func isLocalHTTPHost(host string, ip net.IP) bool {
	if strings.EqualFold(host, "localhost") {
		return true
	}
	return ip != nil && ip.IsLoopback()
}

func EndpointHost(endpoint string) string {
	u, err := url.Parse(strings.TrimSpace(endpoint))
	if err != nil {
		return ""
	}
	return strings.ToLower(u.Host)
}

func (t Transcription) Validate() error {
	if strings.TrimSpace(t.Endpoint) != "" {
		if _, err := ParseTranscriptionEndpoint(t.Endpoint); err != nil {
			return err
		}
	}
	if len(t.Model) > maxTranscriptionModelLen {
		return fmt.Errorf("model is longer than %d characters", maxTranscriptionModelLen)
	}
	for _, r := range t.Model {
		if unicode.IsControl(r) {
			return fmt.Errorf("model must not contain control characters")
		}
	}
	return nil
}

func (c *Config) SetTranscription(t Transcription) error {
	t.Endpoint = strings.TrimRight(strings.TrimSpace(t.Endpoint), "/")
	t.Model = strings.TrimSpace(t.Model)
	if err := t.Validate(); err != nil {
		return fmt.Errorf("transcription: %w", err)
	}
	c.Transcription = t
	return nil
}
