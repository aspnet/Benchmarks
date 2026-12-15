package main

import (
	"container/heap"
	"errors"
	"slices"
	"sync"
	"sync/atomic"
)

var (
	errCartNotFound    = errors.New("cart_not_found")
	errProductNotFound = errors.New("product_not_found")
	errOrderNotFound   = errors.New("order_not_found")
	errCartLineLimit   = errors.New("cart_line_limit")
	errInvalidState    = errors.New("invalid_state")
)

const maxCartLines = 20

// Stats holds the /stats counters. Gauges are kept elsewhere or derived.
type Stats struct {
	CartsCreated               atomic.Int64
	CartsEvicted               atomic.Int64
	CheckoutsStarted           atomic.Int64
	CheckoutsInsufficientStock atomic.Int64
	OrdersConfirmed            atomic.Int64
	OrdersDeclined             atomic.Int64
	OrdersPaymentFailed        atomic.Int64
	OrdersCancelled            atomic.Int64
	OrdersEvicted              atomic.Int64
	CheckoutsInFlight          atomic.Int64
	PaymentCalls               atomic.Int64
}

// ---- Inventory ----

type stockCell struct {
	mu       sync.Mutex
	onHand   int64
	reserved int64
}

// Inventory keeps one lock per product so operations on different products
// never contend, and multi-product reservations lock in ascending ID order.
type Inventory struct {
	cells         []stockCell // cells[id-1]
	unitsReserved atomic.Int64
}

func NewInventory(c *Catalog) *Inventory {
	inv := &Inventory{cells: make([]stockCell, len(c.products))}
	for i := range c.products {
		inv.cells[i].onHand = c.products[i].initialStock
	}
	return inv
}

func (inv *Inventory) Available(id int64) int64 {
	cell := &inv.cells[id-1]
	cell.mu.Lock()
	defer cell.mu.Unlock()
	return cell.onHand - cell.reserved
}

// Reserve reserves every line or nothing. lines must be sorted by productId
// with unique IDs. It returns the IDs of products with insufficient stock.
func (inv *Inventory) Reserve(lines []cartLine) []int64 {
	for _, l := range lines {
		inv.cells[l.productID-1].mu.Lock()
	}
	var short []int64
	for _, l := range lines {
		cell := &inv.cells[l.productID-1]
		if l.quantity > cell.onHand-cell.reserved {
			short = append(short, l.productID)
		}
	}
	var units int64
	if short == nil {
		for _, l := range lines {
			inv.cells[l.productID-1].reserved += l.quantity
			units += l.quantity
		}
		inv.unitsReserved.Add(units)
	}
	for i := len(lines) - 1; i >= 0; i-- {
		inv.cells[lines[i].productID-1].mu.Unlock()
	}
	return short
}

// Commit consumes previously reserved stock.
func (inv *Inventory) Commit(lines []cartLine) {
	for _, l := range lines {
		cell := &inv.cells[l.productID-1]
		cell.mu.Lock()
		cell.onHand -= l.quantity
		cell.reserved -= l.quantity
		cell.mu.Unlock()
		inv.unitsReserved.Add(-l.quantity)
	}
}

// Release returns previously reserved stock to availability.
func (inv *Inventory) Release(lines []cartLine) {
	for _, l := range lines {
		cell := &inv.cells[l.productID-1]
		cell.mu.Lock()
		cell.reserved -= l.quantity
		cell.mu.Unlock()
		inv.unitsReserved.Add(-l.quantity)
	}
}

// Restock adds quantities back to onHand (order cancellation).
func (inv *Inventory) Restock(lines []cartLine) {
	for _, l := range lines {
		cell := &inv.cells[l.productID-1]
		cell.mu.Lock()
		cell.onHand += l.quantity
		cell.mu.Unlock()
	}
}

// ---- Carts (LRU) ----

