use axum::{
    Json, Router,
    extract::{Request, State as AxumState},
    http::{StatusCode, header},
    response::{IntoResponse, Response},
    routing::{get, post},
};
use chrono::{DateTime, SecondsFormat, Utc};
use http_body_util::BodyExt;
use serde::{Deserialize, Serialize};
use serde_json::value::RawValue;
use std::{
    collections::{BTreeMap, HashMap, HashSet, VecDeque},
    error::Error,
    net::SocketAddr,
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::{
    net::TcpListener,
    sync::{Notify, OwnedSemaphorePermit, Semaphore},
    task::JoinHandle,
    time::{Instant, sleep_until, timeout, timeout_at},
};
use tokio_util::sync::CancellationToken;

pub type AppError = Box<dyn Error + Send + Sync>;
const MAX_BODY: usize = 16_384;
const THRESHOLDS: [u64; 9] = [10, 25, 50, 100, 250, 500, 1000, 2500, 5000];

#[derive(Clone, Copy, Debug)]
pub enum Profile {
    Production,
    Small,
}

#[derive(Clone, Copy)]
struct Limits {
    intake: usize,
    queue: usize,
    workers: usize,
    dedup: usize,
    batch_records: usize,
    batch_bytes: usize,
    flush: Duration,
    senders: usize,
    ready: usize,
    sink_timeout: Duration,
    drain_timeout: Duration,
}

impl Profile {
    fn limits(self) -> Limits {
        match self {
            Self::Production => Limits {
                intake: 256,
                queue: 10000,
                workers: 4,
                dedup: 50000,
                batch_records: 500,
                batch_bytes: 262144,
                flush: Duration::from_millis(2000),
                senders: 4,
                ready: 8,
                sink_timeout: Duration::from_millis(5000),
                drain_timeout: Duration::from_millis(10000),
            },
            Self::Small => Limits {
                intake: 2,
                queue: 4,
                workers: 1,
                dedup: 3,
                batch_records: 2,
                batch_bytes: 262144,
                flush: Duration::from_millis(200),
                senders: 1,
                ready: 2,
                sink_timeout: Duration::from_millis(500),
                drain_timeout: Duration::from_millis(500),
            },
        }
    }
}

pub struct Config {
    pub listen: SocketAddr,
    sink: reqwest::Url,
    run: String,
    profile: Profile,
}

impl Config {
    pub fn new(
        listen: SocketAddr,
        sink_base: &str,
        run: String,
        profile: Profile,
    ) -> Result<Self, AppError> {
        if run.is_empty() || !run.is_ascii() {
            return Err("RUN_IDENTIFIER must be nonempty ASCII".into());
        }
        let mut sink = reqwest::Url::parse(sink_base)?;
        if !matches!(sink.scheme(), "http" | "https")
            || sink.host_str().is_none()
            || sink.query().is_some()
            || sink.fragment().is_some()
        {
            return Err("SINK_URL must be an HTTP(S) base URL without query or fragment".into());
        }
        sink.set_path(&format!("{}/batches", sink.path().trim_end_matches('/')));
        let example_id = format!("r{run}-b9999999999");
        // A configuration must leave room for every valid single-event request.
        if batch_prefix(&example_id, &utc_now()).len() + MAX_BODY + 1024
            > profile.limits().batch_bytes
        {
            return Err(
                "RUN_IDENTIFIER leaves insufficient space in the fixed batch byte cap".into(),
            );
        }
        Ok(Self {
            listen,
            sink,
            run,
            profile,
        })
    }

    pub fn from_environment() -> Result<Self, AppError> {
        let listen = std::env::var("LISTEN_ADDR")
            .unwrap_or_else(|_| "0.0.0.0:8080".into())
            .parse()?;
        let profile = match std::env::var("PROFILE")
            .unwrap_or_else(|_| "production".into())
            .as_str()
        {
            "production" => Profile::Production,
            "small" => Profile::Small,
            _ => return Err("PROFILE must be production or small".into()),
        };
        Self::new(
            listen,
            &std::env::var("SINK_URL")?,
            std::env::var("RUN_IDENTIFIER")?,
            profile,
        )
    }
}

#[derive(Clone, Default, Serialize, Deserialize, Debug)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct Stats {
    pub received: u64,
    pub active_intake: u64,
    pub admitted_to_queue: u64,
    pub queued: u64,
    pub in_flight: u64,
    pub pending_batch: u64,
    pub pending_batch_events: u64,
    pub sending: u64,
    pub sending_events: u64,
    pub invalid: u64,
    pub payload_too_large: u64,
    pub duplicate: u64,
    pub capacity_rejected_intake: u64,
    pub capacity_rejected_queue: u64,
    pub drain_rejected: u64,
    pub batched: u64,
    pub sink_acknowledged: u64,
    pub sink_failed: u64,
    pub drain_dropped: u64,
    pub latency_histogram_ms: BTreeMap<String, u64>,
}

