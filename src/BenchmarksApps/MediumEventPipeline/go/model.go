package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"strconv"
	"strings"
	"time"
)

const maxBody = 16384

type profile struct {
	intake, queue, workers, dedup, records, bytes, senders, ready int
	flush, timeout, drain, bodyReadTimeout                        time.Duration
}

func selectProfile(name string) (profile, error) {
	switch name {
	case "production":
		return profile{256, 10000, 4, 50000, 500, 262144, 4, 8,
			2 * time.Second, 5 * time.Second, 10 * time.Second, 15 * time.Second}, nil
	case "fixture":
		return profile{2, 4, 1, 3, 2, 262144, 1, 2,
			200 * time.Millisecond, 500 * time.Millisecond, 500 * time.Millisecond, 15 * time.Second}, nil
	default:
		return profile{}, errors.New("profile must be production or fixture")
	}
}

type lookupEntry struct {
	category   string
	multiplier int64
}

func fixedLookup() map[string]lookupEntry {
	return map[string]lookupEntry{
		"sensor-01":  {"temperature", 1500},
		"sensor-02":  {"humidity", 800},
		"sensor-03":  {"pressure", 2000},
		"counter-01": {"requests", 1000},
		"counter-02": {"errors", 10000},
	}
}

type event struct {
	EventID     string `json:"eventId"`
	Source      string `json:"source"`
	Kind        string `json:"kind"`
	ValueMilli  int64  `json:"valueMilli"`
	OccurredUTC string `json:"occurredUtc"`
}

type outputRecord struct {
	EventID            string `json:"eventId"`
	Source             string `json:"source"`
	Kind               string `json:"kind"`
	Category           string `json:"category"`
	Bucket             string `json:"bucket"`
	EnrichedValueMilli int64  `json:"enrichedValueMilli"`
	OccurredUTC        string `json:"occurredUtc"`
	ProcessedUTC       string `json:"processedUtc"`
}

// Token-level keys avoid encoding/json's case-insensitive struct matching and
// prevent ambiguous duplicate fields in both requests and acknowledgments.
func exactObject(data []byte, keys ...string) (map[string]json.RawMessage, error) {
	d := json.NewDecoder(bytes.NewReader(data))
	t, err := d.Token()
	if err != nil || t != json.Delim('{') {
		return nil, errors.New("expected one JSON object")
	}
	result := make(map[string]json.RawMessage, len(keys))
	allowed := make(map[string]bool, len(keys))
	for _, k := range keys {
		allowed[k] = true
	}
	for d.More() {
		token, err := d.Token()
		if err != nil {
			return nil, err
		}
		key, ok := token.(string)
		if !ok || !allowed[key] {
			return nil, errors.New("unrecognized field")
		}
		if _, exists := result[key]; exists {
			return nil, errors.New("duplicate field")
		}
		var raw json.RawMessage
		if err := d.Decode(&raw); err != nil {
			return nil, err
		}
		result[key] = raw
	}
	if _, err := d.Token(); err != nil {
		return nil, err
	}
	if len(result) != len(keys) {
		return nil, errors.New("missing required field")
	}
	if _, err := d.Token(); err != io.EOF {
		return nil, errors.New("trailing JSON content")
	}
	return result, nil
}

func jsonString(raw json.RawMessage) (string, error) {
	if len(raw) == 0 || raw[0] != '"' {
		return "", errors.New("expected string")
	}
	var value string
	err := json.Unmarshal(raw, &value)
	return value, err
}

func integer(raw json.RawMessage) (int64, error) {
	// ParseInt rejects decimals, exponents, booleans, strings, and null.
	return strconv.ParseInt(string(raw), 10, 64)
}

func validUUID(s string) bool {
	if len(s) != 36 {
		return false
	}
	for i, c := range []byte(s) {
		if i == 8 || i == 13 || i == 18 || i == 23 {
			if c != '-' {
				return false
			}
		} else if !(c >= '0' && c <= '9' || c >= 'a' && c <= 'f' || c >= 'A' && c <= 'F') {
			return false
		}
	}
	return true
}

func utcTimestamp(s string) bool {
	// Go's parser also accepts commas and one-digit hours; RFC3339 does not.
	if len(s) < 20 || s[4] != '-' || s[7] != '-' || (s[10] != 'T' && s[10] != 't') ||
		s[13] != ':' || s[16] != ':' || s[len(s)-1] != 'Z' {
		return false
	}
	for _, i := range []int{0, 1, 2, 3, 5, 6, 8, 9, 11, 12, 14, 15, 17, 18} {
		if s[i] < '0' || s[i] > '9' {
			return false
		}
	}
	if len(s) > 20 {
		if s[19] != '.' || len(s) < 22 {
			return false
		}
		for i := 20; i < len(s)-1; i++ {
			if s[i] < '0' || s[i] > '9' {
				return false
			}
		}
	}
	if s[10] == 't' {
		s = s[:10] + "T" + s[11:]
	}
	_, err := time.Parse(time.RFC3339Nano, s)
	return err == nil
}

