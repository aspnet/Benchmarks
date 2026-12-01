package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"runtime"
	"strings"
	"sync"
	"testing"
	"time"
)

func sample(n int) event {
	return event{fmt.Sprintf("%08x-1111-4111-8111-111111111111", n),
		"sensor-01", "gauge", 42500, "2026-10-12T10:00:00Z"}
}

func wireEvent(n int) []byte {
	b, _ := json.Marshal(sample(n))
	return b
}

func fixtureProfile(t *testing.T) profile {
	t.Helper()
	p, err := selectProfile("fixture")
	if err != nil {
		t.Fatal(err)
	}
	return p
}

func TestDrainDeadlineStartsBeforeLockContention(t *testing.T) {
	cfg := fixtureProfile(t)
	cfg.drain = 100 * time.Millisecond
	p, err := newPipeline(cfg, "http://127.0.0.1:1", "test-run", nil)
	if err != nil {
		t.Fatal(err)
	}
	p.mu.Lock()
	started := make(chan struct{})
	finished := make(chan struct{})
	go func() {
		close(started)
		p.beginDrain()
		close(finished)
	}()
	<-started
	waitUntil := time.Now().Add(2 * time.Second)
	for p.drainRequested.Load() == nil && time.Now().Before(waitUntil) {
		runtime.Gosched()
	}
	if p.drainRequested.Load() == nil {
		p.mu.Unlock()
		<-finished
		ctx, cancel := context.WithTimeout(context.Background(), cfg.drain)
		p.drain(ctx)
		cancel()
		t.Fatal("drain request was not published")
	}
	time.Sleep(cfg.drain + 50*time.Millisecond)
	expired := p.expiredLocked()
	p.mu.Unlock()
	<-finished
	ctx, cancel := context.WithTimeout(context.Background(), cfg.drain)
	defer cancel()
	p.drain(ctx)
	if !expired {
		t.Fatal("mutex contention extended the whole-drain deadline")
	}
}

func TestDrainUsesCallerDeadline(t *testing.T) {
	cfg := fixtureProfile(t)
	cfg.drain = 100 * time.Millisecond
	p, err := newPipeline(cfg, "http://127.0.0.1:1", "test-run", nil)
	if err != nil {
		t.Fatal(err)
	}
	started := time.Now()
	ctx, cancel := context.WithDeadline(context.Background(), started.Add(cfg.drain))
	defer cancel()
	p.mu.Lock()
	finished := make(chan struct{})
	go func() {
		p.drain(ctx)
		close(finished)
	}()
	time.Sleep(cfg.drain + 50*time.Millisecond)
	p.mu.Unlock()
	<-finished
	p.mu.Lock()
	actual := p.drainStarted
	p.mu.Unlock()
	if !actual.Equal(started) {
		t.Fatalf("drain started at %v, caller deadline began at %v", actual, started)
	}
}

type observedBatch struct {
	BatchID     string         `json:"batchId"`
	ProducedUTC string         `json:"producedUtc"`
	Records     []outputRecord `json:"records"`
}

func ackHandler(w http.ResponseWriter, r *http.Request) {
	var b observedBatch
	if err := json.NewDecoder(r.Body).Decode(&b); err != nil {
		w.WriteHeader(400)
		return
	}
	respond(w, 200, map[string]any{"batchId": b.BatchID, "accepted": true, "recordCount": len(b.Records)})
}

func startTestPipeline(t *testing.T, cfg profile, sink string, gate <-chan struct{}) (*pipeline, *httptest.Server) {
	t.Helper()
	p, err := newPipeline(cfg, sink, "test-run", gate)
	if err != nil {
		t.Fatal(err)
	}
	server := httptest.NewUnstartedServer(p.handler())
	server.Start()
	p.mu.Lock()
	p.healthy = true
	p.mu.Unlock()
	t.Cleanup(func() {
		ctx, cancel := context.WithTimeout(context.Background(), cfg.drain)
		defer cancel()
		p.drain(ctx)
		server.CloseClientConnections()
		server.Close()
	})
	return p, server
}

