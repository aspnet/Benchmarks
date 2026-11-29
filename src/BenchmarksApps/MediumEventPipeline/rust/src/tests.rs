use super::*;
use axum::{body::Bytes, extract::ConnectInfo};
use serde_json::{Value, json};
use std::collections::BTreeSet;
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::TcpStream,
};

const TEST_BOUND: Duration = Duration::from_secs(5);

#[derive(Clone, Copy)]
enum Reply {
    Good,
    WrongId,
    False,
    WrongCount,
    Non200,
    Malformed,
    Extra,
    FloatCount,
    StringAcceptance,
    Hold,
}

struct SinkState {
    reply: Reply,
    batches: Mutex<Vec<(Value, usize)>>,
    peers: Mutex<HashSet<SocketAddr>>,
    release: CancellationToken,
}

struct TestSink {
    state: Arc<SinkState>,
    url: String,
    task: JoinHandle<()>,
}

async fn collect(
    AxumState(state): AxumState<Arc<SinkState>>,
    ConnectInfo(peer): ConnectInfo<SocketAddr>,
    body: Bytes,
) -> Response {
    let value: Value = serde_json::from_slice(&body).unwrap();
    {
        state.peers.lock().unwrap().insert(peer);
        state
            .batches
            .lock()
            .unwrap()
            .push((value.clone(), body.len()));
    }
    if matches!(state.reply, Reply::Hold) {
        state.release.cancelled().await;
    }
    let id = value["batchId"].as_str().unwrap();
    let count = value["records"].as_array().unwrap().len();
    let mut ack = json!({"batchId": id, "accepted": true, "recordCount": count});
    match state.reply {
        Reply::Good | Reply::Hold => {}
        Reply::WrongId => ack["batchId"] = json!(format!("rSTALE-b{}", &id[id.len() - 10..])),
        Reply::False => ack["accepted"] = json!(false),
        Reply::WrongCount => ack["recordCount"] = json!(count + 1),
        Reply::Non200 => return StatusCode::SERVICE_UNAVAILABLE.into_response(),
        Reply::Malformed => return (StatusCode::OK, "{broken").into_response(),
        Reply::Extra => ack["extra"] = json!(1),
        Reply::FloatCount => ack["recordCount"] = json!(count as f64),
        Reply::StringAcceptance => ack["accepted"] = json!("true"),
    }
    Json(ack).into_response()
}

impl TestSink {
    async fn start(reply: Reply) -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let url = format!("http://{}", listener.local_addr().unwrap());
        let state = Arc::new(SinkState {
            reply,
            batches: Mutex::new(Vec::new()),
            peers: Mutex::new(HashSet::new()),
            release: CancellationToken::new(),
        });
        let router = Router::new()
            .route("/batches", post(collect))
            .with_state(state.clone());
        let task = tokio::spawn(async move {
            axum::serve(
                listener,
                router.into_make_service_with_connect_info::<SocketAddr>(),
            )
            .await
            .unwrap();
        });
        Self { state, url, task }
    }

    fn outputs(&self) -> Vec<Value> {
        self.state
            .batches
            .lock()
            .unwrap()
            .iter()
            .flat_map(|(batch, _)| batch["records"].as_array().unwrap().clone())
            .collect()
    }
}

impl Drop for TestSink {
    fn drop(&mut self) {
        self.state.release.cancel();
        self.task.abort();
    }
}

fn event(id: usize) -> Value {
    json!({
        "eventId": format!("{id:08x}-1234-4234-8234-123456789abc"),
        "source": "sensor-01",
        "kind": "gauge",
        "valueMilli": 42500,
        "occurredUtc": "2026-10-12T10:00:00Z"
    })
}

fn input_bytes(id: usize) -> Vec<u8> {
    serde_json::to_vec(&event(id)).unwrap()
}

fn client() -> reqwest::Client {
    reqwest::Client::builder()
        .http1_only()
        .no_proxy()
        .timeout(TEST_BOUND)
        .build()
        .unwrap()
}

