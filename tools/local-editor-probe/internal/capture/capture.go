package capture

import (
	"crypto/rand"
	"crypto/subtle"
	_ "embed"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"os"
	"os/exec"
	"path/filepath"
	"regexp"
	"runtime"
)

const ShotPathEnv = "PROBE_SHOT_OUT"

var phasePattern = regexp.MustCompile(`^[a-z-]{1,32}$`)

func ValidPhase(phase string) bool {
	return phasePattern.MatchString(phase)
}

func ShotPath(outDir string, index int, label string) (string, error) {
	if !ValidPhase(label) {
		return "", fmt.Errorf("invalid screenshot label %q", label)
	}
	return filepath.Join(outDir, fmt.Sprintf("shot-%02d-%s.png", index, label)), nil
}

func ScreenshotCommand(custom, out string) (*exec.Cmd, error) {
	if custom != "" {
		var cmd *exec.Cmd
		if runtime.GOOS == "windows" {
			cmd = exec.Command("cmd", "/C", custom)
		} else {
			cmd = exec.Command("sh", "-c", custom)
		}
		cmd.Env = append(os.Environ(), ShotPathEnv+"="+out)
		return cmd, nil
	}
	switch runtime.GOOS {
	case "windows":
		script := "Add-Type -AssemblyName System.Windows.Forms,System.Drawing;" +
			"$b=[System.Windows.Forms.SystemInformation]::VirtualScreen;" +
			"$bmp=New-Object System.Drawing.Bitmap $b.Width,$b.Height;" +
			"$g=[System.Drawing.Graphics]::FromImage($bmp);" +
			"$g.CopyFromScreen($b.Left,$b.Top,0,0,$bmp.Size);" +
			"$bmp.Save($env:" + ShotPathEnv + ",[System.Drawing.Imaging.ImageFormat]::Png)"
		cmd := exec.Command("powershell", "-NoProfile", "-Command", script)
		cmd.Env = append(os.Environ(), ShotPathEnv+"="+out)
		return cmd, nil
	case "linux":
		for _, candidate := range [][]string{{"grim", out}, {"gnome-screenshot", "-f", out}, {"scrot", "-o", out}, {"import", "-window", "root", out}} {
			if path, err := exec.LookPath(candidate[0]); err == nil {
				return exec.Command(path, candidate[1:]...), nil
			}
		}
	}
	return nil, errors.New("no screenshot tool found; pass -shot-cmd")
}

func NewToken() (string, error) {
	raw := make([]byte, 24)
	if _, err := rand.Read(raw); err != nil {
		return "", err
	}
	return hex.EncodeToString(raw), nil
}

func authorized(r *http.Request, token string) bool {
	given := r.URL.Query().Get("t")
	return subtle.ConstantTimeCompare([]byte(given), []byte(token)) == 1
}

//go:embed selftest.html
var selftestPage []byte

func NewReceiverHandler(token string, results chan<- map[string]any, phases chan<- string, report *Report) http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("/selftest", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet || !authorized(r, token) {
			http.Error(w, "forbidden", http.StatusForbidden)
			return
		}
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		_, _ = w.Write(selftestPage)
	})
	mux.HandleFunc("/capability", func(w http.ResponseWriter, r *http.Request) {
		var parsed struct {
			Name   string `json:"name"`
			Value  bool   `json:"value"`
			Detail string `json:"detail"`
		}
		if !readPost(w, r, token, &parsed) {
			return
		}
		report.SetCapability(parsed.Name, parsed.Value, parsed.Detail)
	})
	mux.HandleFunc("/error", func(w http.ResponseWriter, r *http.Request) {
		var parsed struct {
			Message string `json:"message"`
		}
		if !readPost(w, r, token, &parsed) {
			return
		}
		report.AddError(parsed.Message)
	})
	mux.HandleFunc("/result", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost || !authorized(r, token) {
			http.Error(w, "forbidden", http.StatusForbidden)
			return
		}
		body, _ := io.ReadAll(io.LimitReader(r.Body, 1<<20))
		var parsed map[string]any
		if err := json.Unmarshal(body, &parsed); err != nil {
			parsed = map[string]any{"error": "unparsable result: " + err.Error()}
		}
		select {
		case results <- parsed:
		default:
		}
	})
	mux.HandleFunc("/phase", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost || !authorized(r, token) {
			http.Error(w, "forbidden", http.StatusForbidden)
			return
		}
		body, _ := io.ReadAll(io.LimitReader(r.Body, 4096))
		var parsed struct {
			Phase string `json:"phase"`
		}
		if json.Unmarshal(body, &parsed) != nil || !ValidPhase(parsed.Phase) {
			http.Error(w, "invalid phase", http.StatusBadRequest)
			return
		}
		select {
		case phases <- parsed.Phase:
		default:
		}
	})
	return mux
}

func readPost(w http.ResponseWriter, r *http.Request, token string, into any) bool {
	if r.Method != http.MethodPost || !authorized(r, token) {
		http.Error(w, "forbidden", http.StatusForbidden)
		return false
	}
	if json.NewDecoder(io.LimitReader(r.Body, 4096)).Decode(into) != nil {
		http.Error(w, "invalid body", http.StatusBadRequest)
		return false
	}
	return true
}
