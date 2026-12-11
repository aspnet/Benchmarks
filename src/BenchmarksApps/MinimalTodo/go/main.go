// Command minimaltodo serves a fixed, read-only list of todos over HTTP.
package main

import (
	"context"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"regexp"
	"strconv"
	"syscall"
	"time"
)

const shutdownTimeout = 8 * time.Second

var portPattern = regexp.MustCompile(`^[0-9]+$`)

func main() {
	log.SetOutput(os.Stderr)
	os.Exit(runMain(os.Getenv, os.Stdout))
}

// runMain wires OS signals to run and converts the result to an exit code.
func runMain(getenv func(string) string, stdout io.Writer) int {
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	if err := run(ctx, getenv, stdout, nil); err != nil {
		log.Printf("error: %v", err)
		return 1
	}
	return 0
}

// parsePort validates PORT, defaulting to 8080.
func parsePort(value string) (int, error) {
	if value == "" {
		return 8080, nil
	}
	if !portPattern.MatchString(value) {
		return 0, fmt.Errorf("invalid PORT %q: must be a decimal integer from 1 through 65535", value)
	}
	port, err := strconv.Atoi(value)
	if err != nil || port < 1 || port > 65535 {
		return 0, fmt.Errorf("invalid PORT %q: must be a decimal integer from 1 through 65535", value)
	}
	return port, nil
}

// run starts the server and blocks until ctx is cancelled, then shuts down
// gracefully. If ready is non-nil, the bound address is sent once listening.
func run(ctx context.Context, getenv func(string) string, stdout io.Writer, ready chan<- net.Addr) error {
	port, err := parsePort(getenv("PORT"))
	if err != nil {
		return err
	}

	ln, err := net.Listen("tcp", net.JoinHostPort("0.0.0.0", strconv.Itoa(port)))
	if err != nil {
		return fmt.Errorf("binding port %d: %w", port, err)
	}

	srv := &http.Server{
		Handler:           newHandler(),
		ReadHeaderTimeout: 10 * time.Second,
	}

	serveErr := make(chan error, 1)
	go func() { serveErr <- srv.Serve(ln) }()

	fmt.Fprintln(stdout, "Application started.")
	if ready != nil {
		ready <- ln.Addr()
	}

	select {
	case err := <-serveErr:
		return fmt.Errorf("server failed: %w", err)
	case <-ctx.Done():
	}

	log.Printf("shutdown requested; waiting up to %s for in-flight requests", shutdownTimeout)
	shutdownCtx, cancel := context.WithTimeout(context.Background(), shutdownTimeout)
	defer cancel()
	if err := srv.Shutdown(shutdownCtx); err != nil {
		_ = srv.Close()
		return fmt.Errorf("graceful shutdown did not complete, connections forcibly closed: %w", err)
	}
	if err := <-serveErr; err != nil && !errors.Is(err, http.ErrServerClosed) {
		return fmt.Errorf("server failed: %w", err)
	}
	log.Printf("shutdown complete")
	return nil
}