async fn app(sink: &TestSink, profile: Profile, held: bool) -> (Application, CancellationToken) {
    let config = Config::new(
        "127.0.0.1:0".parse().unwrap(),
        &sink.url,
        "test-run".into(),
        profile,
    )
    .unwrap();
    let state = Pipeline::new(config).unwrap();
    let gate = CancellationToken::new();
    if held {
        *state.held_workers.lock().unwrap() = Some(gate.clone());
    }
    let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
    (
        Application::start_bound(state, listener).await.unwrap(),
        gate,
    )
}

fn coherent(stats: &Stats, profile: Profile) {
    assert_eq!(
        stats.received,
        stats.active_intake
            + stats.invalid
            + stats.payload_too_large
            + stats.capacity_rejected_intake
            + stats.capacity_rejected_queue
            + stats.drain_rejected
            + stats.admitted_to_queue
    );
    assert_eq!(
        stats.admitted_to_queue,
        stats.duplicate
            + stats.drain_dropped
            + stats.live_events()
            + stats.sink_acknowledged
            + stats.sink_failed
    );
    let limits = profile.limits();
    assert!(stats.active_intake <= limits.intake as u64);
    assert!(stats.queued <= limits.queue as u64);
    assert!(stats.pending_batch <= limits.ready as u64);
    assert!(stats.sending <= limits.senders as u64);
    let mut previous = 0;
    for threshold in THRESHOLDS {
        let count = stats.latency_histogram_ms[&threshold.to_string()];
        assert!(count >= previous);
        previous = count;
    }
    assert_eq!(
        previous + stats.latency_histogram_ms["overflow"],
        stats.sink_acknowledged
    );
}

async fn snapshot(app: &Application, client: &reqwest::Client) -> Stats {
    let response = client
        .get(format!("http://{}/stats", app.address))
        .send()
        .await
        .unwrap();
    assert_eq!(response.status(), StatusCode::OK);
    let bytes = response.bytes().await.unwrap();
    let value: Value = serde_json::from_slice(&bytes).unwrap();
    assert_eq!(value.as_object().unwrap().len(), 20);
    assert_eq!(value["latencyHistogramMs"].as_object().unwrap().len(), 10);
    serde_json::from_slice(&bytes).unwrap()
}

async fn wait_stats(
    app: &Application,
    client: &reqwest::Client,
    profile: Profile,
    predicate: impl Fn(&Stats) -> bool,
) -> Stats {
    timeout(TEST_BOUND, async {
        loop {
            let stats = snapshot(app, client).await;
            coherent(&stats, profile);
            if predicate(&stats) {
                return stats;
            }
            tokio::task::yield_now().await;
        }
    })
    .await
    .expect("bounded wait for stats")
}

async fn submit(app: &Application, client: &reqwest::Client, value: &Value) -> StatusCode {
    let response = client
        .post(format!("http://{}/events", app.address))
        .header(header::CONTENT_TYPE, "application/json")
        .body(serde_json::to_vec(value).unwrap())
        .send()
        .await
        .unwrap();
    let status = response.status();
    let _ = response.bytes().await.unwrap();
    status
}

struct Wire {
    stream: TcpStream,
}

impl Wire {
    async fn connect(address: SocketAddr) -> Self {
        Self {
            stream: timeout(TEST_BOUND, TcpStream::connect(address))
                .await
                .unwrap()
                .unwrap(),
        }
    }

    async fn begin(&mut self, length: usize, partial: &[u8]) {
        let headers = format!(
            "POST /events HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: {length}\r\nConnection: keep-alive\r\n\r\n"
        );
        timeout(TEST_BOUND, async {
            self.stream.write_all(headers.as_bytes()).await.unwrap();
            self.stream.write_all(partial).await.unwrap();
        })
        .await
        .unwrap();
    }

