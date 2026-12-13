package capture

import (
	"net/http"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
)

func TestValidPhase(t *testing.T) {
	accepted := []string{"editor-loaded", "playing", "a", strings.Repeat("a", 32)}
	rejected := []string{"", "Playing", "a b", "x'; calc; '", "../x", `a\b`, "a/b", "p1", strings.Repeat("a", 33), "a\n"}
	for _, phase := range accepted {
		if !ValidPhase(phase) {
			t.Errorf("Given %q When validated Then it is accepted", phase)
		}
	}
	for _, phase := range rejected {
		if ValidPhase(phase) {
			t.Errorf("Given %q When validated Then it is rejected", phase)
		}
	}
}

func TestShotPathStaysInsideOutputDir(t *testing.T) {
	out := filepath.Join("work", "out")
	got, err := ShotPath(out, 3, "playing")
	if err != nil || got != filepath.Join(out, "shot-03-playing.png") {
		t.Fatalf("Given a valid label When building the path Then it is inside the dir: %q %v", got, err)
	}
	for _, label := range []string{"../escape", "a'b", "x;y"} {
		if _, err := ShotPath(out, 0, label); err == nil {
			t.Errorf("Given %q When building the path Then it is refused", label)
		}
	}
}

func TestScreenshotCommandPassesPathByEnvironment(t *testing.T) {
	target := "C:\\out dir\\it's.png"
	cmd, err := ScreenshotCommand("snap --to \"$PROBE_SHOT_OUT\"", target)
	if err != nil {
		t.Fatal(err)
	}
	for _, arg := range cmd.Args {
		if strings.Contains(arg, target) {
			t.Fatalf("Given a custom command When built Then the path is not in the arguments: %q", arg)
		}
	}
	found := false
	for _, entry := range cmd.Env {
		if entry == ShotPathEnv+"="+target {
			found = true
		}
	}
	if !found {
		t.Fatal("Given a custom command When built Then the path is in the environment")
	}
}

func TestReceiverRequiresTokenAndValidPhase(t *testing.T) {
	results := make(chan map[string]any, 1)
	phases := make(chan string, 4)
	server := httptest.NewServer(NewReceiverHandler("secret", results, phases, NewReport()))
	defer server.Close()
	post := func(path, body string) int {
		response, err := http.Post(server.URL+path, "text/plain", strings.NewReader(body))
		if err != nil {
			t.Fatal(err)
		}
		_ = response.Body.Close()
		return response.StatusCode
	}
	if code := post("/phase", `{"phase":"playing"}`); code != http.StatusForbidden {
		t.Errorf("Given no token When posting Then 403, got %d", code)
	}
	if code := post("/phase?t=wrong", `{"phase":"playing"}`); code != http.StatusForbidden {
		t.Errorf("Given a wrong token When posting Then 403, got %d", code)
	}
	if code := post("/phase?t=secret", `{"phase":"x'; calc; '"}`); code != http.StatusBadRequest {
		t.Errorf("Given a hostile phase When posting Then 400, got %d", code)
	}
	if code := post("/phase?t=secret", `{"phase":"playing"}`); code != http.StatusOK {
		t.Errorf("Given a valid phase and token When posting Then 200, got %d", code)
	}
	if got := <-phases; got != "playing" {
		t.Errorf("Then only the valid phase is queued, got %q", got)
	}
	if len(phases) != 0 {
		t.Error("Then nothing else is queued")
	}
	if code := post("/result?t=secret", `{"capabilities":{}}`); code != http.StatusOK {
		t.Errorf("Given a result with the token Then 200, got %d", code)
	}
}

func TestNewTokenIsRandom(t *testing.T) {
	first, err := NewToken()
	second, _ := NewToken()
	if err != nil || len(first) < 32 || first == second {
		t.Fatalf("Given two tokens Then they are long and differ: %q %q %v", first, second, err)
	}
}
