const sources = ['sensor-01', 'sensor-02', 'sensor-03', 'counter-01', 'counter-02'];
const values = [-1, 1, 3333, 42500, 7000, 9999, 10000, 99999, 100000, -1000000000000, 1000000000000];

export function boundedInteger(text, name, minimum, maximum) {
    if (typeof text !== 'string' || !/^(0|[1-9][0-9]*)$/.test(text))
        throw new Error(`${name} must be an explicit decimal integer`);
    const value = Number(text);
    if (!Number.isSafeInteger(value) || value < minimum || value > maximum)
        throw new Error(`${name} outside ${minimum}..${maximum}`);
    return value;
}

export function configuration(env) {
    if (!/^[0-9a-f]{16}$/.test(env.RUN_TOKEN || ''))
        throw new Error('RUN_TOKEN requires an operator-assigned unique 16-digit lowercase hex namespace');
    if (!['warmup', 'measurement'].includes(env.PHASE))
        throw new Error('PHASE must be warmup or measurement');
    if (!/^https?:\/\/[^/?#\s]+\/events$/.test(env.TARGET_URL || ''))
        throw new Error('TARGET_URL must explicitly address the application /events endpoint');
    const config = {
        runToken: env.RUN_TOKEN, phase: env.PHASE, targetUrl: env.TARGET_URL,
        restart: boundedInteger(env.RESTART, 'RESTART', 0, 15),
        shard: boundedInteger(env.SHARD, 'SHARD', 0, 255),
        rate: boundedInteger(env.RATE, 'RATE', 1, 2147483647),
        seconds: boundedInteger(env.DURATION_SECONDS, 'DURATION_SECONDS', 1, 86400),
        preAllocatedVUs: boundedInteger(env.PREALLOCATED_VUS, 'PREALLOCATED_VUS', 1, 65535),
        maxVUs: boundedInteger(env.MAX_VUS, 'MAX_VUS', 1, 65535),
        timeoutMs: boundedInteger(env.REQUEST_TIMEOUT_MS, 'REQUEST_TIMEOUT_MS', 1, 60000),
        evidenceLimit: boundedInteger(env.EVIDENCE_LIMIT, 'EVIDENCE_LIMIT', 0, 10000)
    };
    if (config.preAllocatedVUs > config.maxVUs)
        throw new Error('PREALLOCATED_VUS exceeds MAX_VUS');
    return config;
}

export function eventFor(config, worker, sequence) {
    boundedInteger(String(worker), 'worker', 1, 65535);
    boundedInteger(String(sequence), 'sequence', 0, 4294967295);
    const hex = config.runToken + (config.phase === 'warmup' ? '0' : '1')
        + config.restart.toString(16) + config.shard.toString(16).padStart(2, '0')
        + worker.toString(16).padStart(4, '0') + sequence.toString(16).padStart(8, '0');
    const source = sources[sequence % sources.length];
    return {
        eventId: `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`,
        source, kind: source.startsWith('counter-') ? 'counter' : 'gauge',
        valueMilli: values[(worker + sequence) % values.length],
        occurredUtc: '2026-10-12T10:00:00Z'
    };
}
