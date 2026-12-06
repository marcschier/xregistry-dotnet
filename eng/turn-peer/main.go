// Copyright (c) 2026 xregistry-dotnet contributors.
// SPDX-License-Identifier: MIT

// turn-peer runs a test command against an independent, loopback-only TURN server.
package main

import (
	"context"
	"crypto/rand"
	"encoding/hex"
	"errors"
	"fmt"
	"net"
	"os"
	"os/exec"
	"os/signal"

	"github.com/pion/turn/v4"
)

func main() {
	os.Exit(run(os.Args[1:]))
}

func run(args []string) int {
	if len(args) < 2 || args[0] != "--" {
		fmt.Fprintln(os.Stderr, "Usage: turn-peer -- <test command> [arguments]")
		return 2
	}

	const username, realm = "xregistry-fixture", "xregistry.test"
	var secret [16]byte
	if _, err := rand.Read(secret[:]); err != nil {
		fmt.Fprintln(os.Stderr, "Cannot generate the TURN fixture password:", err)
		return 1
	}
	password := hex.EncodeToString(secret[:])
	key := turn.GenerateAuthKey(username, realm, password)
	loopback := net.IPv4(127, 0, 0, 1)
	listener, err := net.ListenUDP("udp4", &net.UDPAddr{IP: loopback})
	if err != nil {
		fmt.Fprintln(os.Stderr, "Cannot bind the TURN fixture:", err)
		return 1
	}
	server, err := turn.NewServer(turn.ServerConfig{
		Realm: realm,
		AuthHandler: func(user, requestedRealm string, _ net.Addr) ([]byte, bool) {
			if user != username || requestedRealm != realm {
				return nil, false
			}
			return key, true
		},
		PacketConnConfigs: []turn.PacketConnConfig{{
			PacketConn: listener,
			RelayAddressGenerator: &turn.RelayAddressGeneratorStatic{
				RelayAddress: loopback,
				Address:      loopback.String(),
			},
			PermissionHandler: func(_ net.Addr, peer net.IP) bool { return peer.IsLoopback() },
		}},
	})
	if err != nil {
		listener.Close()
		fmt.Fprintln(os.Stderr, "Cannot start the TURN fixture:", err)
		return 1
	}
	defer server.Close()

	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt)
	defer stop()
	child := exec.CommandContext(ctx, args[1], args[2:]...)
	child.Stdin, child.Stdout, child.Stderr = os.Stdin, os.Stdout, os.Stderr
	child.Env = append(os.Environ(),
		fmt.Sprintf("XREGISTRY_TEST_TURN_PORT=%d", listener.LocalAddr().(*net.UDPAddr).Port),
		"XREGISTRY_TEST_TURN_PASSWORD="+password)
	if err := child.Run(); err != nil {
		var failure *exec.ExitError
		if errors.As(err, &failure) && failure.ExitCode() >= 0 {
			return failure.ExitCode()
		}
		fmt.Fprintln(os.Stderr, "TURN fixture command did not complete:", err)
		return 1
	}
	return 0
}
