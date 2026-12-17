// Shared journey planning for large-order-workflow-v1 (measurement plan 2.1-2.2).
// Pure functions only (no k6 imports) so the planner can be self-tested.

export const K = 99900;               // in-stock products in the 100,000 catalog
const PERM_MULT = 7919, PERM_OFFSET = 12345;
export const WORDS = ["Compact", "Classic", "Rugged", "Smart", "Deluxe", "Portable", "Modern", "Vintage",
    "Ultra", "Eco", "Pro", "Essential", "Premium", "Mini", "Heavy", "Swift", "Steel", "Oak", "Cotton",
    "Leather", "Glass", "Bamboo", "Copper", "Ceramic", "Wool", "Carbon", "Linen", "Marble", "Nylon",
    "Granite", "Silk", "Titanium", "Lamp", "Chair", "Kettle", "Backpack", "Desk", "Speaker", "Jacket",
    "Bottle", "Clock", "Blender", "Tent", "Mirror", "Shelf", "Camera", "Bicycle", "Rug"];
const REGIONS = ["R1", "R2", "R3", "R4", "R5", "R6", "R7", "R8"];
const COUPONS = ["SAVE10", "SAVE20", "FREESHIP"];
export const JOURNEY_IDS = { J1: 1, J2: 2, J3: 3 };

// mulberry32: 32-bit state, Math.imul based.
export function mulberry32(seed) {
    let a = seed >>> 0;
    return function () {
        a = (a + 0x6D2B79F5) >>> 0;
        let t = a;
        t = Math.imul(t ^ (t >>> 15), t | 1);
        t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
        return ((t ^ (t >>> 14)) >>> 0) / 4294967296;
    };
}

function mix32(h, v) {
    h = Math.imul(h ^ (v >>> 0), 0x85EBCA6B) >>> 0;
    h = (h ^ (h >>> 13)) >>> 0;
    h = Math.imul(h, 0xC2B2AE35) >>> 0;
    return (h ^ (h >>> 16)) >>> 0;
}

// Seed from (runSeed, journeyId, phase, iterationInTest); phase 0 = warmup, 1 = measure.
export function iterationSeed(runSeed, journeyId, phase, iteration) {
    let h = mix32(0x9E3779B9, runSeed);
    h = mix32(h, journeyId);
    h = mix32(h, phase);
    h = mix32(h, iteration % 4294967296);
    return mix32(h, Math.floor(iteration / 4294967296));
}

// Rejection-inversion Zipf sampler (Hoermann & Derflinger), table free.
// Its variable number of draws comes from a private stream seeded by one
// draw of the iteration stream, so the iteration's draw budget stays fixed.
export function zipfSampler(n, s) {
    const helper1 = x => Math.abs(x) > 1e-8 ? Math.log1p(x) / x : 1 - x * (0.5 - x * (1 / 3 - 0.25 * x));
    const helper2 = x => Math.abs(x) > 1e-8 ? Math.expm1(x) / x : 1 + x * 0.5 * (1 + x / 3 * (1 + 0.25 * x));
    const hIntegral = x => { const lx = Math.log(x); return helper2((1 - s) * lx) * lx; };
    const h = x => Math.exp(-s * Math.log(x));
    const hIntegralInverse = x => { let t = x * (1 - s); if (t < -1) t = -1; return Math.exp(helper1(t) * x); };
    const hX1 = hIntegral(1.5) - 1, hN = hIntegral(n + 0.5);
    const sv = 2 - hIntegralInverse(hIntegral(2.5) - h(2));
    return function (seed) {
        const rnd = mulberry32(seed);
        for (let guard = 0; guard < 1000; guard++) {
            const u = hN + rnd() * (hX1 - hN);
            const x = hIntegralInverse(u);
            let k = Math.floor(x + 0.5);
            if (k < 1) k = 1; else if (k > n) k = n;
            if (k - x <= sv || u >= hIntegral(k + 0.5) - h(k)) return k;
        }
        throw new Error('zipf sampler did not converge');
    };
}

export function rankToId(r) {
    const k = ((r - 1) * PERM_MULT + PERM_OFFSET) % K;
    return k + Math.floor(k / 999) + 1;
}

const u32 = rnd => Math.floor(rnd() * 4294967296) >>> 0;
const pickQty = u => u < 0.50 ? 1 : u < 0.75 ? 2 : u < 0.90 ? 3 : 5;

// J1 pick: 3 draws (zero-stock gate, zero-stock id, zipf seed); all always drawn.
function j1Pick(rnd, zipf) {
    const gate = rnd(), zeroIdx = Math.floor(rnd() * 100), zseed = u32(rnd);
    if (gate < 0.01) return { id: (zeroIdx + 1) * 1000, zeroStock: true };
    return { id: rankToId(zipf(zseed)), zeroStock: false };
}

// J1: 14 draws, always in this order.
export function planJ1(rnd, zipf) {
    const category = 1 + Math.floor(rnd() * 24);
    const p1 = j1Pick(rnd, zipf), p2 = j1Pick(rnd, zipf);
    const q1 = pickQty(rnd()), q2 = pickQty(rnd());
    const customerId = 1 + Math.floor(rnd() * 1000000);
    const region = REGIONS[Math.floor(rnd() * 8)];
    const couponGate = rnd(), couponIdx = Math.floor(rnd() * 3);
    const cancelGate = rnd();
    const zero = [...new Set([p1, p2].filter(p => p.zeroStock).map(p => p.id))].sort((a, b) => a - b);
    return {
        category, p1: p1.id, p2: p2.id, q1, q2, customerId, region,
        couponCode: couponGate < 0.25 ? COUPONS[couponIdx] : null,
        cancel: cancelGate < 0.03, expectedShort: zero
    };
}

// J2: 6 draws, always in this order.
export function planJ2(rnd, zipf) {
    const word = WORDS[Math.floor(rnd() * WORDS.length)];
    const filterGate = rnd(), a = Math.floor(rnd() * 5001);
    const picks = [0, 1, 2].map(() => rankToId(zipf(u32(rnd))));
    return { word, priceFilter: filterGate < 0.5 ? { min: a, max: a + 5000 } : null, picks };
}
