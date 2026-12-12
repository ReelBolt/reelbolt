package capture

import (
	"crypto/rand"
	"crypto/subtle"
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

func NewReceiverHandler(token string, results chan<- map[string]any, phases chan<- string) http.Handler {
	mux := http.NewServeMux()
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