impl Stats {
    fn initialized() -> Self {
        let mut result = Self::default();
        for threshold in THRESHOLDS {
            result.latency_histogram_ms.insert(threshold.to_string(), 0);
        }
        result.latency_histogram_ms.insert("overflow".into(), 0);
        result
    }

    fn live_events(&self) -> u64 {
        self.queued + self.in_flight + self.pending_batch_events + self.sending_events
    }

    fn sample(&mut self, elapsed: Duration) {
        for threshold in THRESHOLDS {
            if elapsed <= Duration::from_millis(threshold) {
                *self
                    .latency_histogram_ms
                    .get_mut(&threshold.to_string())
                    .unwrap() += 1;
            }
        }
        if elapsed > Duration::from_millis(5000) {
            *self.latency_histogram_ms.get_mut("overflow").unwrap() += 1;
        }
    }
}

#[derive(Clone, Copy)]
struct Lookup {
    category: &'static str,
    multiplier: i64,
}

fn fixed_lookup() -> HashMap<&'static str, Lookup> {
    [
        ("sensor-01", "temperature", 1500),
        ("sensor-02", "humidity", 800),
        ("sensor-03", "pressure", 2000),
        ("counter-01", "requests", 1000),
        ("counter-02", "errors", 10000),
    ]
    .into_iter()
    .map(|(source, category, multiplier)| {
        (
            source,
            Lookup {
                category,
                multiplier,
            },
        )
    })
    .collect()
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Input {
    event_id: String,
    source: String,
    kind: String,
    value_milli: Box<RawValue>,
    occurred_utc: String,
}

struct Event {
    event_id: String,
    source: String,
    kind: String,
    value_milli: i64,
    occurred_utc: String,
}