func checkStats(t *testing.T, s stats, cfg profile) {
	t.Helper()
	if s.Received != s.ActiveIntake+s.Invalid+s.PayloadTooLarge+s.CapacityRejectedIntake+
		s.CapacityRejectedQueue+s.DrainRejected+s.AdmittedToQueue {
		t.Fatalf("intake partition: %+v", s)
	}
	if s.AdmittedToQueue != s.Duplicate+s.DrainDropped+s.Queued+s.InFlight+
		s.PendingBatchEvents+s.SendingEvents+s.SinkAcknowledged+s.SinkFailed {
		t.Fatalf("event partition: %+v", s)
	}
	if s.ActiveIntake < 0 || s.ActiveIntake > int64(cfg.intake) || s.Queued < 0 ||
		s.Queued > int64(cfg.queue) || s.InFlight < 0 || s.PendingBatch < 0 ||
		s.PendingBatch > int64(cfg.ready) || s.Sending < 0 || s.Sending > int64(cfg.senders) {
		t.Fatalf("gauge bounds: %+v", s)
	}
	var previous int64
	for _, bound := range latencyBounds {
		n := s.LatencyHistogramMS[fmt.Sprint(bound)]
		if n < previous {
			t.Fatal("histogram is not cumulative")
		}
		previous = n
	}
	if s.LatencyHistogramMS["overflow"] < 0 ||
		previous+s.LatencyHistogramMS["overflow"] != s.SinkAcknowledged {
		t.Fatalf("histogram accounting: %+v", s)
	}
}

func waitStats(t *testing.T, p *pipeline, predicate func(stats) bool) stats {
	t.Helper()
	deadline := time.NewTimer(4 * time.Second)
	defer deadline.Stop()
	for {
		p.mu.Lock()
		change := p.changed
		p.mu.Unlock()
		s := p.snapshot()
		checkStats(t, s, p.cfg)
		if predicate(s) {
			return s
		}
		select {
		case <-change:
		case <-deadline.C:
			t.Fatalf("stats condition timed out: %+v", p.snapshot())
		}
	}
}

func post(t *testing.T, server *httptest.Server, body []byte, want int) []byte {
	t.Helper()
	resp, err := server.Client().Post(server.URL+"/events", "application/json", bytes.NewReader(body))
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	data, err := io.ReadAll(resp.Body)
	if err != nil || resp.StatusCode != want {
		t.Fatalf("status=%d want=%d body=%s err=%v", resp.StatusCode, want, data, err)
	}
	if want == 429 && resp.Header.Get("Retry-After") != "1" {
		t.Fatal("missing Retry-After")
	}
	return data
}

func TestValidationAndExactEnrichment(t *testing.T) {
	lookup := fixedLookup()
	for _, tc := range []struct {
		source          string
		value, expected int64
		bucket          string
	}{
		{"sensor-01", 42500, 63750, "medium"},
		{"sensor-02", 3333, 2666, "low"},
		{"sensor-03", 60000, 120000, "high"},
		{"counter-01", 7000, 7000, "low"},
		{"counter-02", 12345, 123450, "high"},
		{"sensor-01", 1, 2, "low"}, {"sensor-01", -1, -2, "low"},
		{"sensor-02", 2, 2, "low"}, {"sensor-02", -2, -2, "low"},
		{"counter-01", 9999, 9999, "low"}, {"counter-01", 10000, 10000, "medium"},
		{"counter-01", 99999, 99999, "medium"}, {"counter-01", 100000, 100000, "high"},
		{"counter-02", 1000000000000, 10000000000000, "high"},
		{"counter-02", -1000000000000, -10000000000000, "low"},
	} {
		e := sample(1)
		e.EventID = strings.ToUpper("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")
		e.Source, e.ValueMilli = tc.source, tc.value
		raw, _ := json.Marshal(e)
		decoded, err := decodeEvent(raw, lookup)
		if err != nil {
			t.Fatal(err)
		}
		out := enrich(decoded, lookup[decoded.Source])
		if out.EnrichedValueMilli != tc.expected || out.Bucket != tc.bucket ||
			out.EventID != strings.ToLower(e.EventID) || out.Category != lookup[e.Source].category ||
			out.Source != e.Source || out.Kind != e.Kind || out.OccurredUTC != e.OccurredUTC ||
			!utcTimestamp(out.ProcessedUTC) {
			t.Fatalf("bad output: %+v for %+v", out, tc)
		}
		raw, _ = json.Marshal(out)
		if _, err := exactObject(raw, "eventId", "source", "kind", "category", "bucket",
			"enrichedValueMilli", "occurredUtc", "processedUtc"); err != nil {
			t.Fatal(err)
		}
	}
	valid := string(wireEvent(1))
	invalid := []string{
		"null", "[]", "true", "42", "{", valid + "{}", valid + " garbage",
		strings.Replace(valid, `"valueMilli":42500`, `"valueMilli":42.0`, 1),
		strings.Replace(valid, `"valueMilli":42500`, `"valueMilli":1e3`, 1),
		strings.Replace(valid, `"valueMilli":42500`, `"valueMilli":true`, 1),
		strings.Replace(valid, `"valueMilli":42500`, `"valueMilli":null`, 1),
		strings.Replace(valid, `"valueMilli":42500`, `"valueMilli":"12"`, 1),
		strings.Replace(valid, `"valueMilli":42500`, `"valueMilli":1000000000001`, 1),
		strings.Replace(valid, `"valueMilli":42500`, `"valueMilli":-1000000000001`, 1),
		strings.Replace(valid, `"source":"sensor-01"`, `"source":"unknown"`, 1),
		strings.Replace(valid, `"source":"sensor-01"`, `"source":null`, 1),
		strings.Replace(valid, `"kind":"gauge"`, `"kind":"Gauge"`, 1),
		strings.Replace(valid, `"eventId":`, `"EventId":`, 1),
		strings.Replace(valid, `"eventId":`, `"extra":0,"eventId":`, 1),
		strings.Replace(valid, `"eventId":`, `"kind":"counter","eventId":`, 1),
		strings.Replace(valid, `"source":"sensor-01",`, "", 1),
		strings.Replace(valid, sample(1).EventID, "not-a-uuid", 1),
	}
	for _, timestamp := range []string{"not-a-date", "2026-10-12T10:00:00+00:00",
		"2026-10-12T10:00:00+02:00", "2026-10-12T1:00:00Z", "2026-10-12T10:00:00,1Z",
		"2026-10-12T10:00:00.Z", "2026-02-30T10:00:00Z", "2026-10-12T25:00:00Z"} {
		invalid = append(invalid, strings.Replace(valid, sample(1).OccurredUTC, timestamp, 1))
	}
	for _, raw := range invalid {
		if _, err := decodeEvent([]byte(raw), lookup); err == nil {
			t.Errorf("accepted invalid input: %s", raw)
		}
	}
	lowercaseTime := "2026-10-12t10:00:00Z"
	decoded, err := decodeEvent([]byte(strings.Replace(valid, sample(1).OccurredUTC, lowercaseTime, 1)), lookup)
	if err != nil || decoded.OccurredUTC != lowercaseTime {
		t.Fatalf("valid lowercase RFC3339 separator was not preserved: event=%+v err=%v", decoded, err)
	}
}

