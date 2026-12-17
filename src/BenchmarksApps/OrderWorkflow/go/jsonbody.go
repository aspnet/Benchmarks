package main

import (
	"bytes"
	"encoding/json"
	"strconv"
)

// decodeObject parses data as exactly one JSON object and returns its raw
// members. Duplicate keys resolve to the last occurrence.
func decodeObject(data []byte) (map[string]json.RawMessage, bool) {
	trimmed := bytes.TrimLeft(data, " \t\r\n")
	if len(trimmed) == 0 || trimmed[0] != '{' {
		return nil, false
	}
	var m map[string]json.RawMessage
	if err := json.Unmarshal(data, &m); err != nil {
		return nil, false
	}
	return m, true
}

func isNull(raw json.RawMessage) bool {
	return string(raw) == "null"
}

// jsonInt accepts a JSON number written as an integer (no fraction or
// exponent) that fits in int64.
func jsonInt(raw json.RawMessage) (int64, bool) {
	s := string(raw)
	if s == "" {
		return 0, false
	}
	digits := s
	if digits[0] == '-' {
		digits = digits[1:]
	}
	if digits == "" || (digits[0] == '0' && len(digits) > 1) {
		return 0, false
	}
	for i := 0; i < len(digits); i++ {
		if digits[i] < '0' || digits[i] > '9' {
			return 0, false
		}
	}
	n, err := strconv.ParseInt(s, 10, 64)
	return n, err == nil
}

// jsonIntInRange reads a required integer member within [lo, hi].
func jsonIntInRange(m map[string]json.RawMessage, key string, lo, hi int64) (int64, bool) {
	raw, ok := m[key]
	if !ok {
		return 0, false
	}
	n, ok := jsonInt(raw)
	if !ok || n < lo || n > hi {
		return 0, false
	}
	return n, true
}

// jsonString decodes a JSON string value (not null, not another type).
func jsonString(raw json.RawMessage) (string, bool) {
	if len(raw) == 0 || raw[0] != '"' {
		return "", false
	}
	var s string
	if err := json.Unmarshal(raw, &s); err != nil {
		return "", false
	}
	return s, true
}