type cart struct {
	id         int64
	customerID int64
	region     string
	lines      []cartLine // sorted by productId
	prev, next *cart
}

// cartSnapshot is an immutable copy taken under the store lock.
type cartSnapshot struct {
	id         int64
	customerID int64
	region     string
	lines      []cartLine
}

type CartStore struct {
	mu       sync.Mutex
	capacity int
	nextID   int64
	carts    map[int64]*cart
	head     cart // sentinel: head.next is most recently used
	stats    *Stats
}

func NewCartStore(capacity int, stats *Stats) *CartStore {
	s := &CartStore{capacity: capacity, carts: make(map[int64]*cart), stats: stats}
	s.head.next, s.head.prev = &s.head, &s.head
	return s
}

func (s *CartStore) unlink(c *cart) {
	c.prev.next, c.next.prev = c.next, c.prev
}

func (s *CartStore) pushFront(c *cart) {
	c.prev, c.next = &s.head, s.head.next
	s.head.next.prev = c
	s.head.next = c
}

func (s *CartStore) touch(c *cart) {
	s.unlink(c)
	s.pushFront(c)
}

func (c *cart) snapshot() cartSnapshot {
	return cartSnapshot{id: c.id, customerID: c.customerID, region: c.region, lines: slices.Clone(c.lines)}
}

func (s *CartStore) Create(customerID int64, region string) cartSnapshot {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.nextID++
	c := &cart{id: s.nextID, customerID: customerID, region: region}
	s.carts[c.id] = c
	s.pushFront(c)
	s.stats.CartsCreated.Add(1)
	for len(s.carts) > s.capacity {
		lru := s.head.prev
		s.unlink(lru)
		delete(s.carts, lru.id)
		s.stats.CartsEvicted.Add(1)
	}
	return c.snapshot()
}

func (s *CartStore) Get(id int64) (cartSnapshot, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	c, ok := s.carts[id]
	if !ok {
		return cartSnapshot{}, false
	}
	s.touch(c)
	return c.snapshot(), true
}

// SetItem sets (or with quantity 0 removes) a line. productExists is checked
// only after the cart is found so that cart_not_found takes precedence.
func (s *CartStore) SetItem(id, productID, quantity int64, productExists bool) (cartSnapshot, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	c, ok := s.carts[id]
	if !ok {
		return cartSnapshot{}, errCartNotFound
	}
	s.touch(c)
	if !productExists {
		return cartSnapshot{}, errProductNotFound
	}
	idx, found := slices.BinarySearchFunc(c.lines, productID, func(l cartLine, t int64) int {
		switch {
		case l.productID < t:
			return -1
		case l.productID > t:
			return 1
		}
		return 0
	})
	switch {
	case quantity == 0:
		if found {
			c.lines = slices.Delete(c.lines, idx, idx+1)
		}
	case found:
		c.lines[idx].quantity = quantity
	case len(c.lines) >= maxCartLines:
		return cartSnapshot{}, errCartLineLimit
	default:
		c.lines = slices.Insert(c.lines, idx, cartLine{productID, quantity})
	}
	return c.snapshot(), nil
}

func (s *CartStore) Delete(id int64) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if c, ok := s.carts[id]; ok {
		s.unlink(c)
		delete(s.carts, id)
	}
}

func (s *CartStore) Live() int64 {
	s.mu.Lock()
	defer s.mu.Unlock()
	return int64(len(s.carts))
}

// ---- Orders ----

const (
	statusConfirmed       = "CONFIRMED"
	statusPaymentDeclined = "PAYMENT_DECLINED"
	statusPaymentFailed   = "PAYMENT_FAILED"
	statusCancelled       = "CANCELLED"
)

type Order struct {
	OrderID         int64   `json:"orderId"`
	CustomerID      int64   `json:"customerId"`
	Region          string  `json:"region"`
	Status          string  `json:"status"`
	AuthorizationID *string `json:"authorizationId"`
	Priced
}

