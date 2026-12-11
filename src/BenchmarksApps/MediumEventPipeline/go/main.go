package main

import (
	"context"
	"encoding/json"
	"errors"
	"flag"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"os/signal"
	"sync"
	"syscall"
	"time"
)

func respond(w http.ResponseWriter, status int, body any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	if body != nil {
		_ = json.NewEncoder(w).Encode(body)
	}
}

type bodyDeadlineError struct {
	err error
}

func (e bodyDeadlineError) Error() string { return "request body deadline: " + e.err.Error() }
func (e bodyDeadlineError) Unwrap() error { return e.err }

func (p *pipeline) readBody(w http.ResponseWriter, r *http.Request, timeout time.Duration) ([]byte, error) {
	controller := http.NewResponseController(w)
	if err := controller.SetReadDeadline(time.Now().Add(timeout)); err != nil {
		return nil, bodyDeadlineError{err}
	}
	p.mu.Lock()
	p.expiredLocked()
	if p.draining {
		if err := controller.SetReadDeadline(time.Now()); err != nil {
			p.intakeInterruptErr = errors.Join(p.intakeInterruptErr, fmt.Errorf("interrupt request body: %w", err))
		}
	} else {
		p.intakeReads[controller] = struct{}{}
	}
	p.mu.Unlock()
	data, readErr := io.ReadAll(io.LimitReader(r.Body, maxBody+1))
	p.mu.Lock()
	delete(p.intakeReads, controller)
	resetErr := controller.SetReadDeadline(time.Time{})
	p.mu.Unlock()
	if err := resetErr; err != nil {
		return data, errors.Join(readErr, bodyDeadlineError{err})
	}
	return data, readErr
}

func rejectUnread(w http.ResponseWriter, status int) {
	// HTTP/1.1 net/http normally drains unread request bytes before responding.
	// Rejected unfinished bodies must not delay the capacity response. Only
	// this rejected connection closes; normal accepted traffic stays reusable.
	_ = http.NewResponseController(w).EnableFullDuplex()
	w.Header().Set("Connection", "close")
	w.Header().Set("Content-Length", "0")
	respond(w, status, nil)
	_ = http.NewResponseController(w).Flush()
}

func (p *pipeline) events(w http.ResponseWriter, r *http.Request) {
	p.mu.Lock()
	p.expiredLocked()
	p.s.Received++
	if p.draining {
		p.s.DrainRejected++
		p.notifyLocked()
		p.mu.Unlock()
		rejectUnread(w, http.StatusServiceUnavailable)
		return
	}
	if p.s.ActiveIntake == int64(p.cfg.intake) {
		p.s.CapacityRejectedIntake++
		p.notifyLocked()
		p.mu.Unlock()
		w.Header().Set("Retry-After", "1")
		rejectUnread(w, http.StatusTooManyRequests)
		return
	}
	p.s.ActiveIntake++
	bodyTimeout := p.cfg.bodyReadTimeout
	p.notifyLocked()
	p.mu.Unlock()

	var data []byte
	var err error
	tooLarge := r.ContentLength > maxBody
	if !tooLarge {
		data, err = p.readBody(w, r, bodyTimeout)
		tooLarge = len(data) > maxBody
	}
	var e event
	if err == nil && !tooLarge {
		e, err = decodeEvent(data, p.lookup)
	}
	p.mu.Lock()
	p.expiredLocked()
	p.s.ActiveIntake--
	status := http.StatusAccepted
	var response any
	var deadlineErr bodyDeadlineError
	var networkErr net.Error
	switch {
	case p.draining:
		p.s.DrainRejected++
		status = http.StatusServiceUnavailable
	case tooLarge:
		p.s.PayloadTooLarge++
		status = http.StatusRequestEntityTooLarge
	case errors.As(err, &deadlineErr):
		fmt.Fprintln(os.Stderr, deadlineErr)
		status = http.StatusInternalServerError
	case errors.As(err, &networkErr) && networkErr.Timeout():
		p.s.Invalid++
		status = http.StatusRequestTimeout
	case err != nil:
		p.s.Invalid++
		status = http.StatusBadRequest
		response = map[string]string{"error": "invalid event: " + err.Error()}
	case p.queueCount == len(p.queue):
		p.s.CapacityRejectedQueue++
		status = http.StatusTooManyRequests
	default:
		p.queue[(p.queueHead+p.queueCount)%len(p.queue)] = queuedEvent{e, time.Now()}
		p.queueCount++
		p.s.AdmittedToQueue++
		p.s.Queued++
		response = map[string]string{"eventId": e.EventID}
	}
	p.notifyLocked()
	p.mu.Unlock()
	if status == http.StatusTooManyRequests {
		w.Header().Set("Retry-After", "1")
	}
	if tooLarge || status == http.StatusServiceUnavailable ||
		status == http.StatusRequestTimeout || status == http.StatusInternalServerError {
		rejectUnread(w, status)
		return
	}
	respond(w, status, response)
}