fn validate(bytes: &[u8], lookup: &HashMap<&str, Lookup>) -> Result<Event, &'static str> {
    if bytes.iter().copied().find(|b| !b.is_ascii_whitespace()) != Some(b'{') {
        return Err("expected one JSON object");
    }
    let input: Input = serde_json::from_slice(bytes).map_err(|_| "invalid event JSON or fields")?;
    let id = input.event_id.as_bytes();
    if id.len() != 36
        || !id.iter().enumerate().all(|(i, b)| {
            if matches!(i, 8 | 13 | 18 | 23) {
                *b == b'-'
            } else {
                b.is_ascii_hexdigit()
            }
        })
    {
        return Err("eventId must be hyphenated UUID text");
    }
    if !lookup.contains_key(input.source.as_str()) {
        return Err("unknown source");
    }
    if !matches!(input.kind.as_str(), "gauge" | "counter") {
        return Err("kind must be gauge or counter");
    }
    let literal = input.value_milli.get();
    let digits = literal.strip_prefix('-').unwrap_or(literal);
    if digits.is_empty() || !digits.bytes().all(|b| b.is_ascii_digit()) {
        return Err("valueMilli must be an integer literal");
    }
    let value: i64 = literal.parse().map_err(|_| "valueMilli out of range")?;
    if !(-1_000_000_000_000..=1_000_000_000_000).contains(&value) {
        return Err("valueMilli out of range");
    }
    let timestamp = input.occurred_utc.as_bytes();
    if timestamp.len() < 20
        || timestamp[4] != b'-'
        || timestamp[7] != b'-'
        || !matches!(timestamp[10], b'T' | b't')
        || timestamp[13] != b':'
        || timestamp[16] != b':'
        || timestamp.last() != Some(&b'Z')
        || ![0..4, 5..7, 8..10, 11..13, 14..16, 17..19]
            .into_iter()
            .all(|range| timestamp[range].iter().all(u8::is_ascii_digit))
        || (timestamp.len() > 20
            && (timestamp[19] != b'.'
                || timestamp.len() == 21
                || !timestamp[20..timestamp.len() - 1]
                    .iter()
                    .all(u8::is_ascii_digit)))
        || DateTime::parse_from_rfc3339(&input.occurred_utc).is_err()
    {
        return Err("occurredUtc must be RFC 3339 with literal Z");
    }
    Ok(Event {
        event_id: input.event_id.to_ascii_lowercase(),
        source: input.source,
        kind: input.kind,
        value_milli: value,
        occurred_utc: input.occurred_utc,
    })
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct Output {
    event_id: String,
    source: String,
    kind: String,
    category: &'static str,
    bucket: &'static str,
    enriched_value_milli: i64,
    occurred_utc: String,
    processed_utc: String,
}

fn enrich(event: Event, lookup: Lookup) -> Output {
    let product = event.value_milli * lookup.multiplier;
    let magnitude = product.abs();
    let rounded = magnitude / 1000 + i64::from(2 * (magnitude % 1000) >= 1000);
    let enriched = if product < 0 { -rounded } else { rounded };
    Output {
        event_id: event.event_id,
        source: event.source,
        kind: event.kind,
        category: lookup.category,
        bucket: if enriched < 10000 {
            "low"
        } else if enriched < 100000 {
            "medium"
        } else {
            "high"
        },
        enriched_value_milli: enriched,
        occurred_utc: event.occurred_utc,
        processed_utc: utc_now(),
    }
}

fn utc_now() -> String {
    Utc::now().to_rfc3339_opts(SecondsFormat::Millis, true)
}

struct ReservationWindow {
    ids: HashSet<String>,
    fifo: VecDeque<String>,
    capacity: usize,
}

impl ReservationWindow {
    fn new(capacity: usize) -> Self {
        Self {
            ids: HashSet::with_capacity(capacity),
            fifo: VecDeque::with_capacity(capacity),
            capacity,
        }
    }

    fn reserve(&mut self, id: &str) -> bool {
        if self.ids.contains(id) {
            return false;
        }
        if self.fifo.len() == self.capacity {
            self.ids.remove(&self.fifo.pop_front().unwrap());
        }
        self.ids.insert(id.into());
        self.fifo.push_back(id.into());
        true
    }
}

struct Queued {
    event: Event,
    admitted: Instant,
}

struct Batch {
    id: String,
    body: Vec<u8>,
    admitted: Vec<Instant>,
}

fn batch_prefix(id: &str, produced: &str) -> Vec<u8> {
    format!(
        "{{\"batchId\":{},\"producedUtc\":{},\"records\":[",
        serde_json::to_string(id).unwrap(),
        serde_json::to_string(produced).unwrap()
    )
    .into_bytes()
}

struct Builder {
    id: String,
    records: Vec<Vec<u8>>,
    admitted: Vec<Instant>,
    record_bytes: usize,
    first: Instant,
}

impl Builder {
    fn new(id: String) -> Self {
        Self {
            id,
            records: Vec::new(),
            admitted: Vec::new(),
            record_bytes: 0,
            first: Instant::now(),
        }
    }