    async fn response(&mut self) -> (u16, String, Value) {
        timeout(TEST_BOUND, async {
            let mut headers = Vec::new();
            while !headers.ends_with(b"\r\n\r\n") {
                let mut byte = [0];
                self.stream.read_exact(&mut byte).await.unwrap();
                headers.push(byte[0]);
                assert!(headers.len() < 16384);
            }
            let text = String::from_utf8(headers).unwrap();
            let status: u16 = text.split_whitespace().nth(1).unwrap().parse().unwrap();
            let length: usize = text
                .lines()
                .find_map(|line| {
                    line.split_once(':').and_then(|(name, value)| {
                        name.eq_ignore_ascii_case("content-length")
                            .then(|| value.trim().parse().unwrap())
                    })
                })
                .unwrap();
            let mut body = vec![0; length];
            self.stream.read_exact(&mut body).await.unwrap();
            (status, text, serde_json::from_slice(&body).unwrap())
        })
        .await
        .expect("response must arrive without completing an unfinished request")
    }

    async fn complete(&mut self, bytes: &[u8]) {
        timeout(TEST_BOUND, self.stream.write_all(bytes))
            .await
            .unwrap()
            .unwrap();
    }
}

#[test]
fn validation_rounding_boundaries_and_fifo_are_exact() {
    let lookup = fixed_lookup();
    for (source, value, expected, bucket) in [
        ("sensor-01", 42500_i64, 63750, "medium"),
        ("sensor-02", 3333, 2666, "low"),
        ("sensor-03", 60000, 120000, "high"),
        ("counter-01", 7000, 7000, "low"),
        ("counter-02", 12345, 123450, "high"),
        ("sensor-01", 1, 2, "low"),
        ("sensor-01", -1, -2, "low"),
        ("counter-01", 9999, 9999, "low"),
        ("counter-01", 10000, 10000, "medium"),
        ("counter-01", 99999, 99999, "medium"),
        ("counter-01", 100000, 100000, "high"),
        ("counter-02", -1_000_000_000_000, -10_000_000_000_000, "low"),
        ("counter-02", 1_000_000_000_000, 10_000_000_000_000, "high"),
    ] {
        let mut input = event(1);
        input["source"] = json!(source);
        input["valueMilli"] = json!(value);
        let event = validate(&serde_json::to_vec(&input).unwrap(), &lookup).unwrap();
        let output = enrich(event, lookup[source]);
        assert_eq!(output.enriched_value_milli, expected);
        assert_eq!(output.bucket, bucket);
        assert_eq!(output.category, lookup[source].category);
        assert!(DateTime::parse_from_rfc3339(&output.processed_utc).is_ok());
    }
    let good = String::from_utf8(input_bytes(1)).unwrap();
    for literal in ["42.0", "42e0", "true", "\"42\"", "null", "1000000000001"] {
        let bad = good.replace("42500", literal);
        assert!(validate(bad.as_bytes(), &lookup).is_err(), "{literal}");
    }
    assert_eq!(
        validate(good.replace("42500", "-0").as_bytes(), &lookup)
            .unwrap()
            .value_milli,
        0
    );
    for timestamp in [
        "2026-10-12T10:00:00+00:00",
        "2026-10-12T10:00:00z",
        "2026-10-12 10:00:00Z",
        "2026-02-30T10:00:00Z",
        "2026-10-12T10:00:00.Z",
        "2026-10-12T25:00:00Z",
    ] {
        let bad = good.replace("2026-10-12T10:00:00Z", timestamp);
        assert!(validate(bad.as_bytes(), &lookup).is_err(), "{timestamp}");
    }
    let duplicate_field = good.replacen('{', "{\"kind\":\"gauge\",", 1);
    assert!(validate(duplicate_field.as_bytes(), &lookup).is_err());
    for bytes in [
        b"[]".as_slice(),
        b"[\"00000000-0000-0000-0000-000000000000\",\"sensor-01\",\"gauge\",1,\"2026-10-12T10:00:00Z\"]",
        b"true",
        b"{",
        b"{}",
    ] {
        assert!(validate(bytes, &lookup).is_err());
    }
    let mut window = ReservationWindow::new(3);
    assert!(window.reserve("a"));
    assert!(window.reserve("b"));
    assert!(window.reserve("c"));
    assert!(!window.reserve("a"));
    assert!(window.reserve("d"));
    assert!(!window.ids.contains("a"));
    assert!(window.reserve("a"));
    assert_eq!(window.ids.len(), 3);
}

