package main

import (
	"fmt"
	"net/url"
	"strconv"
	"strings"
)

type Config struct {
	Port          int
	AuthorizeURL  string // PAYMENT_URL with "/authorize" appended
	CatalogSize   int
	CartCapacity  int
	OrderCapacity int
}

// LoadConfig reads configuration through lookup (os.LookupEnv in production).
// A variable that is set must be valid, even when empty.
func LoadConfig(lookup func(string) (string, bool)) (Config, error) {
	var cfg Config
	var err error
	if cfg.Port, err = intVar(lookup, "PORT", 8080, 1, 65535); err != nil {
		return cfg, err
	}
	if cfg.CatalogSize, err = intVar(lookup, "CATALOG_SIZE", 100000, 1, 999999); err != nil {
		return cfg, err
	}
	if cfg.CartCapacity, err = intVar(lookup, "CART_CAPACITY", 50000, 1, 10000000); err != nil {
		return cfg, err
	}
	if cfg.OrderCapacity, err = intVar(lookup, "ORDER_CAPACITY", 100000, 1, 10000000); err != nil {
		return cfg, err
	}
	raw, ok := lookup("PAYMENT_URL")
	if !ok || raw == "" {
		return cfg, fmt.Errorf("PAYMENT_URL is required")
	}
	if cfg.AuthorizeURL, err = authorizeURL(raw); err != nil {
		return cfg, err
	}
	return cfg, nil
}

func intVar(lookup func(string) (string, bool), name string, def, lo, hi int) (int, error) {
	raw, ok := lookup(name)
	if !ok {
		return def, nil
	}
	n, err := strconv.Atoi(raw)
	if err != nil || raw[0] == '+' || raw[0] == '-' || n < lo || n > hi {
		return 0, fmt.Errorf("%s must be an integer in %d..%d, got %q", name, lo, hi, raw)
	}
	return n, nil
}

func authorizeURL(raw string) (string, error) {
	u, err := url.Parse(raw)
	switch {
	case err != nil:
		return "", fmt.Errorf("PAYMENT_URL is not a valid URL: %v", err)
	case !strings.HasPrefix(raw, "http://") || u.Scheme != "http":
		return "", fmt.Errorf("PAYMENT_URL must be an absolute http:// URL, got %q", raw)
	case u.Host == "" || u.Hostname() == "":
		return "", fmt.Errorf("PAYMENT_URL must include a host, got %q", raw)
	case strings.ContainsAny(raw, "?#"):
		return "", fmt.Errorf("PAYMENT_URL must not contain a query string or fragment, got %q", raw)
	}
	return strings.TrimSuffix(raw, "/") + "/authorize", nil
}
