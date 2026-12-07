package main

import (
	"os"

	"github.com/ReelBolt/reelbolt/cli/internal/cmd"
)

func main() {
	os.Exit(cmd.Execute(os.Args[1:], cmd.Env{Stdout: os.Stdout, Stderr: os.Stderr, Getenv: os.Getenv}))
}
