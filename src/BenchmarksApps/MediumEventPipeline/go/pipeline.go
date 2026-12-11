package main

import (
	"bufio"
	"bytes"
	"context"
	"crypto/tls"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

type queuedEvent struct {
	event    event
	admitted time.Time
}

type recordItem struct {
	raw      json.RawMessage
	admitted time.Time
}

type batch struct {
	id       string
	body     []byte
	admitted []time.Time
}

type pipeline struct {
	mu                 sync.Mutex
	cfg                profile
	lookup             map[string]lookupEntry
	s                  stats
	queue              []queuedEvent
	queueHead          int
	queueCount         int
	ready              []*batch
	readyHead          int
	readyCount         int
	seen               map[string]struct{}
	fifo               []string
	fifoHead           int
	fifoCount          int
	changed            chan struct{}
	draining           bool
	drainStarted       time.Time
	drainRequested     atomic.Pointer[time.Time]
	forced             bool
	workersDone        bool
	healthy            bool
	done               chan struct{}
	drainSignal        chan struct{}
	intakeReads        map[*http.ResponseController]struct{}
	intakeInterruptErr error
	sendContext        context.Context
	cancelSends        context.CancelFunc
	client             *http.Client
	transport          *http.Transport
	sink               string
	run                string
	sequence           uint64
	envelope           int
}

func newPipeline(cfg profile, sink, run string, heldWorkers <-chan struct{}) (*pipeline, error) {
	u, err := url.Parse(sink)
	if err != nil || (u.Scheme != "http" && u.Scheme != "https") || u.Host == "" ||
		u.RawQuery != "" || u.Fragment != "" || u.User != nil {
		return nil, errors.New("sink must be an absolute HTTP(S) base URL without credentials, query or fragment")
	}
	if run == "" {
		return nil, errors.New("run identifier is required")
	}
	for _, c := range []byte(run) {
		if c > 127 {
			return nil, errors.New("run identifier must be ASCII")
		}
	}
	ctx, cancel := context.WithCancel(context.Background())
	tr := &http.Transport{
		MaxIdleConns: cfg.senders, MaxIdleConnsPerHost: cfg.senders,
		MaxConnsPerHost: cfg.senders, IdleConnTimeout: 90 * time.Second,
		ForceAttemptHTTP2: false,
		TLSNextProto:      make(map[string]func(string, *tls.Conn) http.RoundTripper),
	}
	p := &pipeline{
		cfg: cfg, lookup: fixedLookup(), s: newStats(),
		queue: make([]queuedEvent, cfg.queue), ready: make([]*batch, cfg.ready),
		seen: make(map[string]struct{}, cfg.dedup), fifo: make([]string, cfg.dedup),
		changed: make(chan struct{}), done: make(chan struct{}), drainSignal: make(chan struct{}),
		intakeReads: make(map[*http.ResponseController]struct{}, cfg.intake),
		sendContext: ctx, cancelSends: cancel, transport: tr,
		client: &http.Client{Transport: tr, Timeout: cfg.timeout,
			CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }},
		sink: strings.TrimRight(sink, "/") + "/batches", run: run,
	}
	// Enforce the real serialized-envelope budget at startup, not a new wire
	// restriction on opaque identifiers. Any valid input record must fit.
	p.envelope = len(p.encodeBatch("r"+run+"-b0000000001", nil))
	if p.envelope+maxBody+1024 > cfg.bytes {
		cancel()
		return nil, errors.New("run identifier leaves insufficient batch space for a valid record")
	}
	var workers sync.WaitGroup
	workers.Add(cfg.workers)
	for i := 0; i < cfg.workers; i++ {
		go func() {
			defer workers.Done()
			// This gate is only supplied by Go tests; main always passes nil.
			if heldWorkers != nil {
				select {
				case <-heldWorkers:
				case <-p.drainSignal:
				}
			}
			p.worker()
		}()
	}
	go func() {
		workers.Wait()
		p.mu.Lock()
		p.workersDone = true
		p.notifyLocked()
		p.mu.Unlock()
	}()
	var senders sync.WaitGroup
	senders.Add(cfg.senders)
	for i := 0; i < cfg.senders; i++ {
		go func() { defer senders.Done(); p.sender() }()
	}
	go func() {
		senders.Wait()
		workers.Wait()
		close(p.done)
	}()
	return p, nil
}

func (p *pipeline) notifyLocked() {
	close(p.changed)
	p.changed = make(chan struct{})
}

func (p *pipeline) snapshot() stats {
	p.mu.Lock()
	defer p.mu.Unlock()
	s := p.s
	s.LatencyHistogramMS = make(map[string]int64, len(p.s.LatencyHistogramMS))
	for key, value := range p.s.LatencyHistogramMS {
		s.LatencyHistogramMS[key] = value
	}
	return s
}