func TestPaddedACKStream(t *testing.T) {
	const id = "rtest \t\"\\-b0000000001"
	encodedID, err := json.Marshal(id)
	if err != nil {
		t.Fatal(err)
	}
	padding := strings.Repeat(" \r\n\t", 75000)
	for _, tc := range []struct {
		name string
		body string
		want bool
	}{
		{"valid-padded", `{"batchId"` + padding + `:` + string(encodedID) +
			`,"accepted":true,"recordCount":10}`, true},
		{"split-number", `{"batchId":` + string(encodedID) +
			`,"accepted":true,"recordCount":1` + padding + `0}`, false},
		{"invalid-whitespace", `{"batchId":` + string(encodedID) +
			`,"accepted":true,"recordCount":10}` + "\v", false},
	} {
		t.Run(tc.name, func(t *testing.T) {
			sink := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, _ *http.Request) {
				_, _ = io.WriteString(w, tc.body)
			}))
			defer sink.Close()
			cfg := fixtureProfile(t)
			cfg.timeout = 3 * time.Second
			p, _ := startTestPipeline(t, cfg, sink.URL, nil)
			b := &batch{id: id, body: []byte("{}"), admitted: make([]time.Time, 10)}
			if got := p.send(b); got != tc.want {
				t.Fatalf("ACK accepted=%v, want %v", got, tc.want)
			}
		})
	}
}

func TestLateACKAfterDrainDeadline(t *testing.T) {
	entered, release := make(chan struct{}), make(chan struct{})
	var releaseOnce sync.Once
	sink := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		close(entered)
		<-release
		ackHandler(w, r)
	}))
	defer sink.Close()
	defer releaseOnce.Do(func() { close(release) })
	cfg := fixtureProfile(t)
	cfg.drain, cfg.timeout = 100*time.Millisecond, 3*time.Second
	p, app := startTestPipeline(t, cfg, sink.URL, nil)
	post(t, app, wireEvent(1), 202)
	post(t, app, wireEvent(2), 202)
	select {
	case <-entered:
	case <-time.After(4 * time.Second):
		t.Fatal("sink did not receive batch")
	}
	p.beginDrain()
	time.Sleep(cfg.drain + 50*time.Millisecond)
	releaseOnce.Do(func() { close(release) })
	s := waitStats(t, p, func(s stats) bool { return s.DrainDropped+s.SinkAcknowledged == 2 })
	if s.DrainDropped != 2 || s.SinkAcknowledged != 0 {
		t.Fatalf("late ACK received terminal credit: %+v", s)
	}
}

