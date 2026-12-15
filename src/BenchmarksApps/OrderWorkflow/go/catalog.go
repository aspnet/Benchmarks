package main

import (
	"fmt"
	"sort"
	"strings"
)

const (
	catalogSeed   uint64 = 0x4C41524745563101
	catalogGamma  uint64 = 0x9E3779B97F4A7C15
	numCategories        = 24
)

var (
	adjectives = [16]string{"Compact", "Classic", "Rugged", "Smart", "Deluxe", "Portable", "Modern", "Vintage", "Ultra", "Eco", "Pro", "Essential", "Premium", "Mini", "Heavy", "Swift"}
	materials  = [16]string{"Steel", "Oak", "Cotton", "Leather", "Glass", "Bamboo", "Copper", "Ceramic", "Wool", "Carbon", "Linen", "Marble", "Nylon", "Granite", "Silk", "Titanium"}
	nouns      = [16]string{"Lamp", "Chair", "Kettle", "Backpack", "Desk", "Speaker", "Jacket", "Bottle", "Clock", "Blender", "Tent", "Mirror", "Shelf", "Camera", "Bicycle", "Rug"}

	// Indexed by categoryId-1.
	categoryDiscountPercent = [numCategories]int64{0, 5, 10, 0, 15, 0, 5, 20, 0, 10, 0, 5, 0, 15, 0, 10, 5, 0, 20, 0, 10, 0, 5, 0}

	regionTaxBps = map[string]int64{"R1": 0, "R2": 500, "R3": 625, "R4": 725, "R5": 800, "R6": 875, "R7": 950, "R8": 1025}
)

func mix64(z uint64) uint64 {
	z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9
	z = (z ^ (z >> 27)) * 0x94D049BB133111EB
	return z ^ (z >> 31)
}

func catalogHash(i, f uint64) uint64 {
	return mix64(catalogSeed + (i*16+f)*catalogGamma)
}

// Product is the immutable catalog entry; its JSON form is the search item.
type Product struct {
	ID          int64  `json:"id"`
	SKU         string `json:"sku"`
	Name        string `json:"name"`
	CategoryID  int64  `json:"categoryId"`
	BrandID     int64  `json:"brandId"`
	PriceCents  int64  `json:"priceCents"`
	WeightGrams int64  `json:"weightGrams"`

	initialStock int64
	words        [3]uint8 // indexes into adjectives, materials, nouns
}

func generateProduct(i uint64) Product {
	h1, h2, h3, h4 := catalogHash(i, 1), catalogHash(i, 2), catalogHash(i, 3), catalogHash(i, 4)
	p := Product{
		ID:          int64(i),
		SKU:         fmt.Sprintf("SKU-%06d", i),
		CategoryID:  int64(h2%24 + 1),
		BrandID:     int64((h2>>16)%48 + 1),
		PriceCents:  int64(199 + h3%9801),
		WeightGrams: int64(50 + (h3>>20)%4951),
		words:       [3]uint8{uint8(h1 % 16), uint8((h1 >> 8) % 16), uint8((h1 >> 16) % 16)},
	}
	p.Name = adjectives[p.words[0]] + " " + materials[p.words[1]] + " " + nouns[p.words[2]]
	if i%1000 != 0 {
		p.initialStock = int64(20000 + h4%30001)
	}
	return p
}

// idLists holds one candidate set in the three supported sort orders.
type idLists struct {
	byID, byPriceAsc, byPriceDesc []int32
}

type wordRef struct {
	kind, index uint8
}

// Catalog is generated once at startup and never mutated afterwards.
type Catalog struct {
	products   []Product // products[i-1] has ID i
	byCategory [numCategories]idLists
	byWord     [3][16]idLists
	words      map[string]wordRef // lower-case word -> position in name
}

func NewCatalog(n int) *Catalog {
	c := &Catalog{products: make([]Product, n), words: make(map[string]wordRef, 48)}
	for i := range n {
		c.products[i] = generateProduct(uint64(i + 1))
	}
	for k, list := range [3]*[16]string{&adjectives, &materials, &nouns} {
		for idx, w := range list {
			c.words[strings.ToLower(w)] = wordRef{uint8(k), uint8(idx)}
		}
	}
	for i := range c.products {
		p := &c.products[i]
		cat := &c.byCategory[p.CategoryID-1]
		cat.byID = append(cat.byID, int32(p.ID))
		for k := range 3 {
			wl := &c.byWord[k][p.words[k]]
			wl.byID = append(wl.byID, int32(p.ID))
		}
	}
	for i := range c.byCategory {
		c.sortLists(&c.byCategory[i])
	}
	for k := range c.byWord {
		for i := range c.byWord[k] {
			c.sortLists(&c.byWord[k][i])
		}
	}
	return c
}

func (c *Catalog) sortLists(l *idLists) {
	l.byPriceAsc = append([]int32(nil), l.byID...)
	sort.SliceStable(l.byPriceAsc, func(a, b int) bool {
		return c.products[l.byPriceAsc[a]-1].PriceCents < c.products[l.byPriceAsc[b]-1].PriceCents
	})
	l.byPriceDesc = append([]int32(nil), l.byID...)
	sort.SliceStable(l.byPriceDesc, func(a, b int) bool {
		return c.products[l.byPriceDesc[a]-1].PriceCents > c.products[l.byPriceDesc[b]-1].PriceCents
	})
}

func (c *Catalog) Size() int64 { return int64(len(c.products)) }

// Product returns the product with the given ID, or nil.
func (c *Catalog) Product(id int64) *Product {
	if id < 1 || id > int64(len(c.products)) {
		return nil
	}
	return &c.products[id-1]
}
