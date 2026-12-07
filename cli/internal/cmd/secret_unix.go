//go:build !windows

package cmd

import (
	"bufio"
	"os"
	"os/exec"
	"os/signal"
	"syscall"
)

func readSecretLine(input *os.File) (string, error) {
	disable := exec.Command("stty", "-echo")
	disable.Stdin = input
	if err := disable.Run(); err != nil {
		return "", err
	}
	restore := func() {
		command := exec.Command("stty", "echo")
		command.Stdin = input
		_ = command.Run()
	}
	interrupted := make(chan os.Signal, 1)
	signal.Notify(interrupted, os.Interrupt, syscall.SIGTERM)
	finished := make(chan struct{})
	defer func() {
		signal.Stop(interrupted)
		close(finished)
		restore()
	}()
	go func() {
		select {
		case <-interrupted:
			restore()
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
