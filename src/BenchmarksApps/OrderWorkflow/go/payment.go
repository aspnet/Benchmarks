package main

import (
	"bytes"
	"context"
	"encoding/json"
	"io"
	"net"
	"net/http"
	"time"
)

type paymentOutcome int

const (
	paymentApproved paymentOutcome = iota
	paymentDeclined
	paymentFailed
)

const paymentTimeout = 2000 * time.Millisecond

// PaymentClient calls the external payment service over pooled HTTP/1.1
// connections. It never retries.
type PaymentClient struct {
	authorizeURL string
	client       *http.Client
}

func NewPaymentClient(authorizeURL string) *PaymentClient {
	transport := &http.Transport{
		Proxy:               nil,
		DialContext:         (&net.Dialer{Timeout: paymentTimeout, KeepAlive: 30 * time.Second}).DialContext,
		ForceAttemptHTTP2:   false,
		MaxIdleConns:        1024,
		MaxIdleConnsPerHost: 1024,
		IdleConnTimeout:     90 * time.Second,
		DisableCompression:  true,
	}
	return &PaymentClient{
		authorizeURL: authorizeURL,
		client:       &http.Client{Transport: transport, Timeout: paymentTimeout},
	}
}

type authorizeRequest struct {
	OrderID     int64 `json:"orderId"`
	CustomerID  int64 `json:"customerId"`
	AmountCents int64 `json:"amountCents"`
}

// Authorize returns the outcome and, when approved, the authorization ID.
func (p *PaymentClient) Authorize(ctx context.Context, orderID, customerID, amount int64) (paymentOutcome, string) {
	body, _ := json.Marshal(authorizeRequest{orderID, customerID, amount})
	// The payment call must complete (or time out) even if the client
	// disconnects, so inventory and order state stay consistent.
	ctx = context.WithoutCancel(ctx)
	req, err := http.NewRequestWithContext(ctx, http.MethodPost, p.authorizeURL, bytes.NewReader(body))
	if err != nil {
		return paymentFailed, ""
	}
	req.Header.Set("Content-Type", "application/json")
	resp, err := p.client.Do(req)
	if err != nil {
		return paymentFailed, ""
	}
	defer resp.Body.Close()
	data, err := io.ReadAll(io.LimitReader(resp.Body, 64<<10))
	if err != nil || resp.StatusCode != http.StatusOK {
		return paymentFailed, ""
	}
	return parseAuthorizeResponse(data, orderID)
}

func parseAuthorizeResponse(data []byte, orderID int64) (paymentOutcome, string) {
	raw, ok := decodeObject(data)
	if !ok {
		return paymentFailed, ""
	}
	gotID, ok := jsonInt(raw["orderId"])
	if !ok || gotID != orderID {
		return paymentFailed, ""
	}
	var approved bool
	if r, present := raw["approved"]; !present || json.Unmarshal(r, &approved) != nil || isNull(r) {
		return paymentFailed, ""
	}
	authRaw, present := raw["authorizationId"]
	authNull := !present || isNull(authRaw)
	if !approved {
		if !authNull {
			return paymentFailed, ""
		}
		return paymentDeclined, ""
	}
	var auth string
	if authNull || authRaw[0] != '"' || json.Unmarshal(authRaw, &auth) != nil || auth == "" {
		return paymentFailed, ""
	}
	return paymentApproved, auth
}