func TestACKExactShape(t *testing.T) {
	good := `{"batchId":"rtest-b0000000001","accepted":true,"recordCount":2}`
	if !validACK([]byte(good), "rtest-b0000000001", 2) {
		t.Fatal("valid ACK rejected")
	}
	for _, raw := range []string{
		strings.Replace(good, "rtest", "rstale", 1),
		strings.Replace(good, "true", "false", 1),
		strings.Replace(good, "true", `"true"`, 1),
		strings.Replace(good, "true", "1", 1),
		strings.Replace(good, `"recordCount":2`, `"recordCount":2.0`, 1),
		strings.Replace(good, `"recordCount":2`, `"recordCount":1`, 1),
		strings.Replace(good, `"recordCount":2`, `"recordCount":null`, 1),
		strings.Replace(good, `"accepted":`, `"Accepted":`, 1),
		strings.Replace(good, `"accepted":`, `"extra":0,"accepted":`, 1),
		strings.Replace(good, `"accepted":`, `"accepted":true,"accepted":`, 1),
		`{}`, `[]`, `null`, good + good,
	} {
		if validACK([]byte(raw), "rtest-b0000000001", 2) {
			t.Errorf("invalid ACK accepted: %s", raw)
		}
	}
}

func TestHeldWorkerSequentialSaturation(t *testing.T) {
	sink := httptest.NewServer(http.HandlerFunc(ackHandler))
	defer sink.Close()
	gate := make(chan struct{})
	p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, gate)
	for i := 1; i <= 7; i++ {
		status := 202
		if i > 4 {
			status = 429
		}
		post(t, app, wireEvent(i), status)
		checkStats(t, p.snapshot(), p.cfg)
	}
	s := p.snapshot()
	if s.Received != 7 || s.AdmittedToQueue != 4 || s.Queued != 4 ||
		s.CapacityRejectedQueue != 3 || s.CapacityRejectedIntake != 0 || s.ActiveIntake != 0 {
		t.Fatalf("held saturation: %+v", s)
	}
	close(gate)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 4 })
}

type wireClient struct {
	conn net.Conn
	read *bufio.Reader
}

func dialWire(t *testing.T, server *httptest.Server) *wireClient {
	t.Helper()
	c, err := net.DialTimeout("tcp", strings.TrimPrefix(server.URL, "http://"), 2*time.Second)
	if err != nil {
		t.Fatal(err)
	}
	t.Cleanup(func() { c.Close() })
	if err := c.SetDeadline(time.Now().Add(4 * time.Second)); err != nil {
		t.Fatal(err)
	}
	return &wireClient{c, bufio.NewReader(c)}
}

func (c *wireClient) write(t *testing.T, text string) {
	t.Helper()
	if _, err := io.WriteString(c.conn, text); err != nil {
		t.Fatal(err)
	}
}

func (c *wireClient) response(t *testing.T, want int) *http.Response {
	t.Helper()
	response, err := http.ReadResponse(c.read, &http.Request{Method: "POST"})
	if err != nil {
		t.Fatal("no real-wire response before unfinished body completion:", err)
	}
	_, err = io.ReadAll(response.Body)
	response.Body.Close()
	if err != nil || response.StatusCode != want {
		t.Fatalf("real-wire status=%d want=%d err=%v", response.StatusCode, want, err)
	}
	return response
}

func (c *wireClient) post(t *testing.T, body []byte, want int) {
	t.Helper()
	c.write(t, fmt.Sprintf("POST /events HTTP/1.1\r\nHost: fixture\r\nContent-Type: application/json\r\nContent-Length: %d\r\n\r\n%s",
		len(body), body))
	c.response(t, want)
}

