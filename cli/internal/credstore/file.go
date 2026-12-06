package credstore

import (
	"encoding/json"
	"errors"
	"fmt"
	"os"
	"path/filepath"

	"github.com/ReelBolt/reelbolt/cli/internal/exitcode"
)

func unsafe(message string) error {
	return exitcode.New(exitcode.Refused, "credential_store_unsafe", message)
}

func (s *Store) readAll() (map[string]Record, error) {
	if err := s.checkDir(); err != nil {
		return nil, err
	}
	path := s.FilePath()
	info, err := os.Lstat(path)
	if errors.Is(err, os.ErrNotExist) {
		return map[string]Record{}, nil
	}
	if err != nil {
		return nil, exitcode.Wrap(exitcode.Unexpected, "credential_read", err)
	}
	if info.Mode()&os.ModeSymlink != 0 {
		return nil, unsafe(fmt.Sprintf("%s is a symbolic link; remove it and sign in again", path))
	}
	if !info.Mode().IsRegular() {
		return nil, unsafe(fmt.Sprintf("%s is not a regular file", path))
	}
	if err := checkFile(info); err != nil {
		return nil, unsafe(fmt.Sprintf("%s %s", path, err.Error()))
	}
	raw, err := os.ReadFile(path)
	if err != nil {
		return nil, exitcode.Wrap(exitcode.Unexpected, "credential_read", err)
	}
	records := map[string]Record{}
	if len(raw) == 0 {
		return records, nil
	}
	if err := json.Unmarshal(raw, &records); err != nil {
		return nil, exitcode.New(exitcode.Auth, "credential_corrupt", fmt.Sprintf("%s is not readable; remove it and run reelbolt auth login", path))
	}
	return records, nil
}

func (s *Store) checkDir() error {
	info, err := os.Lstat(s.dir)
	if errors.Is(err, os.ErrNotExist) {
		return nil
	}
	if err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "credential_read", err)
	}
	if info.Mode()&os.ModeSymlink != 0 {
		return unsafe(fmt.Sprintf("%s is a symbolic link", s.dir))
	}
	if !info.IsDir() {
		return unsafe(fmt.Sprintf("%s is not a directory", s.dir))
	}
	if err := checkDirectory(info); err != nil {
		return unsafe(fmt.Sprintf("%s %s", s.dir, err.Error()))
	}
	return nil
}

func (s *Store) loadFile(origin string) (Record, error) {
	records, err := s.readAll()
	if err != nil {
		return Record{}, err
	}
	record, ok := records[origin]
	if !ok {
		return Record{}, ErrNotFound
	}
	if err := validate(record, origin); err != nil {
		return Record{}, err
	}
	return record, nil
}

func (s *Store) saveFile(record Record) error {
	if err := os.MkdirAll(s.dir, 0o700); err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
	}
	records, err := s.readAll()
	if err != nil {
		return err
	}
	records[record.Server] = record
	return s.writeAll(records)
}

func (s *Store) removeFileRecord(origin string) error {
	records, err := s.readAll()
	if err != nil {
		return err
	}
	if _, ok := records[origin]; !ok {
		return nil
	}
	delete(records, origin)
	if len(records) == 0 {
		if err := os.Remove(s.FilePath()); err != nil && !errors.Is(err, os.ErrNotExist) {
			return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
		}
		return nil
	}
	return s.writeAll(records)
}

func (s *Store) writeAll(records map[string]Record) error {
	encoded, err := json.Marshal(records)
	if err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "credential_encode", err)
	}
	temp, err := os.CreateTemp(s.dir, ".credentials-*")
	if err != nil {
		return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
	}
	tempPath := temp.Name()
	cleanup := func() { _ = os.Remove(tempPath) }
	if err := restrictFile(temp, tempPath); err != nil {
		_ = temp.Close()
		cleanup()
		return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
	}
	if _, err := temp.Write(encoded); err != nil {
		_ = temp.Close()
		cleanup()
		return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
	}
	if err := temp.Sync(); err != nil {
		_ = temp.Close()
		cleanup()
		return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
	}
	if err := temp.Close(); err != nil {
		cleanup()
		return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
	}
	if err := os.Rename(tempPath, filepath.Join(s.dir, "credentials.json")); err != nil {
		cleanup()
		return exitcode.Wrap(exitcode.Unexpected, "credential_write", err)
	}
	return nil
}