    fn size_with(&self, record: &[u8]) -> usize {
        batch_prefix(&self.id, &utc_now()).len()
            + 2
            + self.record_bytes
            + record.len()
            + self.records.len()
    }

    fn push(&mut self, record: Vec<u8>, admitted: Instant) {
        if self.records.is_empty() {
            self.first = Instant::now();
        }
        self.record_bytes += record.len();
        self.records.push(record);
        self.admitted.push(admitted);
    }

    fn finish(self) -> Batch {
        let mut body = batch_prefix(&self.id, &utc_now());
        for (i, record) in self.records.into_iter().enumerate() {
            if i != 0 {
                body.push(b',');
            }
            body.extend_from_slice(&record);
        }
        body.extend_from_slice(b"]}");
        Batch {
            id: self.id,
            body,
            admitted: self.admitted,
        }
    }
}

struct Core {
    stats: Stats,
    queue: VecDeque<Queued>,
    ready: VecDeque<Batch>,
    reservations: ReservationWindow,
    counter: u64,
    drain_started: Option<Instant>,
    stopped: bool,
    ready_for_http: bool,
}

struct Pipeline {
    core: Mutex<Core>,
    lookup: HashMap<&'static str, Lookup>,
    limits: Limits,
    run: String,
    sink: reqwest::Url,
    client: reqwest::Client,
    intake: Arc<Semaphore>,
    queue_changed: Notify,
    ready_changed: Notify,
    ready_space: Notify,
    finished: Notify,
    draining: CancellationToken,
    #[cfg(test)]
    held_workers: Mutex<Option<CancellationToken>>,
}

impl Pipeline {
    fn new(config: Config) -> Result<Arc<Self>, AppError> {
        let limits = config.profile.limits();
        let client = reqwest::Client::builder()
            .http1_only()
            .redirect(reqwest::redirect::Policy::none())
            .retry(reqwest::retry::never())
            .pool_max_idle_per_host(limits.senders)
            .no_proxy()
            .build()?;
        Ok(Arc::new(Self {
            core: Mutex::new(Core {
                stats: Stats::initialized(),
                queue: VecDeque::with_capacity(limits.queue),
                ready: VecDeque::with_capacity(limits.ready),
                reservations: ReservationWindow::new(limits.dedup),
                counter: 0,
                drain_started: None,
                stopped: false,
                ready_for_http: false,
            }),
            lookup: fixed_lookup(),
            limits,
            run: config.run,
            sink: config.sink,
            client,
            intake: Arc::new(Semaphore::new(limits.intake)),
            queue_changed: Notify::new(),
            ready_changed: Notify::new(),
            ready_space: Notify::new(),
            finished: Notify::new(),
            draining: CancellationToken::new(),
            #[cfg(test)]
            held_workers: Mutex::new(None),
        }))
    }

    fn snapshot(&self) -> Stats {
        self.core.lock().unwrap().stats.clone()
    }

    fn begin_drain(&self) -> Instant {
        let started = {
            let mut core = self.core.lock().unwrap();
            core.ready_for_http = false;
            *core.drain_started.get_or_insert_with(Instant::now)
        };
        self.draining.cancel();
        self.wake_all();
        started
    }

    fn wake_all(&self) {
        self.queue_changed.notify_waiters();
        self.ready_changed.notify_waiters();
        self.ready_space.notify_waiters();
        self.finished.notify_waiters();
    }

    fn force_drop(&self) {
        let mut core = self.core.lock().unwrap();
        core.stopped = true;
        core.stats.drain_dropped += core.stats.live_events();
        core.stats.queued = 0;
        core.stats.in_flight = 0;
        core.stats.pending_batch = 0;
        core.stats.pending_batch_events = 0;
        core.stats.sending = 0;
        core.stats.sending_events = 0;
        core.queue.clear();
        core.ready.clear();
        drop(core);
        self.wake_all();
    }

