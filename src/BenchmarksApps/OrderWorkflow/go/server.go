package main

import (
	"encoding/json"
	"io"
	"log"
	"net/http"
	"strings"
	"sync/atomic"
)

const maxBodyBytes = 16 << 10

// App holds all in-memory state and serves the HTTP contract.
type App struct {
	catalog *Catalog
	inv     *Inventory
	carts   *CartStore
	orders  *OrderStore
	report  *Reporter
	payment *PaymentClient
	stats   *Stats
	logger  *log.Logger
	ready   atomic.Bool
}

func NewApp(cfg Config, logger *log.Logger) *App {
	stats := &Stats{}
	catalog := NewCatalog(cfg.CatalogSize)
	return &App{
		catalog: catalog,
		inv:     NewInventory(catalog),
		carts:   NewCartStore(cfg.CartCapacity, stats),
		orders:  NewOrderStore(cfg.OrderCapacity, stats),
		report:  NewReporter(),
		payment: NewPaymentClient(cfg.AuthorizeURL),
		stats:   stats,
		logger:  logger,
	}
}

type cartJSON struct {
	CartID     int64  `json:"cartId"`
	CustomerID int64  `json:"customerId"`
	Region     string `json:"region"`
	Priced
}

type productJSON struct {
	*Product
	Available int64 `json:"available"`
}

type errorJSON struct {
	Error string `json:"error"`
}

type stockErrorJSON struct {
	Error      string  `json:"error"`
	ProductIDs []int64 `json:"productIds"`
}

type statsJSON struct {
	CartsCreated               int64 `json:"cartsCreated"`
	CartsEvicted               int64 `json:"cartsEvicted"`
	LiveCarts                  int64 `json:"liveCarts"`
	CheckoutsStarted           int64 `json:"checkoutsStarted"`
	CheckoutsInsufficientStock int64 `json:"checkoutsInsufficientStock"`
	OrdersConfirmed            int64 `json:"ordersConfirmed"`
	OrdersDeclined             int64 `json:"ordersDeclined"`
	OrdersPaymentFailed        int64 `json:"ordersPaymentFailed"`
	OrdersCancelled            int64 `json:"ordersCancelled"`
	OrdersEvicted              int64 `json:"ordersEvicted"`
	RetainedOrders             int64 `json:"retainedOrders"`
	CheckoutsInFlight          int64 `json:"checkoutsInFlight"`
	PaymentCalls               int64 `json:"paymentCalls"`
	UnitsReserved              int64 `json:"unitsReserved"`
}

func (a *App) writeJSON(w http.ResponseWriter, status int, v any) {
	data, err := json.Marshal(v)
	if err != nil {
		a.logger.Printf("error: encoding response: %v", err)
		w.WriteHeader(http.StatusInternalServerError)
		return
	}
	h := w.Header()
	h.Set("Content-Type", "application/json")
	h.Set("Cache-Control", "no-store")
	w.WriteHeader(status)
	w.Write(data)
}

func (a *App) writeError(w http.ResponseWriter, status int, code string) {
	a.writeJSON(w, status, errorJSON{code})
}

// readBody reads at most maxBodyBytes; ok is false when the body is larger.
func readBody(r *http.Request) ([]byte, bool) {
	if r.ContentLength > maxBodyBytes {
		return nil, false
	}
	data, err := io.ReadAll(io.LimitReader(r.Body, maxBodyBytes+1))
	if err != nil {
		return nil, len(data) <= maxBodyBytes
	}
	return data, len(data) <= maxBodyBytes
}

// pathID validates a path segment as an ID (see parseDecimal).
func pathID(seg string) (int64, bool) {
	return parseDecimal(seg, false)
}

type route struct {
	method  string
	handler func(w http.ResponseWriter, r *http.Request, segs []string, body []byte)
}

// match resolves a path to its route; nil means unknown path.
func (a *App) match(segs []string) *route {
	switch len(segs) {
	case 1:
		switch segs[0] {
		case "healthz":
			return &route{http.MethodGet, a.handleHealthz}
		case "products":
			return &route{http.MethodGet, a.handleSearch}
		case "carts":
			return &route{http.MethodPost, a.handleCreateCart}
		case "orders":
			return &route{http.MethodPost, a.handleCheckout}
		case "stats":
			return &route{http.MethodGet, a.handleStats}
		}
	case 2:
		if segs[1] == "" {
			return nil
		}
		switch segs[0] {
		case "products":
			return &route{http.MethodGet, a.handleGetProduct}
		case "carts":
			return &route{http.MethodGet, a.handleGetCart}
		case "orders":
			return &route{http.MethodGet, a.handleGetOrder}
		case "reports":
			if segs[1] == "sales" {
				return &route{http.MethodGet, a.handleReport}
			}
		}
	case 3:
		if segs[0] == "orders" && segs[1] != "" && segs[2] == "cancel" {
			return &route{http.MethodPost, a.handleCancel}
		}
	case 4:
		if segs[0] == "carts" && segs[1] != "" && segs[2] == "items" && segs[3] != "" {
			return &route{http.MethodPut, a.handleSetItem}
		}
	}
	return nil
}

