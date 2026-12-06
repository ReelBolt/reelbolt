//go:build windows

package cmd

import (
	"bufio"
	"os"
	"os/signal"

	"golang.org/x/sys/windows"
)

func readSecretLine(input *os.File) (string, error) {
	handle := windows.Handle(input.Fd())
	var mode uint32
	if err := windows.GetConsoleMode(handle, &mode); err != nil {
		return "", err
	}
	if err := windows.SetConsoleMode(handle, mode&^windows.ENABLE_ECHO_INPUT); err != nil {
		return "", err
	}
	interrupted := make(chan os.Signal, 1)
	signal.Notify(interrupted, os.Interrupt)
	finished := make(chan struct{})
	defer func() {
		signal.Stop(interrupted)
		close(finished)
		_ = windows.SetConsoleMode(handle, mode)
	}()
	go func() {
		select {
		case <-interrupted:
			_ = windows.SetConsoleMode(handle, mode)
			os.Exit(130)
		case <-finished:
		}
	}()
	line, err := bufio.NewReader(input).ReadString('\n')
	if err != nil && line == "" {
		return "", err
	}
	return line, nil
}
