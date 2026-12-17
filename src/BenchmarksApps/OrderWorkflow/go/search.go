package main

import (
	"errors"
	"net/url"
	"strings"
)

const maxJSONSafeInt = 9007199254740991 // 2^53-1

var errInvalidQuery = errors.New("invalid_query")

type searchQuery struct {
	category           int64 // 0 when absent
	word               string
	hasWord            bool
	minPrice, maxPrice int64
	sort               string
	page, pageSize     int64
}

type searchResult struct {
	Total    int64      `json:"total"`
	Page     int64      `json:"page"`
	PageSize int64      `json:"pageSize"`
	Items    []*Product `json:"items"`
}

// parseDecimal accepts unsigned decimal digits without a leading zero
// (except "0" itself when allowZero) up to 2^53-1.
func parseDecimal(s string, allowZero bool) (int64, bool) {
	if s == "" || len(s) > 16 {
		return 0, false
	}
	if s[0] == '0' {
		return 0, allowZero && s == "0"
	}
	var n int64
	for i := 0; i < len(s); i++ {
		ch := s[i]
		if ch < '0' || ch > '9' {
			return 0, false
		}
		n = n*10 + int64(ch-'0')
	}
	if n > maxJSONSafeInt {
		return 0, false
	}
	return n, true
}

func parseSearchQuery(rawQuery string) (searchQuery, error) {
	q := searchQuery{maxPrice: -1, sort: "id_asc", page: 1, pageSize: 20}
	seen := map[string]bool{}
	for _, part := range strings.Split(rawQuery, "&") {
		if part == "" {
			continue
		}
		rawKey, rawVal, _ := strings.Cut(part, "=")
		key, err1 := url.QueryUnescape(rawKey)
		val, err2 := url.QueryUnescape(rawVal)
		if err1 != nil || err2 != nil || seen[key] || val == "" {
			return q, errInvalidQuery
		}
		seen[key] = true
		var ok bool
		switch key {
		case "category":
			q.category, ok = parseDecimal(val, false)
			ok = ok && q.category <= numCategories
		case "q":
			q.word, q.hasWord = val, true
			ok = len(val) <= 20 && isASCIILetters(val)
		case "minPrice":
			q.minPrice, ok = parseDecimal(val, true)
			ok = ok && q.minPrice <= 1000000
		case "maxPrice":
			q.maxPrice, ok = parseDecimal(val, true)
			ok = ok && q.maxPrice <= 1000000
		case "sort":
			q.sort = val
			ok = val == "id_asc" || val == "price_asc" || val == "price_desc"
		case "page":
			q.page, ok = parseDecimal(val, false)
		case "pageSize":
			q.pageSize, ok = parseDecimal(val, false)
			ok = ok && q.pageSize <= 50
		}
		if !ok {
			return q, errInvalidQuery
		}
	}
	if q.category == 0 && !q.hasWord {
		return q, errInvalidQuery
	}
	if q.maxPrice >= 0 && q.minPrice > q.maxPrice {
		return q, errInvalidQuery
	}
	return q, nil
}

func isASCIILetters(s string) bool {
	for i := 0; i < len(s); i++ {
		ch := s[i] | 0x20
		if ch < 'a' || ch > 'z' {
			return false
		}
	}
	return true
}

func (l *idLists) ordered(sortKey string) []int32 {
	switch sortKey {
	case "price_asc":
		return l.byPriceAsc
	case "price_desc":
		return l.byPriceDesc
	}
	return l.byID
}

func (c *Catalog) Search(q searchQuery) searchResult {
	res := searchResult{Page: q.page, PageSize: q.pageSize, Items: []*Product{}}

	var catList, wordList *idLists
	if q.category != 0 {
		catList = &c.byCategory[q.category-1]
	}
	var ref wordRef
	if q.hasWord {
		var known bool
		ref, known = c.words[strings.ToLower(q.word)]
		if !known {
			return res
		}
		wordList = &c.byWord[ref.kind][ref.index]
	}
	// Scan the smaller candidate list and filter by the remaining criteria.
	candidates := catList
	if candidates == nil || (wordList != nil && len(wordList.byID) < len(candidates.byID)) {
		candidates = wordList
	}

	maxPrice := q.maxPrice
	if maxPrice < 0 {
		maxPrice = 1<<62 - 1
	}
	offset := (q.page - 1) * q.pageSize
	for _, id := range candidates.ordered(q.sort) {
		p := &c.products[id-1]
		if p.PriceCents < q.minPrice || p.PriceCents > maxPrice {
			continue
		}
		if q.category != 0 && p.CategoryID != q.category {
			continue
		}
		if q.hasWord && p.words[ref.kind] != ref.index {
			continue
		}
		if res.Total >= offset && int64(len(res.Items)) < q.pageSize {
			res.Items = append(res.Items, p)
		}
		res.Total++
	}
	return res
}