func (a *App) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	path := r.URL.EscapedPath()
	if !strings.HasPrefix(path, "/") {
		w.WriteHeader(http.StatusNotFound)
		return
	}
	segs := strings.Split(path[1:], "/")
	rt := a.match(segs)
	if rt == nil {
		w.WriteHeader(http.StatusNotFound)
		return
	}
	if r.Method != rt.method {
		w.Header().Set("Allow", rt.method)
		w.WriteHeader(http.StatusMethodNotAllowed)
		return
	}
	body, ok := readBody(r)
	if !ok {
		a.writeError(w, http.StatusRequestEntityTooLarge, "payload_too_large")
		return
	}
	rt.handler(w, r, segs, body)
}

func (a *App) handleHealthz(w http.ResponseWriter, _ *http.Request, _ []string, _ []byte) {
	if !a.ready.Load() {
		w.WriteHeader(http.StatusServiceUnavailable)
		return
	}
	w.Header().Set("Content-Type", "text/plain")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(http.StatusOK)
	io.WriteString(w, "ready")
}

func (a *App) handleSearch(w http.ResponseWriter, r *http.Request, _ []string, _ []byte) {
	q, err := parseSearchQuery(r.URL.RawQuery)
	if err != nil {
		a.writeError(w, http.StatusBadRequest, "invalid_query")
		return
	}
	a.writeJSON(w, http.StatusOK, a.catalog.Search(q))
}

func (a *App) handleGetProduct(w http.ResponseWriter, _ *http.Request, segs []string, _ []byte) {
	id, ok := pathID(segs[1])
	p := a.catalog.Product(id)
	if !ok || p == nil {
		a.writeError(w, http.StatusNotFound, "product_not_found")
		return
	}
	a.writeJSON(w, http.StatusOK, productJSON{p, a.inv.Available(id)})
}

func (a *App) cartResponse(c cartSnapshot) cartJSON {
	return cartJSON{c.id, c.customerID, c.region, price(a.catalog, c.lines, c.region, nil)}
}

func (a *App) handleCreateCart(w http.ResponseWriter, _ *http.Request, _ []string, body []byte) {
	m, ok := decodeObject(body)
	var customerID int64
	var region string
	if ok {
		customerID, ok = jsonIntInRange(m, "customerId", 1, 1000000)
	}
	if ok {
		region, ok = jsonString(m["region"])
		_, known := regionTaxBps[region]
		ok = ok && known
	}
	if !ok {
		a.writeError(w, http.StatusBadRequest, "invalid_request")
		return
	}
	a.writeJSON(w, http.StatusCreated, a.cartResponse(a.carts.Create(customerID, region)))
}

func (a *App) handleGetCart(w http.ResponseWriter, _ *http.Request, segs []string, _ []byte) {
	id, ok := pathID(segs[1])
	var c cartSnapshot
	if ok {
		c, ok = a.carts.Get(id)
	}
	if !ok {
		a.writeError(w, http.StatusNotFound, "cart_not_found")
		return
	}
	a.writeJSON(w, http.StatusOK, a.cartResponse(c))
}

func (a *App) handleSetItem(w http.ResponseWriter, _ *http.Request, segs []string, body []byte) {
	cartID, ok := pathID(segs[1])
	if !ok {
		a.writeError(w, http.StatusNotFound, "cart_not_found")
		return
	}
	productID, ok := pathID(segs[3])
	if !ok {
		a.writeError(w, http.StatusNotFound, "product_not_found")
		return
	}
	m, ok := decodeObject(body)
	var quantity int64
	if ok {
		quantity, ok = jsonIntInRange(m, "quantity", 0, 99)
	}
	if !ok {
		a.writeError(w, http.StatusBadRequest, "invalid_request")
		return
	}
	c, err := a.carts.SetItem(cartID, productID, quantity, a.catalog.Product(productID) != nil)
	switch err {
	case nil:
		a.writeJSON(w, http.StatusOK, a.cartResponse(c))
	case errCartLineLimit:
		a.writeError(w, http.StatusUnprocessableEntity, err.Error())
	default:
		a.writeError(w, http.StatusNotFound, err.Error())
	}
}