func TestRealWireUnfinishedBodyCapacityRecoveryAndDrain(t *testing.T) {
	sink := httptest.NewServer(http.HandlerFunc(ackHandler))
	defer sink.Close()
	gate := make(chan struct{})
	p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, gate)
	held := []*wireClient{dialWire(t, app), dialWire(t, app)}
	for i, c := range held {
		body := wireEvent(i + 1)
		c.write(t, fmt.Sprintf("POST /events HTTP/1.1\r\nHost: fixture\r\nContent-Length: %d\r\n\r\n{", len(body)))
		waitStats(t, p, func(s stats) bool { return s.ActiveIntake == int64(i+1) })
	}
	rejected := dialWire(t, app)
	// Prime a genuine persistent HTTP/1.1 connection before the unfinished POST.
	rejected.write(t, "GET /healthz HTTP/1.1\r\nHost: fixture\r\n\r\n")
	rejected.response(t, 200)
	rejected.write(t, "POST /events HTTP/1.1\r\nHost: fixture\r\nContent-Length: 1000\r\n\r\n{")
	response := rejected.response(t, 429)
	if response.Header.Get("Retry-After") != "1" {
		t.Fatal("intake rejection missing Retry-After")
	}
	// No remaining body bytes were sent and the caller has not disconnected.
	for i, c := range held {
		c.write(t, string(wireEvent(i + 1)[1:]))
		c.response(t, 202)
	}
	held[0].post(t, wireEvent(3), 202)
	held[0].post(t, wireEvent(4), 202)
	held[0].post(t, wireEvent(5), 429)
	held[0].write(t, "GET /stats HTTP/1.1\r\nHost: fixture\r\n\r\n")
	held[0].response(t, 200)
	s := p.snapshot()
	checkStats(t, s, p.cfg)
	if s.Received != 6 || s.AdmittedToQueue != 4 || s.Queued != 4 ||
		s.CapacityRejectedIntake != 1 || s.CapacityRejectedQueue != 1 || s.ActiveIntake != 0 {
		t.Fatalf("capacity/release accounting: %+v", s)
	}
	close(gate)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 4 })
	held[0].post(t, wireEvent(5), 202)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 5 })
	p.beginDrain()
	drained := dialWire(t, app)
	drained.write(t, "POST /events HTTP/1.1\r\nHost: fixture\r\nContent-Length: 1000\r\n\r\n{")
	drained.response(t, 503)
	ctx, cancel := context.WithTimeout(context.Background(), p.cfg.drain)
	defer cancel()
	p.drain(ctx)
	s = p.snapshot()
	checkStats(t, s, p.cfg)
	if s.DrainRejected != 1 || s.DrainDropped != 0 || s.Queued+s.InFlight+s.PendingBatch+s.Sending != 0 {
		t.Fatalf("drain accounting: %+v", s)
	}
}

func TestDrainInterruptsEachUnfinishedBody(t *testing.T) {
	sink := httptest.NewServer(http.HandlerFunc(ackHandler))
	defer sink.Close()
	p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, nil)
	held := []*wireClient{dialWire(t, app), dialWire(t, app)}
	for i, c := range held {
		body := wireEvent(i + 1)
		c.write(t, fmt.Sprintf("POST /events HTTP/1.1\r\nHost: fixture\r\nContent-Length: %d\r\n\r\n{", len(body)))
		waitStats(t, p, func(s stats) bool { return s.ActiveIntake == int64(i+1) })
	}
	p.beginDrain()
	for _, c := range held {
		c.response(t, http.StatusServiceUnavailable)
	}
	s := waitStats(t, p, func(s stats) bool { return s.ActiveIntake == 0 })
	checkStats(t, s, p.cfg)
	if s.Received != 2 || s.DrainRejected != 2 || s.Invalid != 0 || s.AdmittedToQueue != 0 {
		t.Fatalf("unfinished intake drain accounting: %+v", s)
	}
}

func TestInvalidAndBodyBoundsDoNotReserveOrLeak(t *testing.T) {
	sink := httptest.NewServer(http.HandlerFunc(ackHandler))
	defer sink.Close()
	p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, nil)
	raw := wireEvent(1)
	post(t, app, bytes.Replace(raw, []byte(`"sensor-01"`), []byte(`"unknown"`), 1), 400)
	post(t, app, []byte(`[]`), 400)
	post(t, app, append(append([]byte{}, raw...), bytes.Repeat([]byte(" "), maxBody-len(raw))...), 202)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 1 })
	post(t, app, bytes.Repeat([]byte(" "), maxBody+1), 413)
	post(t, app, wireEvent(2), 202)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 2 })
	s := p.snapshot()
	checkStats(t, s, p.cfg)
	if s.Invalid != 2 || s.PayloadTooLarge != 1 || s.Duplicate != 0 || s.ActiveIntake != 0 {
		t.Fatalf("invalid accounting: %+v", s)
	}
}

func TestRealWireIncompleteBodyTimeoutReleasesIntake(t *testing.T) {
	sink := httptest.NewServer(http.HandlerFunc(ackHandler))
	defer sink.Close()
	p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, nil)
	p.mu.Lock()
	p.cfg.bodyReadTimeout = 50 * time.Millisecond
	p.mu.Unlock()

	body := wireEvent(1)
	client := dialWire(t, app)
	client.write(t, fmt.Sprintf("POST /events HTTP/1.1\r\nHost: fixture\r\nContent-Length: %d\r\n\r\n{", len(body)))
	response := client.response(t, http.StatusRequestTimeout)
	if !response.Close {
		t.Fatal("timed-out request connection must close")
	}
	s := waitStats(t, p, func(s stats) bool { return s.ActiveIntake == 0 })
	if s.Invalid != 1 || s.AdmittedToQueue != 0 {
		t.Fatalf("timeout accounting: %+v", s)
	}

	post(t, app, wireEvent(2), http.StatusAccepted)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 1 })
}

