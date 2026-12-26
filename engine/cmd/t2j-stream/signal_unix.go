//go:build !windows

package main

import (
	"os/signal"
	"syscall"
)

// ignoreSIGPIPE keeps a write to a closed stdout or stderr (the plugin went away) from killing the
// process; the write returns EPIPE instead.
func ignoreSIGPIPE() { signal.Ignore(syscall.SIGPIPE) }