    fn builder(&self) -> Option<Builder> {
        let mut core = self.core.lock().unwrap();
        if core.stopped {
            return None;
        }
        if core.counter == 9_999_999_999 {
            // Never emit a batch ID wider than the specified decimal field.
            drop(core);
            self.begin_drain();
            self.force_drop();
            return None;
        }
        core.counter += 1;
        Some(Builder::new(format!("r{}-b{:010}", self.run, core.counter)))
    }
}

enum Outcome {
    Invalid,
    TooLarge,
    QueueFull,
    Draining,
}

struct IntakeGuard {
    state: Arc<Pipeline>,
    permit: Option<OwnedSemaphorePermit>,
    resolved: bool,
}

impl IntakeGuard {
    fn resolve(mut self, outcome: Outcome) {
        let state = self.state.clone();
        let mut core = state.core.lock().unwrap();
        self.resolve_locked(&mut core, outcome);
    }

    fn resolve_locked(&mut self, core: &mut Core, outcome: Outcome) {
        core.stats.active_intake -= 1;
        match outcome {
            Outcome::Invalid => core.stats.invalid += 1,
            Outcome::TooLarge => core.stats.payload_too_large += 1,
            Outcome::QueueFull => core.stats.capacity_rejected_queue += 1,
            Outcome::Draining => core.stats.drain_rejected += 1,
        }
        self.permit.take();
        self.resolved = true;
        self.state.finished.notify_waiters();
    }

    fn enqueue(mut self, event: Event) -> Result<(), Outcome> {
        let state = self.state.clone();
        let mut core = state.core.lock().unwrap();
        let outcome = if core.drain_started.is_some() || core.stopped {
            Some(Outcome::Draining)
        } else if core.queue.len() == state.limits.queue {
            Some(Outcome::QueueFull)
        } else {
            None
        };
        if let Some(outcome) = outcome {
            let result = match outcome {
                Outcome::Draining => Outcome::Draining,
                _ => Outcome::QueueFull,
            };
            self.resolve_locked(&mut core, outcome);
            return Err(result);
        }
        core.queue.push_back(Queued {
            event,
            admitted: Instant::now(),
        });
        core.stats.active_intake -= 1;
        core.stats.admitted_to_queue += 1;
        core.stats.queued += 1;
        self.permit.take();
        self.resolved = true;
        drop(core);
        state.queue_changed.notify_one();
        state.finished.notify_waiters();
        Ok(())
    }
}

impl Drop for IntakeGuard {
    fn drop(&mut self) {
        if !self.resolved {
            let state = self.state.clone();
            let mut core = state.core.lock().unwrap();
            let outcome = if core.drain_started.is_some() {
                Outcome::Draining
            } else {
                Outcome::Invalid
            };
            self.resolve_locked(&mut core, outcome);
        }
    }
}

fn error_response(status: StatusCode, reason: &str, close: bool) -> Response {
    let mut response = (status, Json(serde_json::json!({ "error": reason }))).into_response();
    if close {
        // With an unread body, close after the response instead of delaying
        // capacity feedback to drain an arbitrarily unfinished request.
        response
            .headers_mut()
            .insert(header::CONNECTION, "close".parse().unwrap());
    }
    if status == StatusCode::TOO_MANY_REQUESTS {
        response
            .headers_mut()
            .insert(header::RETRY_AFTER, "1".parse().unwrap());
    }
    response
}