func TestFIFOAndConflictingDuplicate(t *testing.T) {
	var mu sync.Mutex
	var observed []outputRecord
	sink := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var b observedBatch
		if err := json.NewDecoder(r.Body).Decode(&b); err != nil {
			t.Error(err)
			w.WriteHeader(400)
			return
		}
		mu.Lock()
		observed = append(observed, b.Records...)
		mu.Unlock()
		respond(w, 200, map[string]any{"batchId": b.BatchID, "accepted": true, "recordCount": len(b.Records)})
	}))
	defer sink.Close()
	p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, nil)
	first := sample(10)
	first.EventID = "EEEEEEEE-EEEE-4EEE-8EEE-EEEEEEEEEEEE"
	first.ValueMilli = 1
	raw, _ := json.Marshal(first)
	post(t, app, raw, 202)
	// Waiting for the ACK establishes reservation order, not just enqueue order.
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 1 })
	post(t, app, wireEvent(1), 202)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 2 })
	first.EventID = strings.ToLower(first.EventID)
	first.ValueMilli = 999000
	raw, _ = json.Marshal(first)
	post(t, app, raw, 202)
	waitStats(t, p, func(s stats) bool { return s.Duplicate == 1 })
	for i := 2; i <= 3; i++ {
		post(t, app, wireEvent(i), 202)
		waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == int64(i+1) })
	}
	// The duplicate hit did not refresh the oldest reservation; it is evicted.
	post(t, app, raw, 202)
	waitStats(t, p, func(s stats) bool { return s.SinkAcknowledged == 5 })
	mu.Lock()
	defer mu.Unlock()
	if len(observed) != 5 || observed[0].EnrichedValueMilli != 2 ||
		observed[4].EnrichedValueMilli != 1498500 || p.snapshot().Batched != 5 {
		t.Fatalf("FIFO/conflict outputs: %+v", observed)
	}
}

func TestConcurrentConflictsHaveOneComputedWinner(t *testing.T) {
	var mu sync.Mutex
	var outputs []outputRecord
	sink := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var b observedBatch
		if err := json.NewDecoder(r.Body).Decode(&b); err != nil {
			t.Error(err)
			return
		}
		mu.Lock()
		outputs = append(outputs, b.Records...)
		mu.Unlock()
		respond(w, 200, map[string]any{"batchId": b.BatchID, "accepted": true, "recordCount": len(b.Records)})
	}))
	defer sink.Close()
	cfg, _ := selectProfile("production")
	p, app := startTestPipeline(t, cfg, sink.URL, nil)
	var requests sync.WaitGroup
	start := make(chan struct{})
	for i := 0; i < 20; i++ {
		requests.Add(1)
		go func(i int) {
			defer requests.Done()
			<-start
			e := sample(1)
			e.ValueMilli = int64(i)
			if i%2 == 0 {
				e.EventID = strings.ToUpper(e.EventID)
			}
			raw, _ := json.Marshal(e)
			post(t, app, raw, 202)
		}(i)
	}
	close(start)
	requests.Wait()
	ctx, cancel := context.WithTimeout(context.Background(), cfg.drain)
	defer cancel()
	p.drain(ctx)
	s := p.snapshot()
	checkStats(t, s, cfg)
	mu.Lock()
	defer mu.Unlock()
	if s.Duplicate != 19 || s.SinkAcknowledged != 1 || s.Batched != 1 || len(outputs) != 1 {
		t.Fatalf("conflicting reservations: %+v / %+v", s, outputs)
	}
	eligible := false
	for i := int64(0); i < 20; i++ {
		e := sample(1)
		e.ValueMilli = i
		if outputs[0].EnrichedValueMilli == enrich(e, fixedLookup()[e.Source]).EnrichedValueMilli {
			eligible = true
		}
	}
	if !eligible {
		t.Fatal("output is not an eligible conflicting winner")
	}
}