func decodeEvent(data []byte, lookup map[string]lookupEntry) (event, error) {
	raw, err := exactObject(data, "eventId", "source", "kind", "valueMilli", "occurredUtc")
	if err != nil {
		return event{}, err
	}
	var e event
	fields := []struct {
		name string
		dest *string
	}{
		{"eventId", &e.EventID}, {"source", &e.Source},
		{"kind", &e.Kind}, {"occurredUtc", &e.OccurredUTC},
	}
	for _, f := range fields {
		*f.dest, err = jsonString(raw[f.name])
		if err != nil {
			return event{}, fmt.Errorf("%s must be a string", f.name)
		}
	}
	if !validUUID(e.EventID) {
		return event{}, errors.New("invalid UUID text")
	}
	e.EventID = strings.ToLower(e.EventID)
	if _, ok := lookup[e.Source]; !ok {
		return event{}, errors.New("unknown source")
	}
	if e.Kind != "gauge" && e.Kind != "counter" {
		return event{}, errors.New("invalid kind")
	}
	e.ValueMilli, err = integer(raw["valueMilli"])
	if err != nil || e.ValueMilli < -1000000000000 || e.ValueMilli > 1000000000000 {
		return event{}, errors.New("valueMilli must be an integer in range")
	}
	if !utcTimestamp(e.OccurredUTC) {
		return event{}, errors.New("occurredUtc must be RFC3339 with literal Z")
	}
	return e, nil
}

func wallUTC() string {
	return time.Now().UTC().Format("2006-01-02T15:04:05.000000000Z")
}

func enrich(e event, entry lookupEntry) outputRecord {
	// The validated product is bounded by 10^16, safely inside int64.
	product := e.ValueMilli * entry.multiplier
	magnitude := product
	if magnitude < 0 {
		magnitude = -magnitude
	}
	value := magnitude / 1000
	if 2*(magnitude%1000) >= 1000 {
		value++
	}
	if product < 0 {
		value = -value
	}
	bucket := "low"
	if value >= 100000 {
		bucket = "high"
	} else if value >= 10000 {
		bucket = "medium"
	}
	return outputRecord{e.EventID, e.Source, e.Kind, entry.category, bucket,
		value, e.OccurredUTC, wallUTC()}
}

func validACK(body []byte, id string, count int) bool {
	raw, err := exactObject(body, "batchId", "accepted", "recordCount")
	if err != nil || string(raw["accepted"]) != "true" {
		return false
	}
	actualID, err := jsonString(raw["batchId"])
	if err != nil || actualID != id {
		return false
	}
	actualCount, err := integer(raw["recordCount"])
	return err == nil && actualCount == int64(count)
}

type stats struct {
	Received               int64            `json:"received"`
	ActiveIntake           int64            `json:"activeIntake"`
	AdmittedToQueue        int64            `json:"admittedToQueue"`
	Queued                 int64            `json:"queued"`
	InFlight               int64            `json:"inFlight"`
	PendingBatch           int64            `json:"pendingBatch"`
	PendingBatchEvents     int64            `json:"pendingBatchEvents"`
	Sending                int64            `json:"sending"`
	SendingEvents          int64            `json:"sendingEvents"`
	Invalid                int64            `json:"invalid"`
	PayloadTooLarge        int64            `json:"payloadTooLarge"`
	Duplicate              int64            `json:"duplicate"`
	CapacityRejectedIntake int64            `json:"capacityRejectedIntake"`
	CapacityRejectedQueue  int64            `json:"capacityRejectedQueue"`
	DrainRejected          int64            `json:"drainRejected"`
	Batched                int64            `json:"batched"`
	SinkAcknowledged       int64            `json:"sinkAcknowledged"`
	SinkFailed             int64            `json:"sinkFailed"`
	DrainDropped           int64            `json:"drainDropped"`
	LatencyHistogramMS     map[string]int64 `json:"latencyHistogramMs"`
}

var latencyBounds = [...]int64{10, 25, 50, 100, 250, 500, 1000, 2500, 5000}

func newStats() stats {
	s := stats{LatencyHistogramMS: map[string]int64{"overflow": 0}}
	for _, bound := range latencyBounds {
		s.LatencyHistogramMS[strconv.FormatInt(bound, 10)] = 0
	}
	return s
}

func (s *stats) observe(elapsed time.Duration) {
	for _, bound := range latencyBounds {
		if elapsed <= time.Duration(bound)*time.Millisecond {
			s.LatencyHistogramMS[strconv.FormatInt(bound, 10)]++
		}
	}
	if elapsed > 5*time.Second {
		s.LatencyHistogramMS["overflow"]++
	}
}
