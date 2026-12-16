// Payment stub for large-order-workflow-v1 (shared harness, not generated).
//
// POST /authorize applies the contract rule (spec section 6) after a fixed
// delay; GET /stats returns cumulative call counts. Standard library only.
package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"sync/atomic"
	"syscall"
	"time"
)

type authorizeRequest struct {
	OrderID     *int64 `json:"orderId"`
	CustomerID  *int64 `json:"customerId"`
	AmountCents *int64 `json:"amountCents"`
}

type authorizeResponse struct {
	OrderID         int64   `json:"orderId"`
	Approved        bool    `json:"approved"`
	AuthorizationID *string `json:"authorizationId"`
}

type counters struct {
	calls, approved, declined, rejected atomic.Int64
}

func envInt(name string, def, min, max int) (int, error) {
	v, ok := os.LookupEnv(name)
	if !ok || v == "" {
		return def, nil
	}
	n, err := strconv.Atoi(v)
	if err != nil || n < min || n > max {
		return 0, fmt.Errorf("%s must be an integer in %d..%d", name, min, max)
	}
	return n, nil
}

// Decide applies the spec section 6 rule unless mode overrides it.
func decide(mode string, customerID, amountCents int64) bool {
	if mode == "approve_all" {
		return true
	}
	return !(customerID%20 == 19 || amountCents > 2_000_000)
}

func main() {
	port, err := envInt("PORT", 9090, 1, 65535)
	if err != nil {
		log.Fatal(err)
	}
	delayMs, err := envInt("DELAY_MS", 5, 0, 60_000)
	if err != nil {
		log.Fatal(err)
	}
	mode := os.Getenv("STUB_MODE")
	if mode == "" {
		mode = "rule"
	}
	if mode != "rule" && mode != "approve_all" {
		log.Fatalf("STUB_MODE must be rule or approve_all")
	}
	delay := time.Duration(delayMs) * time.Millisecond
	var c counters

	mux := http.NewServeMux()
	mux.HandleFunc("/authorize", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		c.calls.Add(1)
		var req authorizeRequest
		dec := json.NewDecoder(io.LimitReader(r.Body, 4096))
		if err := dec.Decode(&req); err != nil || req.OrderID == nil || req.CustomerID == nil || req.AmountCents == nil {
			c.rejected.Add(1)
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		if delay > 0 {
			time.Sleep(delay)
		}
		resp := authorizeResponse{OrderID: *req.OrderID}
		if decide(mode, *req.CustomerID, *req.AmountCents) {
			id := "auth-" + strconv.FormatInt(*req.OrderID, 10)
			resp.Approved, resp.AuthorizationID = true, &id
			c.approved.Add(1)
		} else {
			c.declined.Add(1)
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(resp)
	})
	mux.HandleFunc("/stats", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		_ = json.NewEncoder(w).Encode(map[string]any{
			"calls": c.calls.Load(), "approved": c.approved.Load(),
			"declined": c.declined.Load(), "rejected": c.rejected.Load(),
			"delayMs": delayMs, "mode": mode,
		})
	})

	ln, err := net.Listen("tcp", fmt.Sprintf(":%d", port))
	if err != nil {
		log.Fatal(err)
	}
	srv := &http.Server{Handler: mux, ReadHeaderTimeout: 10 * time.Second, IdleTimeout: 120 * time.Second}
	done := make(chan error, 1)
	go func() { done <- srv.Serve(ln) }()
	fmt.Printf("Payment stub started. port=%d delayMs=%d mode=%s\n", port, delayMs, mode)

	sig := make(chan os.Signal, 1)
	signal.Notify(sig, syscall.SIGTERM, os.Interrupt)
	select {
	case <-sig:
		ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
		defer cancel()
		_ = srv.Shutdown(ctx)
	case err := <-done:
		if !errors.Is(err, http.ErrServerClosed) {
			log.Fatal(err)
		}
	}
}