func (p *pipeline) handler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("/events", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodPost {
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		p.events(w, r)
	})
	mux.HandleFunc("/stats", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		respond(w, http.StatusOK, p.snapshot())
	})
	mux.HandleFunc("/healthz", func(w http.ResponseWriter, r *http.Request) {
		if r.Method != http.MethodGet {
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		p.mu.Lock()
		p.expiredLocked()
		ready := p.healthy
		p.mu.Unlock()
		if ready {
			w.WriteHeader(http.StatusOK)
		} else {
			w.WriteHeader(http.StatusServiceUnavailable)
		}
	})
	return mux
}

func run() int {
	listen := flag.String("listen", ":8080", "HTTP listener address")
	sink := flag.String("sink", "", "external sink base URL; /batches is appended")
	runID := flag.String("run-id", "", "required operator-supplied opaque ASCII run identifier")
	profileName := flag.String("profile", "production", "production or fixture")
	flag.Parse()
	cfg, err := selectProfile(*profileName)
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		return 1
	}
	listener, err := net.Listen("tcp", *listen)
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		return 1
	}
	p, err := newPipeline(cfg, *sink, *runID, nil)
	if err != nil {
		listener.Close()
		fmt.Fprintln(os.Stderr, err)
		return 1
	}
	var connections sync.WaitGroup
	server := &http.Server{Handler: p.handler(), ConnState: func(_ net.Conn, state http.ConnState) {
		switch state {
		case http.StateNew:
			connections.Add(1)
		case http.StateClosed, http.StateHijacked:
			connections.Done()
		}
	}}
	signals := make(chan os.Signal, 1)
	signal.Notify(signals, os.Interrupt, syscall.SIGTERM)
	defer signal.Stop(signals)
	p.mu.Lock()
	p.healthy = true
	p.mu.Unlock()
	serveErrors := make(chan error, 1)
	go func() { serveErrors <- server.Serve(listener) }()
	fmt.Fprintf(os.Stderr, "listening=%s profile=%s\n", listener.Addr(), *profileName)
	unexpected := false
	select {
	case <-signals:
	case err := <-serveErrors:
		fmt.Fprintln(os.Stderr, "listener stopped:", err)
		unexpected = true
	}
	ctx, cancel := context.WithTimeout(context.Background(), cfg.drain)
	defer cancel()
	p.drain(ctx)
	if err := server.Shutdown(ctx); err != nil {
		_ = server.Close()
	}
	if !unexpected {
		<-serveErrors
	}
	connections.Wait()
	final := p.snapshot()
	_ = json.NewEncoder(os.Stdout).Encode(final)
	p.mu.Lock()
	intakeInterruptErr := p.intakeInterruptErr
	p.mu.Unlock()
	if intakeInterruptErr != nil {
		fmt.Fprintln(os.Stderr, intakeInterruptErr)
		return 1
	}
	if final.DrainDropped > 0 {
		fmt.Fprintln(os.Stderr, "incomplete drain: events were dropped")
		return 2
	}
	if unexpected {
		return 1
	}
	fmt.Fprintln(os.Stderr, "clean drain")
	return 0
}

func main() { os.Exit(run()) }
