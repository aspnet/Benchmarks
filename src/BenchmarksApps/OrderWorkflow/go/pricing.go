package main

// PricedLine and Priced form the shared cart/order JSON representation.
type PricedLine struct {
	ProductID             int64 `json:"productId"`
	Quantity              int64 `json:"quantity"`
	UnitPriceCents        int64 `json:"unitPriceCents"`
	GrossCents            int64 `json:"grossCents"`
	CategoryDiscountCents int64 `json:"categoryDiscountCents"`
	QuantityDiscountCents int64 `json:"quantityDiscountCents"`
	NetCents              int64 `json:"netCents"`
}

type Priced struct {
	Lines               []PricedLine `json:"lines"`
	MerchandiseCents    int64        `json:"merchandiseCents"`
	CouponCode          *string      `json:"couponCode"`
	CouponDiscountCents int64        `json:"couponDiscountCents"`
	ShippingCents       int64        `json:"shippingCents"`
	TaxCents            int64        `json:"taxCents"`
	TotalCents          int64        `json:"totalCents"`
	TotalWeightGrams    int64        `json:"totalWeightGrams"`
}

// cartLine is an unpriced (productId, quantity) pair.
type cartLine struct {
	productID int64
	quantity  int64
}

var knownCoupons = map[string]bool{"SAVE10": true, "SAVE20": true, "FREESHIP": true}

// rhu divides rounding half up; n must be non-negative.
func rhu(n, d int64) int64 {
	return (2*n + d) / (2 * d)
}

// price computes the priced representation. lines must be sorted by
// productId and refer to existing products; coupon must be nil or known.
func price(c *Catalog, lines []cartLine, region string, coupon *string) Priced {
	out := Priced{Lines: make([]PricedLine, 0, len(lines)), CouponCode: coupon}
	var weight int64
	for _, l := range lines {
		p := c.Product(l.productID)
		gross := p.PriceCents * l.quantity
		catDisc := rhu(gross*categoryDiscountPercent[p.CategoryID-1], 100)
		var qtyDisc int64
		if l.quantity >= 5 {
			qtyDisc = rhu((gross-catDisc)*5, 100)
		}
		net := gross - catDisc - qtyDisc
		out.Lines = append(out.Lines, PricedLine{
			ProductID:             l.productID,
			Quantity:              l.quantity,
			UnitPriceCents:        p.PriceCents,
			GrossCents:            gross,
			CategoryDiscountCents: catDisc,
			QuantityDiscountCents: qtyDisc,
			NetCents:              net,
		})
		out.MerchandiseCents += net
		weight += p.WeightGrams * l.quantity
	}
	out.TotalWeightGrams = weight

	freeShip := false
	if coupon != nil {
		switch *coupon {
		case "SAVE10":
			out.CouponDiscountCents = min(rhu(out.MerchandiseCents*10, 100), 5000)
		case "SAVE20":
			if out.MerchandiseCents >= 5000 {
				out.CouponDiscountCents = min(rhu(out.MerchandiseCents*20, 100), 10000)
			}
		case "FREESHIP":
			freeShip = true
		}
	}
	afterCoupon := out.MerchandiseCents - out.CouponDiscountCents
	if len(lines) > 0 && !freeShip && afterCoupon < 10000 {
		out.ShippingCents = 499 + ((weight+499)/500)*100
	}
	taxable := afterCoupon + out.ShippingCents
	out.TaxCents = rhu(taxable*regionTaxBps[region], 10000)
	out.TotalCents = taxable + out.TaxCents
	return out
}
