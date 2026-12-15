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
	"strconv"
	"syscall"
	"time"
)

const shutdownTimeout = 9 * time.Second

func main() {
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	os.Exit(run(ctx, os.LookupEnv, os.Stdout, os.Stderr, nil))
}

// run starts the service and blocks until ctx is cancelled (graceful
// shutdown) or the server fails. It returns the process exit code. If
// started is non-nil it receives the bound address once the service is ready.
func run(ctx context.Context, lookup func(string) (string, bool), stdout, stderr io.Writer, started chan<- string) int {
	logger := log.New(stderr, "", log.LstdFlags|log.LUTC)

	cfg, err := LoadConfig(lookup)
	if err != nil {
		logger.Printf("error: invalid configuration: %v", err)
		return 1
	}
	logger.Printf("starting: port=%d catalogSize=%d cartCapacity=%d orderCapacity=%d paymentURL=%s",
		cfg.Port, cfg.CatalogSize, cfg.CartCapacity, cfg.OrderCapacity, cfg.AuthorizeURL)

	app := NewApp(cfg, logger)

	ln, err := net.Listen("tcp", net.JoinHostPort("0.0.0.0", strconv.Itoa(cfg.Port)))
	if err != nil {
		logger.Printf("error: cannot bind port %d: %v", cfg.Port, err)
		return 1
	}
	srv := &http.Server{
		Handler:           app,
		ReadHeaderTimeout: 10 * time.Second,
		IdleTimeout:       120 * time.Second,
		ErrorLog:          logger,
	}

	serveErr := make(chan error, 1)
	app.ready.Store(true)
	go func() { serveErr <- srv.Serve(ln) }()
	fmt.Fprintln(stdout, "Application started.")
	if started != nil {
		started <- ln.Addr().String()
	}

	select {
	case err := <-serveErr:
		logger.Printf("error: server stopped unexpectedly: %v", err)
		return 1
	case <-ctx.Done():
	}

	logger.Printf("shutting down")
	app.ready.Store(false)
	shutdownCtx, cancel := context.WithTimeout(context.Background(), shutdownTimeout)
	defer cancel()
	if err := srv.Shutdown(shutdownCtx); err != nil {
		logger.Printf("error: graceful shutdown incomplete: %v", err)
		srv.Close()
		return 1
	}
	if err := <-serveErr; err != nil && !errors.Is(err, http.ErrServerClosed) {
		logger.Printf("error: server: %v", err)
		return 1
	}
	logger.Printf("shutdown complete")
	return 0
}
