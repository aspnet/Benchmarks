import http from 'k6/http';
import exec from 'k6/execution';
import { Counter } from 'k6/metrics';
import { configuration, eventFor } from './events.mjs';

const config = configuration(__ENV);
const submitted = new Counter('event_submitted');
const admitted = new Counter('intake_accepted');
const rejected = new Counter('intake_capacity_rejected');
const unexpected = new Counter('intake_unexpected');
const scriptErrors = new Counter('script_errors');

export const options = {
    scenarios: {
        events: {
            executor: 'constant-arrival-rate', rate: config.rate, timeUnit: '1s',
            duration: `${config.seconds}s`, preAllocatedVUs: config.preAllocatedVUs,
            maxVUs: config.maxVUs, gracefulStop: `${config.timeoutMs + 1000}ms`
        }
    },
    summaryTrendStats: ['avg', 'min', 'med', 'max', 'p(50)', 'p(75)', 'p(90)', 'p(95)', 'p(99)'],
    thresholds: {
        event_submitted: ['count>0'],
        intake_unexpected: ['count==0'],
        script_errors: ['count==0']
    }
};

export default function () {
    for (const metric of [submitted, admitted, rejected, unexpected, scriptErrors])
        metric.add(0);
    try {
        if (config.evidenceLimit && exec.scenario.iterationInTest >= config.evidenceLimit)
            throw new Error('bounded correctness evidence exhausted; stop rather than silently discard inputs');
        const event = eventFor(config, exec.vu.idInTest, exec.vu.iterationInScenario);
        submitted.add(1);
        const response = http.post(config.targetUrl, JSON.stringify(event), {
            headers: { 'Content-Type': 'application/json' }, timeout: `${config.timeoutMs}ms`,
            tags: { name: 'POST /events' }, redirects: 0
        });
        let body = null;
        if (response.body && response.body.length <= 16384) {
            try { body = JSON.parse(response.body); }
            catch (error) {
                console.error(`Non-JSON intake response: status=${response.status}; ${error}`);
            }
        }
        const valid202 = response.status === 202 && body !== null
            && Object.keys(body).length === 1 && body.eventId === event.eventId;
        const valid429 = response.status === 429 && response.headers['Retry-After'] === '1';
        if (valid202) admitted.add(1);
        else if (valid429) rejected.add(1);
        else {
            unexpected.add(1);
            console.error(`Unexpected intake response: status=${response.status}`);
        }
        if (config.evidenceLimit)
            console.log('MEDIUM_INPUT ' + JSON.stringify({
                event, status: response.status, response: body,
                retryAfter: response.headers['Retry-After'] || null
            }));
    } catch (error) {
        scriptErrors.add(1);
        console.error(String(error));
        throw error;
    }
}

export function handleSummary(data) {
    const count = name => {
        // k6 omits dropped_iterations entirely when no scheduling was dropped.
        if (name === 'dropped_iterations' && !data.metrics[name]) return 0;
        if (!data.metrics[name]) throw new Error(`Required native summary metric missing: ${name}`);
        return data.metrics[name].values.count;
    };
    const metrics = {
        'medium/submitted': count('event_submitted'),
        'medium/intake-202': count('intake_accepted'),
        'medium/capacity-429': count('intake_capacity_rejected'),
        'medium/unexpected': count('intake_unexpected'),
        'medium/script-errors': count('script_errors'),
        'medium/dropped-iterations': count('dropped_iterations')
    };
    const timestamp = new Date().toISOString();
    const statistics = {
        Metadata: Object.keys(metrics).map(name => ({
            Source: 'medium-k6', Name: name, Aggregate: 'Max', Reduce: 'Sum',
            ShortDescription: name, LongDescription: `${name}; intake/scheduling only, NOT completed EPS`, Format: 'n0'
        })),
        Measurements: Object.entries(metrics).map(([Name, Value]) => ({ Name, Value, Timestamp: timestamp }))
    };
    return {
        stdout: '#StartJobStatistics\n' + JSON.stringify(statistics) + '\n#EndJobStatistics\n',
        'summary.json': JSON.stringify(Object.assign({}, data, {
            medium: Object.assign({}, config, { executor: 'constant-arrival-rate',
                configuredIterationsPerSecond: config.rate, completedOutputNotMeasured: true })
        }), null, 2)
    };
}