func TestSinkFailuresAreWholeBatchNoRetry(t *testing.T) {
	for _, mode := range []string{"status", "malformed", "stale", "false", "count", "timeout", "redirect"} {
		t.Run(mode, func(t *testing.T) {
			var mu sync.Mutex
			calls := 0
			release := make(chan struct{})
			sink := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
				mu.Lock()
				calls++
				mu.Unlock()
				var b observedBatch
				_ = json.NewDecoder(r.Body).Decode(&b)
				switch mode {
				case "status":
					w.WriteHeader(503)
				case "malformed":
					io.WriteString(w, "{}")
				case "stale":
					respond(w, 200, map[string]any{"batchId": "rstale-b0000000001", "accepted": true, "recordCount": 2})
				case "false":
					respond(w, 200, map[string]any{"batchId": b.BatchID, "accepted": false, "recordCount": 2})
				case "count":
					respond(w, 200, map[string]any{"batchId": b.BatchID, "accepted": true, "recordCount": 1})
				case "timeout":
					<-release
				case "redirect":
					w.Header().Set("Location", "/batches")
					w.WriteHeader(307)
				}
			}))
			defer sink.Close()
			defer close(release)
			p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, nil)
			post(t, app, wireEvent(1), 202)
			post(t, app, wireEvent(2), 202)
			s := waitStats(t, p, func(s stats) bool { return s.SinkFailed == 2 })
			if s.SinkAcknowledged != 0 || s.LatencyHistogramMS["5000"] != 0 {
				t.Fatal("failed records received ACK credit")
			}
			ctx, cancel := context.WithTimeout(context.Background(), p.cfg.drain)
			defer cancel()
			p.drain(ctx)
			mu.Lock()
			defer mu.Unlock()
			if calls != 1 {
				t.Fatalf("automatic retry: %d calls", calls)
			}
		})
	}
}

func TestBackpressureAndForcedDrain(t *testing.T) {
	started := make(chan struct{}, 1)
	release := make(chan struct{})
	sink := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		var b observedBatch
		_ = json.NewDecoder(r.Body).Decode(&b)
		select {
		case started <- struct{}{}:
		default:
		}
		<-release
		respond(w, 200, map[string]any{"batchId": b.BatchID, "accepted": true, "recordCount": len(b.Records)})
	}))
	defer sink.Close()
	defer close(release)
	p, app := startTestPipeline(t, fixtureProfile(t), sink.URL, nil)
	post(t, app, wireEvent(1), 202)
	post(t, app, wireEvent(2), 202)
	select {
	case <-started:
	case <-time.After(2 * time.Second):
		t.Fatal("sink never started")
	}
	// Keep the first send held without sleeps and fill each independently
	// bounded stage. Every submission is sequential, excluding intake pressure.
	for i := 3; i <= 8; i += 2 {
		post(t, app, wireEvent(i), 202)
		post(t, app, wireEvent(i+1), 202)
		if i < 7 {
			want := int64((i - 1) / 2)
			waitStats(t, p, func(s stats) bool { return s.PendingBatch == want })
		}
	}
	waitStats(t, p, func(s stats) bool { return s.InFlight == 2 && s.PendingBatch == 2 })
	for i := 9; i <= 12; i++ {
		post(t, app, wireEvent(i), 202)
	}
	post(t, app, wireEvent(13), 429)
	s := p.snapshot()
	checkStats(t, s, p.cfg)
	if s.Queued != 4 || s.PendingBatchEvents != 4 || s.SendingEvents != 2 || s.InFlight != 2 {
		t.Fatalf("backpressure stages: %+v", s)
	}
	p.beginDrain()
	post(t, app, wireEvent(14), 503)
	// An already-expired caller bound deterministically exercises forced-drop
	// races while the test sink is still explicitly held.
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	p.drain(ctx)
	s = p.snapshot()
	checkStats(t, s, p.cfg)
	if s.DrainDropped != 12 || s.DrainRejected != 1 || s.SinkFailed != 0 ||
		s.SinkAcknowledged != 0 || s.Queued+s.InFlight+s.PendingBatch+s.Sending != 0 {
		t.Fatalf("forced drain: %+v", s)
	}
}