async fn events(AxumState(state): AxumState<Arc<Pipeline>>, request: Request) -> Response {
    let guard = {
        let mut core = state.core.lock().unwrap();
        core.stats.received += 1;
        if core.drain_started.is_some() || core.stopped {
            core.stats.drain_rejected += 1;
            return error_response(StatusCode::SERVICE_UNAVAILABLE, "draining", true);
        }
        match state.intake.clone().try_acquire_owned() {
            Ok(permit) => {
                core.stats.active_intake += 1;
                IntakeGuard {
                    state: state.clone(),
                    permit: Some(permit),
                    resolved: false,
                }
            }
            Err(_) => {
                core.stats.capacity_rejected_intake += 1;
                return error_response(StatusCode::TOO_MANY_REQUESTS, "intake full", true);
            }
        }
    };
    if request
        .headers()
        .get(header::CONTENT_LENGTH)
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.parse::<u64>().ok())
        .is_some_and(|v| v > MAX_BODY as u64)
    {
        guard.resolve(Outcome::TooLarge);
        return error_response(
            StatusCode::PAYLOAD_TOO_LARGE,
            "body exceeds 16384 bytes",
            true,
        );
    }
    let mut body = request.into_body();
    let mut bytes = Vec::new();
    loop {
        let frame = tokio::select! {
            biased;
            _ = state.draining.cancelled() => {
                guard.resolve(Outcome::Draining);
                return error_response(StatusCode::SERVICE_UNAVAILABLE, "draining", true);
            }
            frame = body.frame() => frame,
        };
        match frame {
            None => break,
            Some(Err(_)) => {
                guard.resolve(Outcome::Invalid);
                return error_response(
                    StatusCode::BAD_REQUEST,
                    "incomplete or malformed body",
                    true,
                );
            }
            Some(Ok(frame)) => {
                if let Ok(data) = frame.into_data() {
                    if data.len() > MAX_BODY - bytes.len() {
                        guard.resolve(Outcome::TooLarge);
                        return error_response(
                            StatusCode::PAYLOAD_TOO_LARGE,
                            "body exceeds 16384 bytes",
                            true,
                        );
                    }
                    bytes.extend_from_slice(&data);
                }
            }
        }
    }
    let event = match validate(&bytes, &state.lookup) {
        Ok(event) => event,
        Err(reason) => {
            guard.resolve(Outcome::Invalid);
            return error_response(StatusCode::BAD_REQUEST, reason, false);
        }
    };
    let id = event.event_id.clone();
    match guard.enqueue(event) {
        Ok(()) => (
            StatusCode::ACCEPTED,
            Json(serde_json::json!({ "eventId": id })),
        )
            .into_response(),
        Err(Outcome::QueueFull) => {
            error_response(StatusCode::TOO_MANY_REQUESTS, "queue full", false)
        }
        Err(_) => error_response(StatusCode::SERVICE_UNAVAILABLE, "draining", false),
    }
}

async fn stats(AxumState(state): AxumState<Arc<Pipeline>>) -> Json<Stats> {
    Json(state.snapshot())
}

async fn health(AxumState(state): AxumState<Arc<Pipeline>>) -> StatusCode {
    if state.core.lock().unwrap().ready_for_http {
        StatusCode::OK
    } else {
        StatusCode::SERVICE_UNAVAILABLE
    }
}

async fn handoff(state: &Pipeline, builder: Builder) -> bool {
    let batch = builder.finish();
    debug_assert!(batch.body.len() <= state.limits.batch_bytes);
    loop {
        let notified = state.ready_space.notified();
        tokio::pin!(notified);
        notified.as_mut().enable();
        {
            let mut core = state.core.lock().unwrap();
            if core.stopped {
                return false;
            }
            if core.ready.len() < state.limits.ready {
                let count = batch.admitted.len() as u64;
                core.stats.in_flight -= count;
                core.stats.pending_batch += 1;
                core.stats.pending_batch_events += count;
                core.ready.push_back(batch);
                drop(core);
                state.ready_changed.notify_one();
                return true;
            }
        }
        notified.await;
    }
}