type idHeap []int64

func (h idHeap) Len() int           { return len(h) }
func (h idHeap) Less(i, j int) bool { return h[i] < h[j] }
func (h idHeap) Swap(i, j int)      { h[i], h[j] = h[j], h[i] }
func (h *idHeap) Push(x any)        { *h = append(*h, x.(int64)) }
func (h *idHeap) Pop() any {
	old := *h
	x := old[len(old)-1]
	*h = old[:len(old)-1]
	return x
}

// OrderStore retains the newest `capacity` orders by orderId. Stored orders
// are never mutated except for Status, which is guarded by mu.
type OrderStore struct {
	mu       sync.Mutex
	capacity int
	nextID   atomic.Int64
	orders   map[int64]*Order
	ids      idHeap
	stats    *Stats
}

func NewOrderStore(capacity int, stats *Stats) *OrderStore {
	return &OrderStore{capacity: capacity, orders: make(map[int64]*Order), stats: stats}
}

func (s *OrderStore) NextID() int64 { return s.nextID.Add(1) }

func (s *OrderStore) Insert(o *Order) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.orders[o.OrderID] = o
	heap.Push(&s.ids, o.OrderID)
	for len(s.orders) > s.capacity {
		id := heap.Pop(&s.ids).(int64)
		delete(s.orders, id)
		s.stats.OrdersEvicted.Add(1)
	}
}

func (s *OrderStore) Get(id int64) (Order, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	o, ok := s.orders[id]
	if !ok {
		return Order{}, false
	}
	return *o, true
}

// Cancel transitions a CONFIRMED order to CANCELLED exactly once.
func (s *OrderStore) Cancel(id int64) (Order, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	o, ok := s.orders[id]
	if !ok {
		return Order{}, errOrderNotFound
	}
	if o.Status != statusConfirmed {
		return Order{}, errInvalidState
	}
	o.Status = statusCancelled
	return *o, nil
}

func (s *OrderStore) Retained() int64 {
	s.mu.Lock()
	defer s.mu.Unlock()
	return int64(len(s.orders))
}

// ---- Sales report ----

type reportRow struct {
	CategoryID      int64 `json:"categoryId"`
	ConfirmedOrders int64 `json:"confirmedOrders"`
	Units           int64 `json:"units"`
	NetCents        int64 `json:"netCents"`
}

type reportTotals struct {
	ConfirmedOrders int64 `json:"confirmedOrders"`
	Units           int64 `json:"units"`
	NetCents        int64 `json:"netCents"`
}

type SalesReport struct {
	Categories []reportRow  `json:"categories"`
	Totals     reportTotals `json:"totals"`
}

type Reporter struct {
	mu     sync.Mutex
	rows   [numCategories]reportRow
	totals reportTotals
}

func NewReporter() *Reporter {
	r := &Reporter{}
	for i := range r.rows {
		r.rows[i].CategoryID = int64(i + 1)
	}
	return r
}

// Apply adds (sign=1) or removes (sign=-1) a confirmed order's contribution.
func (r *Reporter) Apply(c *Catalog, lines []PricedLine, sign int64) {
	var present [numCategories]bool
	r.mu.Lock()
	defer r.mu.Unlock()
	for _, l := range lines {
		ci := c.Product(l.ProductID).CategoryID - 1
		row := &r.rows[ci]
		if !present[ci] {
			present[ci] = true
			row.ConfirmedOrders += sign
		}
		row.Units += sign * l.Quantity
		row.NetCents += sign * l.NetCents
		r.totals.Units += sign * l.Quantity
		r.totals.NetCents += sign * l.NetCents
	}
	r.totals.ConfirmedOrders += sign
}

func (r *Reporter) Snapshot() SalesReport {
	r.mu.Lock()
	defer r.mu.Unlock()
	return SalesReport{Categories: slices.Clone(r.rows[:]), Totals: r.totals}
}