func (p *pipeline) reserveLocked(id string) bool {
	if _, exists := p.seen[id]; exists {
		return false
	}
	if p.fifoCount == len(p.fifo) {
		delete(p.seen, p.fifo[p.fifoHead])
	} else {
		p.fifoCount++
	}
	p.fifo[p.fifoHead] = id
	p.fifoHead = (p.fifoHead + 1) % len(p.fifo)
	p.seen[id] = struct{}{}
	return true
}

func (p *pipeline) encodeBatch(id string, records []recordItem) []byte {
	// A non-nil empty slice keeps the byte estimate identical to wire syntax.
	raw := make([]json.RawMessage, len(records))
	for i := range records {
		raw[i] = records[i].raw
	}
	body, _ := json.Marshal(struct {
		BatchID     string            `json:"batchId"`
		ProducedUTC string            `json:"producedUtc"`
		Records     []json.RawMessage `json:"records"`
	}{id, wallUTC(), raw})
	return body
}

func (p *pipeline) flush(records []recordItem) bool {
	p.mu.Lock()
	defer p.mu.Unlock()
	for !p.forced && p.readyCount == len(p.ready) {
		change := p.changed
		p.mu.Unlock()
		<-change
		p.mu.Lock()
	}
	if p.expiredLocked() {
		return false
	}
	p.sequence++
	id := fmt.Sprintf("r%s-b%010d", p.run, p.sequence)
	b := &batch{id: id, body: p.encodeBatch(id, records), admitted: make([]time.Time, len(records))}
	for i := range records {
		b.admitted[i] = records[i].admitted
	}
	p.ready[(p.readyHead+p.readyCount)%len(p.ready)] = b
	p.readyCount++
	p.s.InFlight -= int64(len(records))
	p.s.PendingBatch++
	p.s.PendingBatchEvents += int64(len(records))
	p.notifyLocked()
	return true
}

func (p *pipeline) worker() {
	records := make([]recordItem, 0, p.cfg.records)
	recordBytes := 0
	var first time.Time
	flush := func() bool {
		if len(records) == 0 {
			return true
		}
		if !p.flush(records) {
			return false
		}
		clear(records)
		records = records[:0]
		recordBytes = 0
		first = time.Time{}
		return true
	}
	for {
		p.mu.Lock()
		if p.expiredLocked() {
			p.mu.Unlock()
			return
		}
		if len(records) > 0 && (p.draining || time.Since(first) >= p.cfg.flush) {
			p.mu.Unlock()
			if !flush() {
				return
			}
			continue
		}
		if p.queueCount == 0 {
			if p.draining {
				p.mu.Unlock()
				flush()
				return
			}
			change := p.changed
			p.mu.Unlock()
			if len(records) == 0 {
				<-change
			} else {
				timer := time.NewTimer(time.Until(first.Add(p.cfg.flush)))
				select {
				case <-change:
				case <-timer.C:
				}
				timer.Stop()
			}
			continue
		}
		item := p.queue[p.queueHead]
		p.queue[p.queueHead] = queuedEvent{}
		p.queueHead = (p.queueHead + 1) % len(p.queue)
		p.queueCount--
		p.s.Queued--
		p.s.InFlight++
		// Intake validated every field before insertion. Reservation and FIFO
		// eviction are indivisible, and losing payloads never reach enrich.
		winner := p.reserveLocked(item.event.EventID)
		if !winner {
			p.s.InFlight--
			p.s.Duplicate++
			p.notifyLocked()
			p.mu.Unlock()
			continue
		}
		p.notifyLocked()
		p.mu.Unlock()

		output := enrich(item.event, p.lookup[item.event.Source])
		raw, _ := json.Marshal(output)
		additional := len(raw)
		if len(records) > 0 {
			additional++
		}
		if p.envelope+recordBytes+additional > p.cfg.bytes && !flush() {
			return
		}
		p.mu.Lock()
		if p.expiredLocked() {
			p.mu.Unlock()
			return
		}
		if len(records) == 0 {
			first = time.Now()
		} else {
			recordBytes++
		}
		records = append(records, recordItem{raw, item.admitted})
		recordBytes += len(raw)
		p.s.Batched++
		p.mu.Unlock()
		if len(records) == p.cfg.records || p.envelope+recordBytes == p.cfg.bytes {
			if !flush() {
				return
			}
		}
	}
}

func (p *pipeline) send(b *batch) bool {
	ctx, cancel := context.WithTimeout(p.sendContext, p.cfg.timeout)
	defer cancel()
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, p.sink, bytes.NewReader(b.body))
	if err != nil {
		return false
	}
	// NewRequest recognizes bytes.Reader and supplies replay support. Disable
	// it so Transport cannot retry a POST even after a zero-byte write failure.
	req.GetBody = nil
	req.Header.Set("Content-Type", "application/json")
	resp, err := p.client.Do(req)
	if err != nil {
		return false
	}
	defer resp.Body.Close()
	return resp.StatusCode == http.StatusOK && readACK(resp.Body, b.id, len(b.admitted)) &&
		ctx.Err() == nil
}