async fn worker(state: Arc<Pipeline>) {
    #[cfg(test)]
    {
        let gate = state.held_workers.lock().unwrap().clone();
        if let Some(gate) = gate {
            gate.cancelled().await;
        }
    }
    let mut builder: Option<Builder> = None;
    loop {
        if builder.as_ref().is_some_and(|b| {
            state.draining.is_cancelled() || Instant::now() >= b.first + state.limits.flush
        }) && !handoff(&state, builder.take().unwrap()).await
        {
            return;
        }
        let notified = state.queue_changed.notified();
        tokio::pin!(notified);
        notified.as_mut().enable();
        let queued = {
            let mut core = state.core.lock().unwrap();
            if core.stopped {
                return;
            }
            let queued = core.queue.pop_front();
            if queued.is_some() {
                core.stats.queued -= 1;
                core.stats.in_flight += 1;
            }
            queued
        };
        let Some(queued) = queued else {
            if state.draining.is_cancelled() {
                if let Some(builder) = builder.take() {
                    handoff(&state, builder).await;
                }
                return;
            }
            if let Some(partial) = &builder {
                tokio::select! {
                    _ = notified => {},
                    _ = sleep_until(partial.first + state.limits.flush) => {},
                    _ = state.draining.cancelled() => {},
                }
            } else {
                tokio::select! {
                    _ = notified => {},
                    _ = state.draining.cancelled() => {},
                }
            }
            continue;
        };
        {
            let mut core = state.core.lock().unwrap();
            if core.stopped {
                return;
            }
            if !core.reservations.reserve(&queued.event.event_id) {
                core.stats.in_flight -= 1;
                core.stats.duplicate += 1;
                state.finished.notify_waiters();
                continue;
            }
        }
        // No enrichment or classification happens before the atomic reservation.
        let lookup = state.lookup[queued.event.source.as_str()];
        let output = enrich(queued.event, lookup);
        let record = serde_json::to_vec(&output).unwrap();
        if builder
            .as_ref()
            .is_some_and(|b| b.size_with(&record) > state.limits.batch_bytes)
            && !handoff(&state, builder.take().unwrap()).await
        {
            return;
        }
        if builder.is_none() {
            builder = state.builder();
            if builder.is_none() {
                return;
            }
        }
        let partial = builder.as_mut().unwrap();
        debug_assert!(partial.size_with(&record) <= state.limits.batch_bytes);
        {
            let mut core = state.core.lock().unwrap();
            if core.stopped {
                return;
            }
            partial.push(record, queued.admitted);
            core.stats.batched += 1;
        }
        if partial.records.len() == state.limits.batch_records
            && !handoff(&state, builder.take().unwrap()).await
        {
            return;
        }
    }
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
struct Ack {
    batch_id: String,
    accepted: bool,
    record_count: u64,
}

fn valid_ack(body: &[u8], id: &str, count: usize) -> bool {
    if body.iter().copied().find(|b| !b.is_ascii_whitespace()) != Some(b'{') {
        return false;
    }
    serde_json::from_slice::<Ack>(body)
        .is_ok_and(|ack| ack.accepted && ack.batch_id == id && ack.record_count == count as u64)
}

async fn send_batch(state: &Pipeline, batch: &Batch) -> Option<Instant> {
    let started = Instant::now();
    let operation = async {
        let mut response = state
            .client
            .post(state.sink.clone())
            .header(header::CONTENT_TYPE, "application/json")
            .body(batch.body.clone())
            .send()
            .await
            .ok()?;
        if response.status() != StatusCode::OK {
            return None;
        }
        let mut bytes = Vec::new();
        while let Some(chunk) = response.chunk().await.ok()? {
            if chunk.len() > state.limits.batch_bytes - bytes.len() {
                return None;
            }
            bytes.extend_from_slice(&chunk);
        }
        valid_ack(&bytes, &batch.id, batch.admitted.len()).then(Instant::now)
    };
    match timeout(state.limits.sink_timeout, operation).await {
        Ok(Some(verified)) if verified.duration_since(started) <= state.limits.sink_timeout => {
            Some(verified)
        }
        _ => None,
    }
}

async fn sender(state: Arc<Pipeline>) {
    loop {
        let notified = state.ready_changed.notified();
        tokio::pin!(notified);
        notified.as_mut().enable();
        let batch = {
            let mut core = state.core.lock().unwrap();
            if core.stopped {
                return;
            }
            let batch = core.ready.pop_front();
            if let Some(batch) = &batch {
                let count = batch.admitted.len() as u64;
                core.stats.pending_batch -= 1;
                core.stats.pending_batch_events -= count;
                core.stats.sending += 1;
                core.stats.sending_events += count;
            }
            batch
        };
        let Some(batch) = batch else {
            notified.await;
            continue;
        };
        state.ready_space.notify_one();
        let verified = send_batch(&state, &batch).await;
        {
            let mut core = state.core.lock().unwrap();
            if core.stopped {
                return;
            }
            let count = batch.admitted.len() as u64;
            core.stats.sending -= 1;
            core.stats.sending_events -= count;
            if let Some(ended) = verified {
                core.stats.sink_acknowledged += count;
                for admitted in batch.admitted {
                    core.stats.sample(ended.duration_since(admitted));
                }
            } else {
                core.stats.sink_failed += count;
            }
        }
        state.finished.notify_waiters();
    }
}

pub struct Application {
    state: Arc<Pipeline>,
    tasks: Vec<JoinHandle<()>>,
    server: JoinHandle<std::io::Result<()>>,
    server_stop: CancellationToken,
    pub address: SocketAddr,
}

impl Application {
    pub async fn wait_for_drain_request(&self) {
        self.state.draining.cancelled().await;
    }

    pub async fn start(config: Config) -> Result<Self, AppError> {
        let listener = TcpListener::bind(config.listen).await?;
        Self::start_bound(Pipeline::new(config)?, listener).await
    }

    async fn start_bound(state: Arc<Pipeline>, listener: TcpListener) -> Result<Self, AppError> {
        let address = listener.local_addr()?;
        let mut tasks = Vec::new();
        for _ in 0..state.limits.workers {
            tasks.push(tokio::spawn(worker(state.clone())));
        }
        for _ in 0..state.limits.senders {
            tasks.push(tokio::spawn(sender(state.clone())));
        }
        let router = Router::new()
            .route("/events", post(events))
            .route("/healthz", get(health))
            .route("/stats", get(stats))
            .with_state(state.clone());
        let server_stop = CancellationToken::new();
        let stop = server_stop.clone();
        state.core.lock().unwrap().ready_for_http = true;
        let server = tokio::spawn(async move {
            axum::serve(listener, router)
                .with_graceful_shutdown(stop.cancelled_owned())
                .await
        });
        Ok(Self {
            state,
            tasks,
            server,
            server_stop,
            address,
        })
    }

    pub async fn drain(&mut self) -> Stats {
        let deadline = self.state.begin_drain() + self.state.limits.drain_timeout;
        loop {
            let notified = self.state.finished.notified();
            tokio::pin!(notified);
            notified.as_mut().enable();
            let snapshot = self.state.snapshot();
            if snapshot.live_events() == 0 && snapshot.active_intake == 0 {
                break;
            }
            if timeout_at(deadline, notified).await.is_err() {
                self.state.force_drop();
                break;
            }
        }
        self.server_stop.cancel();
        for task in &self.tasks {
            task.abort();
        }
        for task in &mut self.tasks {
            let _ = task.await;
        }
        if timeout_at(deadline, &mut self.server).await.is_err() {
            self.server.abort();
            let _ = (&mut self.server).await;
        }
        self.state.core.lock().unwrap().stopped = true;
        self.state.snapshot()
    }
}

impl Drop for Application {
    fn drop(&mut self) {
        self.server_stop.cancel();
        self.server.abort();
        for task in &self.tasks {
            task.abort();
        }
    }
}

#[cfg(test)]
mod tests;