#[test]
fn acknowledgments_and_histogram_have_strict_shapes_and_units() {
    let id = "rtest-b0000000001";
    assert!(valid_ack(
        br#"{"batchId":"rtest-b0000000001","accepted":true,"recordCount":2}"#,
        id,
        2
    ));
    for bad in [
        r#"{"batchId":"rstale-b0000000001","accepted":true,"recordCount":2}"#,
        r#"{"batchId":"rtest-b0000000001","accepted":false,"recordCount":2}"#,
        r#"{"batchId":"rtest-b0000000001","accepted":"true","recordCount":2}"#,
        r#"{"batchId":"rtest-b0000000001","accepted":true,"recordCount":2.0}"#,
        r#"{"batchId":"rtest-b0000000001","accepted":true,"recordCount":1}"#,
        r#"{"batchId":"rtest-b0000000001","accepted":true,"recordCount":2,"extra":0}"#,
        r#"{"batchId":"rtest-b0000000001","accepted":true,"accepted":true,"recordCount":2}"#,
        r#"["rtest-b0000000001",true,2]"#,
        "{}",
        "null",
        "{bad",
    ] {
        assert!(!valid_ack(bad.as_bytes(), id, 2), "{bad}");
    }
    let mut stats = Stats::initialized();
    stats.sample(Duration::from_millis(37));
    assert_eq!(stats.latency_histogram_ms["25"], 0);
    assert_eq!(stats.latency_histogram_ms["50"], 1);
    assert_eq!(stats.latency_histogram_ms["5000"], 1);
    assert_eq!(stats.latency_histogram_ms["overflow"], 0);
    stats.sample(Duration::from_micros(5_000_001));
    stats.sample(Duration::from_millis(5000));
    assert_eq!(stats.latency_histogram_ms["5000"], 2);
    assert_eq!(stats.latency_histogram_ms["overflow"], 1);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn unfinished_intake_rejection_arrives_before_body_completion_and_recovers() {
    let sink = TestSink::start(Reply::Good).await;
    let (mut app, gate) = app(&sink, Profile::Small, true).await;
    let client = client();
    let mut first = Wire::connect(app.address).await;
    let mut second = Wire::connect(app.address).await;
    let one = input_bytes(1);
    let two = input_bytes(2);
    first.begin(one.len(), &one[..1]).await;
    second.begin(two.len(), &two[..1]).await;
    wait_stats(&app, &client, Profile::Small, |s| s.active_intake == 2).await;

    let mut rejected = Wire::connect(app.address).await;
    rejected.begin(1000, b"{").await;
    let (status, headers, _) = rejected.response().await;
    assert_eq!(status, 429);
    assert!(headers.to_ascii_lowercase().contains("retry-after: 1"));
    assert!(headers.to_ascii_lowercase().contains("connection: close"));
    // The rejected body is still unfinished and its client is still connected.
    let stats = snapshot(&app, &client).await;
    coherent(&stats, Profile::Small);
    assert_eq!(stats.active_intake, 2);
    assert_eq!(stats.capacity_rejected_intake, 1);

    first.complete(&one[1..]).await;
    assert_eq!(first.response().await.0, 202);
    second.complete(&two[1..]).await;
    assert_eq!(second.response().await.0, 202);
    let three = input_bytes(3);
    first.begin(three.len(), &three).await;
    assert_eq!(first.response().await.0, 202);
    gate.cancel();
    wait_stats(&app, &client, Profile::Small, |s| s.sink_acknowledged == 3).await;
    let final_stats = app.drain().await;
    coherent(&final_stats, Profile::Small);
    assert_eq!(final_stats.active_intake, 0);
    assert_eq!(final_stats.drain_dropped, 0);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn sequential_saturation_is_four_not_six_and_reuses_connection_after_recovery() {
    let sink = TestSink::start(Reply::Good).await;
    let (mut app, gate) = app(&sink, Profile::Small, true).await;
    let client = client();
    let mut wire = Wire::connect(app.address).await;
    for id in 1..=7 {
        let body = input_bytes(id);
        wire.begin(body.len(), &body).await;
        let (status, headers, _) = wire.response().await;
        assert_eq!(status, if id <= 4 { 202 } else { 429 });
        assert!(!headers.to_ascii_lowercase().contains("connection: close"));
        if id > 4 {
            assert!(headers.to_ascii_lowercase().contains("retry-after: 1"));
        }
        coherent(&snapshot(&app, &client).await, Profile::Small);
    }
    let stats = snapshot(&app, &client).await;
    assert_eq!(stats.received, 7);
    assert_eq!(stats.queued, 4);
    assert_eq!(stats.admitted_to_queue, 4);
    assert_eq!(stats.capacity_rejected_queue, 3);
    assert_eq!(stats.capacity_rejected_intake, 0);
    assert_eq!(stats.active_intake, 0);
    gate.cancel();
    wait_stats(&app, &client, Profile::Small, |s| s.sink_acknowledged == 4).await;
    let body = input_bytes(8);
    wire.begin(body.len(), &body).await;
    assert_eq!(wire.response().await.0, 202);
    wait_stats(&app, &client, Profile::Small, |s| s.sink_acknowledged == 5).await;
    assert_eq!(sink.state.peers.lock().unwrap().len(), 1);
    let stats = app.drain().await;
    coherent(&stats, Profile::Small);
    assert_eq!(stats.drain_dropped, 0);
    assert_eq!(stats.live_events(), 0);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn invalid_payloads_never_reserve_ids_and_streaming_body_cap_releases_intake() {
    let sink = TestSink::start(Reply::Good).await;
    let (mut app, _) = app(&sink, Profile::Small, false).await;
    let client = client();
    for field in ["eventId", "source", "kind", "valueMilli", "occurredUtc"] {
        let mut input = event(99);
        input.as_object_mut().unwrap().remove(field);
        assert_eq!(submit(&app, &client, &input).await, StatusCode::BAD_REQUEST);
    }
    for (field, value) in [
        ("eventId", json!("not-a-uuid")),
        ("source", json!("unknown")),
        ("kind", json!("Gauge")),
        ("valueMilli", json!(1.5)),
        ("valueMilli", json!(true)),
        ("valueMilli", json!("100")),
        ("occurredUtc", json!("2026-10-12T10:00:00+00:00")),
        ("extra", json!(1)),
    ] {
        let mut input = event(99);
        input[field] = value;
        assert_eq!(submit(&app, &client, &input).await, StatusCode::BAD_REQUEST);
    }
    let mut too_large = Wire::connect(app.address).await;
    too_large.begin(MAX_BODY + 1, b"{").await;
    assert_eq!(too_large.response().await.0, 413);
    let mut chunked = Wire::connect(app.address).await;
    let headers = b"POST /events HTTP/1.1\r\nHost: localhost\r\nTransfer-Encoding: chunked\r\n\r\n";
    chunked.complete(headers).await;
    chunked.complete(b"4001\r\n").await;
    chunked.complete(&vec![b'x'; MAX_BODY + 1]).await;
    assert_eq!(chunked.response().await.0, 413);
    assert_eq!(
        submit(&app, &client, &event(99)).await,
        StatusCode::ACCEPTED
    );
    let stats = wait_stats(&app, &client, Profile::Small, |s| s.sink_acknowledged == 1).await;
    assert_eq!(stats.invalid, 13);
    assert_eq!(stats.payload_too_large, 2);
    assert_eq!(stats.duplicate, 0);
    assert_eq!(stats.active_intake, 0);
    let final_stats = app.drain().await;
    coherent(&final_stats, Profile::Small);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn disconnect_releases_intake_and_normalized_fifo_duplicates_do_not_refresh() {
    let sink = TestSink::start(Reply::Good).await;
    let (mut app, _) = app(&sink, Profile::Small, false).await;
    let client = client();
    let mut abandoned = Wire::connect(app.address).await;
    abandoned.begin(1000, b"{").await;
    wait_stats(&app, &client, Profile::Small, |s| s.active_intake == 1).await;
    drop(abandoned);
    wait_stats(&app, &client, Profile::Small, |s| {
        s.active_intake == 0 && s.invalid == 1
    })
    .await;
    for (submitted, (id, value)) in [(10, 1), (11, 2), (12, 3), (10, 999), (13, 4), (10, -1)]
        .into_iter()
        .enumerate()
    {
        let mut input = event(id);
        if submitted == 0 {
            input["eventId"] = json!(input["eventId"].as_str().unwrap().to_ascii_uppercase());
        }
        input["valueMilli"] = json!(value);
        assert_eq!(submit(&app, &client, &input).await, StatusCode::ACCEPTED);
        wait_stats(&app, &client, Profile::Small, |s| {
            s.batched + s.duplicate == submitted as u64 + 1
        })
        .await;
    }
    wait_stats(&app, &client, Profile::Small, |s| s.sink_acknowledged == 5).await;
    let final_stats = app.drain().await;
    coherent(&final_stats, Profile::Small);
    assert_eq!(final_stats.duplicate, 1);
    assert_eq!(final_stats.batched, 5);
    let matching: Vec<_> = sink
        .outputs()
        .into_iter()
        .filter(|output| output["eventId"] == event(10)["eventId"])
        .collect();
    assert_eq!(matching.len(), 2);
    assert_eq!(
        matching
            .iter()
            .map(|value| value["enrichedValueMilli"].as_i64().unwrap())
            .collect::<BTreeSet<_>>(),
        BTreeSet::from([-2, 2])
    );
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn every_ack_failure_is_whole_batch_no_retry_and_no_latency_sample() {
    for reply in [
        Reply::WrongId,
        Reply::False,
        Reply::WrongCount,
        Reply::Non200,
        Reply::Malformed,
        Reply::Extra,
        Reply::FloatCount,
        Reply::StringAcceptance,
        Reply::Hold,
    ] {
        let sink = TestSink::start(reply).await;
        let (mut app, _) = app(&sink, Profile::Small, false).await;
        let client = client();
        for id in 1..=2 {
            assert_eq!(
                submit(&app, &client, &event(id)).await,
                StatusCode::ACCEPTED
            );
        }
        let stats = wait_stats(&app, &client, Profile::Small, |s| s.sink_failed == 2).await;
        assert_eq!(stats.sink_acknowledged, 0);
        assert_eq!(stats.latency_histogram_ms["5000"], 0);
        assert_eq!(stats.latency_histogram_ms["overflow"], 0);
        assert_eq!(sink.state.batches.lock().unwrap().len(), 1);
        let final_stats = app.drain().await;
        coherent(&final_stats, Profile::Small);
        assert_eq!(final_stats.drain_dropped, 0);
        assert_eq!(sink.state.batches.lock().unwrap().len(), 1);
    }
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn ready_buffer_backpressure_and_drain_have_no_disappearing_or_double_terminal_events() {
    let sink = TestSink::start(Reply::Hold).await;
    let (mut app, _) = app(&sink, Profile::Small, false).await;
    let client = client();
    for id in 1..=8 {
        assert_eq!(
            submit(&app, &client, &event(id)).await,
            StatusCode::ACCEPTED
        );
        wait_stats(&app, &client, Profile::Small, |s| s.batched >= id as u64).await;
    }
    let stats = wait_stats(&app, &client, Profile::Small, |s| {
        s.sending == 1 && s.pending_batch == 2 && s.in_flight == 2
    })
    .await;
    assert_eq!(stats.sending_events, 2);
    assert_eq!(stats.pending_batch_events, 4);
    for id in 9..=12 {
        assert_eq!(
            submit(&app, &client, &event(id)).await,
            StatusCode::ACCEPTED
        );
    }
    assert_eq!(
        submit(&app, &client, &event(13)).await,
        StatusCode::TOO_MANY_REQUESTS
    );
    let stats = snapshot(&app, &client).await;
    coherent(&stats, Profile::Small);
    assert_eq!(stats.queued, 4);
    assert_eq!(stats.capacity_rejected_queue, 1);
    app.state.begin_drain();
    let mut rejected = Wire::connect(app.address).await;
    rejected.begin(1000, b"{").await;
    assert_eq!(rejected.response().await.0, 503);
    let final_stats = app.drain().await;
    coherent(&final_stats, Profile::Small);
    assert!(final_stats.drain_dropped > 0);
    assert_eq!(final_stats.live_events(), 0);
    assert_eq!(final_stats.pending_batch, 0);
    assert_eq!(final_stats.sending, 0);
    assert_eq!(final_stats.drain_rejected, 1);
    assert_eq!(
        final_stats.sink_failed + final_stats.drain_dropped,
        final_stats.admitted_to_queue
    );
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn drain_cancels_partial_intakes_and_flushes_partial_batches_without_timer_wait() {
    let sink = TestSink::start(Reply::Good).await;
    let (mut app, _) = app(&sink, Profile::Production, false).await;
    let client = client();
    assert_eq!(
        client
            .get(format!("http://{}/healthz", app.address))
            .send()
            .await
            .unwrap()
            .status(),
        StatusCode::OK
    );
    assert_eq!(submit(&app, &client, &event(1)).await, StatusCode::ACCEPTED);
    wait_stats(&app, &client, Profile::Production, |s| {
        s.in_flight == 1 && s.batched == 1
    })
    .await;
    let mut unfinished = Wire::connect(app.address).await;
    unfinished.begin(1000, b"{").await;
    wait_stats(&app, &client, Profile::Production, |s| s.active_intake == 1).await;
    app.state.begin_drain();
    assert_eq!(unfinished.response().await.0, 503);
    assert_eq!(
        client
            .get(format!("http://{}/healthz", app.address))
            .send()
            .await
            .unwrap()
            .status(),
        StatusCode::SERVICE_UNAVAILABLE
    );
    let final_stats = app.drain().await;
    coherent(&final_stats, Profile::Production);
    assert_eq!(final_stats.sink_acknowledged, 1);
    assert_eq!(final_stats.drain_rejected, 1);
    assert_eq!(final_stats.active_intake, 0);
    assert_eq!(final_stats.drain_dropped, 0);
    assert_eq!(final_stats.live_events(), 0);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn held_workers_force_drop_is_bounded_and_all_gauges_clear() {
    let sink = TestSink::start(Reply::Hold).await;
    let (mut app, _) = app(&sink, Profile::Small, true).await;
    let client = client();
    for id in 1..=4 {
        assert_eq!(
            submit(&app, &client, &event(id)).await,
            StatusCode::ACCEPTED
        );
    }
    assert_eq!(snapshot(&app, &client).await.queued, 4);
    let final_stats = timeout(TEST_BOUND, app.drain()).await.unwrap();
    coherent(&final_stats, Profile::Small);
    assert_eq!(final_stats.drain_dropped, 4);
    assert_eq!(final_stats.sink_failed, 0);
    assert_eq!(final_stats.live_events(), 0);
    assert_eq!(final_stats.pending_batch, 0);
    assert_eq!(final_stats.sending, 0);
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn concurrent_conflicting_duplicates_compute_one_eligible_winner() {
    let sink = TestSink::start(Reply::Good).await;
    let (mut app, _) = app(&sink, Profile::Production, false).await;
    let client = client();
    let mut tasks = tokio::task::JoinSet::new();
    for index in 0..40 {
        let client = client.clone();
        let url = format!("http://{}/events", app.address);
        tasks.spawn(async move {
            let mut input = event(0xabcdef);
            input["valueMilli"] = json!(index - 20);
            if index % 2 == 0 {
                input["eventId"] = json!(input["eventId"].as_str().unwrap().to_ascii_uppercase());
            }
            client
                .post(url)
                .body(serde_json::to_vec(&input).unwrap())
                .send()
                .await
                .unwrap()
                .status()
        });
    }
    while let Some(result) = tasks.join_next().await {
        assert_eq!(result.unwrap(), StatusCode::ACCEPTED);
    }
    wait_stats(&app, &client, Profile::Production, |s| {
        s.duplicate == 39 && s.batched == 1
    })
    .await;
    let stats = app.drain().await;
    coherent(&stats, Profile::Production);
    assert_eq!(stats.sink_acknowledged, 1);
    let outputs = sink.outputs();
    assert_eq!(outputs.len(), 1);
    assert_eq!(outputs[0]["eventId"], event(0xabcdef)["eventId"]);
    let result = outputs[0]["enrichedValueMilli"].as_i64().unwrap();
    assert!((-20_i64..20).any(|value| {
        let product = value * 1500;
        let rounded = (product.abs() + 500) / 1000;
        result == if product < 0 { -rounded } else { rounded }
    }));
}

#[tokio::test(flavor = "multi_thread", worker_threads = 4)]
async fn large_records_flush_by_full_serialized_bytes_and_outputs_are_not_cached() {
    let sink = TestSink::start(Reply::Good).await;
    let (mut app, _) = app(&sink, Profile::Production, false).await;
    let client = client();
    let occurred = format!("2026-10-12T10:00:00.{}Z", "1".repeat(12000));
    for id in 1..=120 {
        let mut input = event(id);
        input["occurredUtc"] = json!(occurred);
        input["valueMilli"] = json!(id as i64 - 61);
        assert_eq!(submit(&app, &client, &input).await, StatusCode::ACCEPTED);
    }
    wait_stats(&app, &client, Profile::Production, |s| s.batched == 120).await;
    // Before the 500-record count trigger, full envelopes have already flushed.
    assert!(!sink.state.batches.lock().unwrap().is_empty());
    let stats = app.drain().await;
    coherent(&stats, Profile::Production);
    assert_eq!(stats.sink_acknowledged, 120);
    let batches = sink.state.batches.lock().unwrap();
    let mut ids = BTreeSet::new();
    for (batch, bytes) in batches.iter() {
        assert!(*bytes <= 262144);
        assert_eq!(batch.as_object().unwrap().len(), 3);
        let id = batch["batchId"].as_str().unwrap();
        assert!(id.starts_with("rtest-run-b"));
        assert_eq!(id.len(), "rtest-run-b".len() + 10);
        assert!(ids.insert(id));
        let records = batch["records"].as_array().unwrap();
        assert!(records.len() <= 500);
        for output in records {
            assert_eq!(output.as_object().unwrap().len(), 8);
            assert_eq!(output["occurredUtc"], occurred);
            assert_eq!(output["category"], "temperature");
            assert_eq!(output["source"], "sensor-01");
            assert_eq!(output["kind"], "gauge");
            let event_id = output["eventId"].as_str().unwrap();
            let index = i64::from_str_radix(&event_id[..8], 16).unwrap();
            let product = (index - 61) * 1500;
            let magnitude = (product.abs() + 500) / 1000;
            let expected = if product < 0 { -magnitude } else { magnitude };
            assert_eq!(output["enrichedValueMilli"], expected);
            assert_eq!(output["bucket"], "low");
            let processed = output["processedUtc"].as_str().unwrap();
            assert!(processed.ends_with('Z'));
            assert!(DateTime::parse_from_rfc3339(processed).is_ok());
        }
    }
}