func readACK(body io.Reader, id string, count int) bool {
	reader := bufio.NewReader(body)
	normalized := make([]byte, 0, 256)
	maxBytes := 6*len(id) + 256
	inString, escaped, whitespace := false, false, false
	for {
		value, err := reader.ReadByte()
		if err == io.EOF {
			return validACK(normalized, id, count)
		}
		if err != nil {
			return false
		}
		if inString {
			if escaped {
				escaped = false
			} else if value == '\\' {
				escaped = true
			} else if value == '"' {
				inString = false
			}
		} else if value == ' ' || value == '\t' || value == '\r' || value == '\n' {
			if whitespace {
				continue
			}
			value, whitespace = ' ', true
		} else {
			whitespace = false
			if value == '"' {
				inString = true
			}
		}
		normalized = append(normalized, value)
		if len(normalized) > maxBytes {
			return false
		}
	}
}

func (p *pipeline) sender() {
	for {
		p.mu.Lock()
		if p.expiredLocked() || (p.workersDone && p.readyCount == 0) {
			p.mu.Unlock()
			return
		}
		if p.readyCount == 0 {
			change := p.changed
			p.mu.Unlock()
			<-change
			continue
		}
		b := p.ready[p.readyHead]
		p.ready[p.readyHead] = nil
		p.readyHead = (p.readyHead + 1) % len(p.ready)
		p.readyCount--
		n := int64(len(b.admitted))
		p.s.PendingBatch--
		p.s.PendingBatchEvents -= n
		p.s.Sending++
		p.s.SendingEvents += n
		p.notifyLocked()
		p.mu.Unlock()

		ok := p.send(b)
		finished := time.Now()
		p.mu.Lock()
		if p.expiredLocked() {
			p.mu.Unlock()
			return
		}
		p.s.Sending--
		p.s.SendingEvents -= n
		if ok {
			p.s.SinkAcknowledged += n
			for _, admitted := range b.admitted {
				p.s.observe(finished.Sub(admitted))
			}
		} else {
			p.s.SinkFailed += n
		}
		p.notifyLocked()
		p.mu.Unlock()
	}
}

func (p *pipeline) beginDrain() {
	p.beginDrainAt(time.Now())
}

func (p *pipeline) beginDrainAt(started time.Time) {
	for current := p.drainRequested.Load(); current == nil || started.Before(*current); current = p.drainRequested.Load() {
		if p.drainRequested.CompareAndSwap(current, &started) {
			break
		}
	}
	p.mu.Lock()
	defer p.mu.Unlock()
	p.activateDrainLocked()
}

func (p *pipeline) activateDrainLocked() {
	requested := p.drainRequested.Load()
	if requested == nil {
		return
	}
	if !p.draining {
		p.draining = true
		p.drainStarted = *requested
		p.healthy = false
		close(p.drainSignal)
		for controller := range p.intakeReads {
			if err := controller.SetReadDeadline(time.Now()); err != nil {
				p.intakeInterruptErr = errors.Join(p.intakeInterruptErr, fmt.Errorf("interrupt request body: %w", err))
			}
		}
		p.notifyLocked()
	} else if requested.Before(p.drainStarted) {
		p.drainStarted = *requested
	}
}

func (p *pipeline) forceLocked() {
	if p.forced {
		return
	}
	p.forced = true
	p.s.DrainDropped += p.s.Queued + p.s.InFlight + p.s.PendingBatchEvents + p.s.SendingEvents
	p.s.Queued, p.s.InFlight, p.s.PendingBatchEvents, p.s.SendingEvents = 0, 0, 0, 0
	p.s.PendingBatch, p.s.Sending = 0, 0
	clear(p.queue)
	clear(p.ready)
	p.queueCount, p.readyCount = 0, 0
	p.cancelSends()
	p.notifyLocked()
}

func (p *pipeline) expiredLocked() bool {
	p.activateDrainLocked()
	if p.draining && time.Since(p.drainStarted) >= p.cfg.drain {
		p.forceLocked()
	}
	return p.forced
}

func (p *pipeline) drain(ctx context.Context) {
	started := time.Now()
	if deadline, ok := ctx.Deadline(); ok {
		if boundedStart := deadline.Add(-p.cfg.drain); boundedStart.Before(started) {
			started = boundedStart
		}
	}
	p.beginDrainAt(started)
	select {
	case <-p.done:
		p.cancelSends()
		p.transport.CloseIdleConnections()
		return
	case <-ctx.Done():
	}
	p.mu.Lock()
	p.forceLocked()
	p.mu.Unlock()
	<-p.done
	p.transport.CloseIdleConnections()
}
