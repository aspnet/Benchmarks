// k6 journeys for large-order-workflow-v1 (measurement plan section 2).
// PROVISIONAL load generator (decision B1): k6 is kept only if the approved
// headroom ramp probe meets the numeric keep criterion in measurement plan 3.
//
// Env: TARGET_URL (required), J1_RATE (J1 arrivals/s, integer, default 20),
// WARMUP_S (15), MEASURE_S (30), RUN_SEED (1), ZIPF_S (1.0), TIMEOUT_MS (10000),
// RATE_TOLERANCE (0.01, uncalibrated), PREALLOCATED_VUS / MAX_VUS (per scenario).
import http from 'k6/http';
import exec from 'k6/execution';
import { Counter } from 'k6/metrics';
import { JOURNEY_IDS, iterationSeed, mulberry32, planJ1, planJ2, zipfSampler } from './plan.js';

const env = name => (__ENV[name] === undefined || __ENV[name] === '' ? undefined : __ENV[name]);
const intEnv = (name, def, min) => {
    const raw = env(name);
    const v = raw === undefined ? def : Number(raw);
    if (!Number.isInteger(v) || v < min) throw new Error(`${name} must be an integer >= ${min}`);
    return v;
};
const config = {
    targetUrl: (env('TARGET_URL') || '').replace(/\/$/, ''),
    j1Rate: intEnv('J1_RATE', 20, 1),
    warmupS: intEnv('WARMUP_S', 15, 0),
    measureS: intEnv('MEASURE_S', 30, 1),
    runSeed: intEnv('RUN_SEED', 1, 0),
    zipfS: Number(env('ZIPF_S') || '1.0'),
    timeoutMs: intEnv('TIMEOUT_MS', 10000, 1),
    rateTolerance: Number(env('RATE_TOLERANCE') || '0.01'),
};
if (!config.targetUrl) throw new Error('TARGET_URL is required');
// Ratio J1:J2:J3 = 1:3:0.2 (B2). Rates are per 10 s so J3 = 2*J1 per 10 s is exact.
const RATIO10 = { J1: 10, J2: 30, J3: 2 };
const rate10 = j => RATIO10[j] * config.j1Rate;
const expectedMeasured = j => (rate10(j) / 10) * config.measureS;

const journeyIterations = new Counter('journey_iterations');
const unexpected = new Counter('unexpected_outcomes');
const expected402 = new Counter('expected_402');
const expected409 = new Counter('expected_409');
const checkoutStatus = new Counter('checkout_responses');
const scriptErrors = new Counter('script_errors');

function vus(j) {
    const perSec = rate10(j) / 10;
    const pre = intEnv('PREALLOCATED_VUS', Math.ceil(perSec * (j === 'J1' ? 0.5 : 0.1)) + 10, 1);
    return { preAllocatedVUs: pre, maxVUs: intEnv('MAX_VUS', pre * 4 + 50, pre) };
}

const scenarios = {};
const thresholds = {
    dropped_iterations: ['count==0'],
    unexpected_outcomes: ['count==0'],
    script_errors: ['count==0'],
};
for (const j of ['J1', 'J2', 'J3']) {
    const phases = config.warmupS > 0 ? [['warmup', 0, config.warmupS], ['measure', config.warmupS, config.measureS]]
        : [['measure', 0, config.measureS]];
    for (const [phase, start, duration] of phases) {
        scenarios[`${j}_${phase}`] = Object.assign({
            executor: 'constant-arrival-rate', exec: j, rate: rate10(j), timeUnit: '10s',
            startTime: `${start}s`, duration: `${duration}s`, gracefulStop: `${config.timeoutMs * 3 + 1000}ms`,
            tags: { journey: j, phase },
        }, vus(j));
    }
    // Achieved arrival rate during the measured window (validity gate 2.5).
    const e = expectedMeasured(j);
    thresholds[`journey_iterations{journey:${j},phase:measure}`] = [
        `count>=${Math.floor(e * (1 - config.rateTolerance)) - 1}`,
        `count<=${Math.ceil(e * (1 + config.rateTolerance)) + 1}`];
}

