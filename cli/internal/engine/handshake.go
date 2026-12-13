package engine

import (
	"encoding/json"
	"errors"
	"io"
	"net"
	"os"
	"path/filepath"
	"strconv"
	"time"

	"github.com/ReelBolt/reelbolt/cli/internal/config"
	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

var ErrNoHandshake = errors.New("no engine handshake file")

type Handshake struct {
	URL   string `json:"url"`
	Token string `json:"token"`
	PID   int    `json:"pid"`
}

func StateDir(root string) string {
	return filepath.Join(root, ".reelbolt")
}

func HandshakePath(root string) string {
	return filepath.Join(StateDir(root), "engine.json")
}

func LogPath(root string) string {
	return filepath.Join(StateDir(root), "engine.log")
}

func ParseHandshake(data []byte) (Handshake, error) {
	var handshake Handshake
	if err := json.Unmarshal(data, &handshake); err != nil {
		return Handshake{}, exitcode.New(exitcode.Unavailable, "ENGINE_HANDSHAKE_INVALID", "the engine handshake is not valid JSON")
	}
	if err := handshake.Validate(); err != nil {
		return Handshake{}, err
	}
	return handshake, nil
}

func (h Handshake) Validate() error {
	if h.Token == "" {
		return exitcode.New(exitcode.Unavailable, "ENGINE_HANDSHAKE_INVALID", "the engine handshake carries no token")
	}
	parsed, err := config.ParseServer(h.URL)
	if err != nil || !isLoopbackHost(parsed.Hostname()) {
		return exitcode.New(exitcode.Unavailable, "ENGINE_HANDSHAKE_INVALID", "the engine handshake url must be a loopback address")
	}
	return nil
}

func isLoopbackHost(host string) bool {
	ip := net.ParseIP(host)
	return ip != nil && ip.IsLoopback()
}

func insecure(message string) error {
	return exitcode.New(exitcode.Unavailable, "ENGINE_HANDSHAKE_INSECURE", message)
}

func Read(root string) (Handshake, error) {
	dirInfo, err := os.Lstat(StateDir(root))
	if os.IsNotExist(err) {
		return Handshake{}, ErrNoHandshake
	}
	if err != nil {
		return Handshake{}, exitcode.Wrap(exitcode.Unavailable, "ENGINE_HANDSHAKE_INVALID", err)
	}
	if err := checkStateDirInfo(StateDir(root), dirInfo); err != nil {
		return Handshake{}, err
	}
	path := HandshakePath(root)
	linkInfo, err := os.Lstat(path)
	if os.IsNotExist(err) {
		return Handshake{}, ErrNoHandshake
	}
	if err != nil {
		return Handshake{}, exitcode.Wrap(exitcode.Unavailable, "ENGINE_HANDSHAKE_INVALID", err)
	}
	if err := checkPrivateFile(path, linkInfo); err != nil {
		return Handshake{}, insecure(err.Error())
	}
	file, err := os.OpenFile(path, os.O_RDONLY|noFollow, 0)
	if err != nil {
		return Handshake{}, insecure("the engine handshake file cannot be opened safely: " + path)
	}
	defer file.Close()
	openInfo, err := file.Stat()
	if err != nil || !os.SameFile(linkInfo, openInfo) {
		return Handshake{}, insecure("the engine handshake file changed while it was read: " + path)
	}
	if err := checkPrivateFile(path, openInfo); err != nil {
		return Handshake{}, insecure(err.Error())
	}
	data, err := io.ReadAll(io.LimitReader(file, 64<<10))
	if err != nil {
		return Handshake{}, exitcode.Wrap(exitcode.Unavailable, "ENGINE_HANDSHAKE_INVALID", err)
	}
	return ParseHandshake(data)
}

func Alive(handshake Handshake) bool {
	if handshake.PID > 0 && !processAlive(handshake.PID) {
		return false
	}
	parsed, err := config.ParseServer(handshake.URL)
	if err != nil {
		return false
	}
	port := parsed.Port()
	if port == "" {
		port = map[string]string{"http": "80", "https": "443"}[parsed.Scheme]
	}
	conn, err := net.DialTimeout("tcp", net.JoinHostPort(parsed.Hostname(), port), 500*time.Millisecond)
	if err != nil {
		return false
	}
	conn.Close()
	return true
}

func Running(root string) (Handshake, bool, error) {
	handshake, err := Read(root)
	if errors.Is(err, ErrNoHandshake) {
		return Handshake{}, false, nil
	}
	if err != nil {
		return Handshake{}, false, err
	}
	if !Alive(handshake) {
		return handshake, false, nil
	}
	return handshake, true, nil
}

func (h Handshake) PIDString() string {
	return strconv.Itoa(h.PID)
}