func TestBatchBytesCountFlushAndHTTP11Reuse(t *testing.T) {
	var mu sync.Mutex
	var batches []observedBatch
	remote := map[string]bool{}
	sink := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		data, err := io.ReadAll(r.Body)
		if err != nil || r.URL.Path != "/batches" || r.Proto != "HTTP/1.1" || len(data) > 262144 {
			t.Errorf("sink wire: path=%s proto=%s bytes=%d err=%v", r.URL.Path, r.Proto, len(data), err)
		}
		var b observedBatch
		if err := json.Unmarshal(data, &b); err != nil {
			t.Error(err)
		}
		mu.Lock()
		batches = append(batches, b)
		remote[r.RemoteAddr] = true
		mu.Unlock()
		respond(w, 200, map[string]any{"batchId": b.BatchID, "accepted": true, "recordCount": len(b.Records)})
	}))
	defer sink.Close()
	cfg, _ := selectProfile("production")
	p, app := startTestPipeline(t, cfg, sink.URL, nil)
	for i := 1; i <= 160; i++ {
		e := sample(i)
		e.OccurredUTC = "2026-10-12T10:00:00." + strings.Repeat("1", 15000) + "Z"
		raw, _ := json.Marshal(e)
		post(t, app, raw, 202)
	}
	ctx, cancel := context.WithTimeout(context.Background(), cfg.drain)
	defer cancel()
	p.drain(ctx)
	s := p.snapshot()
	checkStats(t, s, cfg)
	if s.SinkAcknowledged != 160 {
		t.Fatalf("large records not acknowledged: %+v", s)
	}
	mu.Lock()
	defer mu.Unlock()
	ids, events := map[string]bool{}, map[string]bool{}
	byteFlushed := false
	for _, b := range batches {
		if ids[b.BatchID] || !strings.HasPrefix(b.BatchID, "rtest-run-b") ||
			len(b.BatchID) != len("rtest-run-b0000000001") || !utcTimestamp(b.ProducedUTC) ||
			len(b.Records) > cfg.records {
			t.Fatalf("batch envelope: %+v", b)
		}
		ids[b.BatchID] = true
		if len(b.Records) >= 15 && len(b.Records) < cfg.records {
			byteFlushed = true
		}
		for _, out := range b.Records {
			if events[out.EventID] || out.EnrichedValueMilli != 63750 || out.Bucket != "medium" ||
				out.Category != "temperature" || !utcTimestamp(out.ProcessedUTC) || !utcTimestamp(out.OccurredUTC) {
				t.Fatal("incorrect or repeated winner")
			}
			events[out.EventID] = true
		}
	}
	if !byteFlushed || len(events) != 160 || len(remote) >= len(batches) {
		t.Fatalf("no byte flush or no HTTP reuse: batches=%d connections=%d", len(batches), len(remote))
	}
}

func TestHistogramCumulativeAndExclusiveOverflow(t *testing.T) {
	s := newStats()
	for _, d := range []time.Duration{0, 37 * time.Millisecond, 5 * time.Second, 5*time.Second + 1} {
		s.observe(d)
		s.SinkAcknowledged++
	}
	if s.LatencyHistogramMS["10"] != 1 || s.LatencyHistogramMS["25"] != 1 ||
		s.LatencyHistogramMS["50"] != 2 || s.LatencyHistogramMS["5000"] != 3 ||
		s.LatencyHistogramMS["overflow"] != 1 {
		t.Fatalf("histogram: %+v", s.LatencyHistogramMS)
	}
}

func TestFixedStatsSurfaceAndApprovedProfiles(t *testing.T) {
	production, err := selectProfile("production")
	if err != nil || production != (profile{256, 10000, 4, 50000, 500, 262144, 4, 8,
		2 * time.Second, 5 * time.Second, 10 * time.Second, 15 * time.Second}) {
		t.Fatalf("production constants: %+v / %v", production, err)
	}
	fixture := fixtureProfile(t)
	if fixture != (profile{2, 4, 1, 3, 2, 262144, 1, 2,
		200 * time.Millisecond, 500 * time.Millisecond, 500 * time.Millisecond, 15 * time.Second}) {
		t.Fatalf("fixture constants: %+v", fixture)
	}
	if _, err := selectProfile("other"); err == nil {
		t.Fatal("unsupported profile accepted")
	}
	sink := httptest.NewServer(http.HandlerFunc(ackHandler))
	defer sink.Close()
	p, app := startTestPipeline(t, fixture, sink.URL, nil)
	resp, err := app.Client().Get(app.URL + "/stats")
	if err != nil {
		t.Fatal(err)
	}
	data, err := io.ReadAll(resp.Body)
	resp.Body.Close()
	if err != nil || resp.StatusCode != 200 {
		t.Fatalf("/stats: %d / %v", resp.StatusCode, err)
	}
	fields, err := exactObject(data, "received", "activeIntake", "admittedToQueue", "queued",
		"inFlight", "pendingBatch", "pendingBatchEvents", "sending", "sendingEvents",
		"invalid", "payloadTooLarge", "duplicate", "capacityRejectedIntake", "capacityRejectedQueue",
		"drainRejected", "batched", "sinkAcknowledged", "sinkFailed", "drainDropped", "latencyHistogramMs")
	if err != nil {
		t.Fatal("stats schema:", err)
	}
	if _, err := exactObject(fields["latencyHistogramMs"],
		"10", "25", "50", "100", "250", "500", "1000", "2500", "5000", "overflow"); err != nil {
		t.Fatal("histogram schema:", err)
	}
	checkStats(t, p.snapshot(), fixture)
	for _, path := range []string{"/healthz", "/drain", "/release-workers"} {
		resp, err := app.Client().Get(app.URL + path)
		if err != nil {
			t.Fatal(err)
		}
		_, _ = io.Copy(io.Discard, resp.Body)
		resp.Body.Close()
		want := 404
		if path == "/healthz" {
			want = 200
		}
		if resp.StatusCode != want {
			t.Fatalf("%s status=%d want=%d", path, resp.StatusCode, want)
		}
	}
}