export const options = {
    scenarios, thresholds, maxRedirects: 0,
    summaryTrendStats: ['avg', 'med', 'p(95)', 'p(99)', 'max'],
};

const zipf = zipfSampler(99900, config.zipfS);

function startIteration(j) {
    for (const m of [unexpected, expected402, expected409, checkoutStatus, scriptErrors]) m.add(0);
    const phase = exec.scenario.name.endsWith('_measure') ? 1 : 0;
    journeyIterations.add(1);
    return mulberry32(iterationSeed(config.runSeed, JOURNEY_IDS[j], phase, exec.scenario.iterationInTest));
}

// Every body is read off the wire; only the ones the journey parses are kept
// (KEEP_BODIES=1 keeps all, for cost comparison).
const PARSED = new Set(['cart_create', 'checkout', 'order_read', 'cancel']);
const keepAll = env('KEEP_BODIES') === '1';
const params = (name, body) => ({
    headers: body ? { 'Content-Type': 'application/json' } : {},
    timeout: `${config.timeoutMs}ms`, tags: { name },
    responseType: keepAll || PARSED.has(name) ? 'text' : 'none',
});
const get = (path, name) => http.get(config.targetUrl + path, params(name));
const send = (method, path, name, body) =>
    http.request(method, config.targetUrl + path, body === undefined ? null : JSON.stringify(body), params(name, body !== undefined));

function bad(where, res, detail) {
    unexpected.add(1, { where });
    console.error(`unexpected ${where}: status=${res ? res.status : 'n/a'} ${detail || ''} ${res && res.error ? res.error : ''}`);
    return false;
}
function expect(res, status, where) { return res.status === status || bad(where, res); }
function json(res) { try { return res.json(); } catch (_) { return null; } }

function guard(fn) {
    try { fn(); } catch (error) { scriptErrors.add(1); console.error(String(error)); }
}

export function J1() {
    const rnd = startIteration('J1');
    const p = planJ1(rnd, zipf);
    guard(() => {
        if (!expect(get(`/products?category=${p.category}`, 'search'), 200, 'search')) return;
        if (!expect(get(`/products?category=${p.category}&page=2&sort=price_asc`, 'search'), 200, 'search')) return;
        if (!expect(get(`/products/${p.p1}`, 'detail'), 200, 'detail')) return;
        if (!expect(get(`/products/${p.p2}`, 'detail'), 200, 'detail')) return;
        const created = send('POST', '/carts', 'cart_create', { customerId: p.customerId, region: p.region });
        const cart = json(created);
        if (created.status !== 201 || !cart || !Number.isInteger(cart.cartId)) return bad('cart_create', created);
        const c = cart.cartId;
        if (!expect(send('PUT', `/carts/${c}/items/${p.p1}`, 'cart_write', { quantity: p.q1 }), 200, 'cart_write')) return;
        if (!expect(send('PUT', `/carts/${c}/items/${p.p2}`, 'cart_write', { quantity: p.q2 }), 200, 'cart_write')) return;
        if (!expect(get(`/carts/${c}`, 'cart_read'), 200, 'cart_read')) return;
        const orderBody = { cartId: c };
        if (p.couponCode) orderBody.couponCode = p.couponCode;
        const res = send('POST', '/orders', 'checkout', orderBody);
        checkoutStatus.add(1, { status: String(res.status) });
        const body = json(res);
        const declineExpected = p.customerId % 20 === 19;
        if (p.expectedShort.length > 0) {
            const ids = body && Array.isArray(body.productIds) ? body.productIds : null;
            if (res.status === 409 && body && body.error === 'insufficient_stock' && ids
                && JSON.stringify(ids) === JSON.stringify(p.expectedShort)) { expected409.add(1); return; }
            return bad('checkout_409', res, `planned=${JSON.stringify(p.expectedShort)} body=${res.body}`);
        }
        if (![201, 402, 502].includes(res.status) || !body || !Number.isInteger(body.orderId))
            return bad('checkout', res, res.body);
        if (res.status === 502) bad('checkout_502', res);
        else if (res.status === 402 && !declineExpected) bad('checkout_402', res);
        else if (res.status === 201 && declineExpected) bad('checkout_201', res);
        else if (res.status === 402) expected402.add(1);
        const o = body.orderId;
        const read = get(`/orders/${o}`, 'order_read');
        const readBody = json(read);
        if (read.status !== 200 || !readBody || readBody.orderId !== o) return bad('order_read', read);
        if (res.status === 201 && p.cancel) {
            const cancel = send('POST', `/orders/${o}/cancel`, 'cancel');
            const cb = json(cancel);
            if (cancel.status !== 200 || !cb || cb.status !== 'CANCELLED') return bad('cancel', cancel);
        }
    });
}