func (a *App) handleCheckout(w http.ResponseWriter, r *http.Request, _ []string, body []byte) {
	m, ok := decodeObject(body)
	var cartID int64
	var coupon *string
	if ok {
		cartID, ok = jsonIntInRange(m, "cartId", 1, maxJSONSafeInt)
	}
	if raw, present := m["couponCode"]; ok && present && !isNull(raw) {
		var code string
		code, ok = jsonString(raw)
		coupon = &code
	}
	if !ok {
		a.writeError(w, http.StatusBadRequest, "invalid_request")
		return
	}
	c, found := a.carts.Get(cartID)
	switch {
	case !found:
		a.writeError(w, http.StatusNotFound, "cart_not_found")
		return
	case len(c.lines) == 0:
		a.writeError(w, http.StatusUnprocessableEntity, "empty_cart")
		return
	case coupon != nil && !knownCoupons[*coupon]:
		a.writeError(w, http.StatusUnprocessableEntity, "unknown_coupon")
		return
	}
	priced := price(a.catalog, c.lines, c.region, coupon)

	a.stats.CheckoutsStarted.Add(1)
	a.stats.CheckoutsInFlight.Add(1)
	defer a.stats.CheckoutsInFlight.Add(-1)
	if short := a.inv.Reserve(c.lines); short != nil {
		a.stats.CheckoutsInsufficientStock.Add(1)
		a.writeJSON(w, http.StatusConflict, stockErrorJSON{"insufficient_stock", short})
		return
	}

	order := &Order{
		OrderID:    a.orders.NextID(),
		CustomerID: c.customerID,
		Region:     c.region,
		Priced:     priced,
	}
	a.stats.PaymentCalls.Add(1)
	outcome, authID := a.payment.Authorize(r.Context(), order.OrderID, order.CustomerID, priced.TotalCents)

	var status int
	switch outcome {
	case paymentApproved:
		a.inv.Commit(c.lines)
		a.report.Apply(a.catalog, priced.Lines, 1)
		order.Status, order.AuthorizationID = statusConfirmed, &authID
		a.carts.Delete(cartID)
		a.stats.OrdersConfirmed.Add(1)
		status = http.StatusCreated
	case paymentDeclined:
		a.inv.Release(c.lines)
		order.Status = statusPaymentDeclined
		a.stats.OrdersDeclined.Add(1)
		status = http.StatusPaymentRequired
	default:
		a.inv.Release(c.lines)
		order.Status = statusPaymentFailed
		a.stats.OrdersPaymentFailed.Add(1)
		status = http.StatusBadGateway
	}
	resp := *order // the stored order may be cancelled concurrently once inserted
	a.orders.Insert(order)
	a.writeJSON(w, status, resp)
}

func (a *App) handleGetOrder(w http.ResponseWriter, _ *http.Request, segs []string, _ []byte) {
	id, ok := pathID(segs[1])
	var o Order
	if ok {
		o, ok = a.orders.Get(id)
	}
	if !ok {
		a.writeError(w, http.StatusNotFound, "order_not_found")
		return
	}
	a.writeJSON(w, http.StatusOK, o)
}

func (a *App) handleCancel(w http.ResponseWriter, _ *http.Request, segs []string, _ []byte) {
	id, ok := pathID(segs[1])
	if !ok {
		a.writeError(w, http.StatusNotFound, "order_not_found")
		return
	}
	o, err := a.orders.Cancel(id)
	switch err {
	case nil:
	case errInvalidState:
		a.writeError(w, http.StatusConflict, err.Error())
		return
	default:
		a.writeError(w, http.StatusNotFound, err.Error())
		return
	}
	lines := make([]cartLine, len(o.Lines))
	for i, l := range o.Lines {
		lines[i] = cartLine{l.ProductID, l.Quantity}
	}
	a.inv.Restock(lines)
	a.report.Apply(a.catalog, o.Lines, -1)
	a.stats.OrdersCancelled.Add(1)
	a.writeJSON(w, http.StatusOK, o)
}

func (a *App) handleReport(w http.ResponseWriter, _ *http.Request, _ []string, _ []byte) {
	a.writeJSON(w, http.StatusOK, a.report.Snapshot())
}

func (a *App) handleStats(w http.ResponseWriter, _ *http.Request, _ []string, _ []byte) {
	s := a.stats
	a.writeJSON(w, http.StatusOK, statsJSON{
		CartsCreated:               s.CartsCreated.Load(),
		CartsEvicted:               s.CartsEvicted.Load(),
		LiveCarts:                  a.carts.Live(),
		CheckoutsStarted:           s.CheckoutsStarted.Load(),
		CheckoutsInsufficientStock: s.CheckoutsInsufficientStock.Load(),
		OrdersConfirmed:            s.OrdersConfirmed.Load(),
		OrdersDeclined:             s.OrdersDeclined.Load(),
		OrdersPaymentFailed:        s.OrdersPaymentFailed.Load(),
		OrdersCancelled:            s.OrdersCancelled.Load(),
		OrdersEvicted:              s.OrdersEvicted.Load(),
		RetainedOrders:             a.orders.Retained(),
		CheckoutsInFlight:          max(s.CheckoutsInFlight.Load(), 0),
		PaymentCalls:               s.PaymentCalls.Load(),
		UnitsReserved:              max(a.inv.unitsReserved.Load(), 0),
	})
}