export function J2() {
    const rnd = startIteration('J2');
    const p = planJ2(rnd, zipf);
    guard(() => {
        const filter = p.priceFilter ? `&minPrice=${p.priceFilter.min}&maxPrice=${p.priceFilter.max}` : '';
        if (!expect(get(`/products?q=${p.word}${filter}`, 'search'), 200, 'search')) return;
        for (const id of p.picks) if (!expect(get(`/products/${id}`, 'detail'), 200, 'detail')) return;
    });
}

export function J3() {
    startIteration('J3');
    guard(() => { expect(get('/reports/sales', 'report'), 200, 'report'); });
}

export function handleSummary(data) {
    const m = data.metrics;
    const count = name => (m[name] ? m[name].values.count : 0);
    const measured = {};
    for (const j of ['J1', 'J2', 'J3']) {
        const n = count(`journey_iterations{journey:${j},phase:measure}`);
        measured[j] = { iterations: n, expected: expectedMeasured(j), achievedPerSec: n / config.measureS,
            offeredPerSec: rate10(j) / 10, ratio: n / expectedMeasured(j) };
    }
    const failedThresholds = Object.entries(m).filter(([, v]) => v.thresholds &&
        Object.values(v.thresholds).some(t => !t.ok)).map(([k]) => k);
    const result = {
        config, measured, valid: failedThresholds.length === 0, failedThresholds,
        droppedIterations: count('dropped_iterations'), unexpected: count('unexpected_outcomes'),
        scriptErrors: count('script_errors'), expected402: count('expected_402'),
        expected409: count('expected_409'), checkoutResponses: count('checkout_responses'),
        httpRequests: count('http_reqs'),
    };
    const ts = new Date().toISOString();
    const stats = {
        'large/valid': result.valid ? 1 : 0, 'large/dropped-iterations': result.droppedIterations,
        'large/unexpected': result.unexpected, 'large/script-errors': result.scriptErrors,
        'large/http-requests': result.httpRequests, 'large/checkout-responses': result.checkoutResponses,
        'large/j1-measured-per-sec': measured.J1.achievedPerSec,
    };
    const crank = {
        Metadata: Object.keys(stats).map(name => ({ Source: 'large-k6', Name: name, Aggregate: 'Max', Reduce: 'Max',
            ShortDescription: name, LongDescription: name, Format: 'n2' })),
        Measurements: Object.entries(stats).map(([Name, Value]) => ({ Name, Value, Timestamp: ts })),
    };
    return {
        stdout: `LARGE_RESULT ${JSON.stringify(result)}\n#StartJobStatistics\n${JSON.stringify(crank)}\n#EndJobStatistics\n`,
        'summary.json': JSON.stringify(Object.assign({}, data, { large: result }), null, 2),
    };
}
