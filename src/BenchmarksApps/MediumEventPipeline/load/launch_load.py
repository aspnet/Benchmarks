#!/usr/bin/env python3
"""One load role, separate warmup/measurement namespaces and retained summaries."""

import json
import math
import os
from pathlib import Path
import shutil
import subprocess
import time
from urllib.request import Request, urlopen
from urllib.error import HTTPError, URLError


def schedule_delta(submitted, dropped, rate, seconds):
    if any(type(value) not in (int, float) or not math.isfinite(value)
           or value < 0 or int(value) != value for value in (submitted, dropped)):
        raise RuntimeError("iteration counters must be nonnegative integers")
    return int(submitted + dropped) - rate * seconds


def check_load_window(summary, rate, seconds, vus):
    configuration = summary["medium"]
    if (configuration["executor"] != "constant-arrival-rate"
            or configuration["rate"] != rate
            or configuration["configuredIterationsPerSecond"] != rate
            or configuration["seconds"] != seconds
            or configuration["preAllocatedVUs"] != vus or configuration["maxVUs"] != vus):
        raise RuntimeError("native load configuration does not match the requested window")
    duration = summary["state"]["testRunDurationMs"]
    if (type(duration) not in (int, float) or not math.isfinite(duration)
            or duration < seconds * 1000):
        raise RuntimeError("native load did not complete the requested duration")
    metrics = summary["metrics"]
    submitted = metrics["event_submitted"]["values"]["count"]
    iterations = metrics["iterations"]["values"]["count"]
    dropped = metrics.get("dropped_iterations", {"values": {"count": 0}})["values"]["count"]
    delta = schedule_delta(submitted, dropped, rate, seconds)
    schedule_delta(iterations, 0, rate, seconds)
    if iterations != submitted:
        raise RuntimeError("native completed iterations do not match submitted events")
    # The timer and duration-context cancellation race at the executor boundary.
    # Native dropped_iterations, not nominal count differences, counts unstarted work.
    return {"expectedIterations": rate * seconds, "scheduleDelta": delta,
            "nativeIterations": iterations, "nativeRunDurationMs": duration}


def run_phases(root):
    failures, total = [], 0
    for phase, seconds in (("warmup", 30), ("measurement", 60)):
        directory = root / phase
        directory.mkdir()
        environment = dict(os.environ, PHASE=phase, DURATION_SECONDS=str(seconds))
        completed = subprocess.run(
            [os.environ["MEDIUM_K6"], "run", "--quiet", "--no-usage-report",
             "--address", "127.0.0.1:0", str(root / "load.js")],
            cwd=directory, env=environment, timeout=seconds + 30)
        if not (directory / "summary.json").is_file():
            raise RuntimeError(f"{phase} k6 exit {completed.returncode} produced no summary")
        summary = json.loads((directory / "summary.json").read_bytes())
        shutil.copyfile(directory / "summary.json", root / f"{phase}-summary.json")
        metrics = summary["metrics"]
        submitted = metrics["event_submitted"]["values"]["count"]
        admitted = metrics["intake_accepted"]["values"]["count"]
        rejected = metrics["intake_capacity_rejected"]["values"]["count"]
        unexpected = metrics["intake_unexpected"]["values"]["count"]
        errors = metrics["script_errors"]["values"]["count"]
        dropped = metrics.get("dropped_iterations", {"values": {"count": 0}})["values"]["count"]
        window = check_load_window(summary, int(environment["RATE"]), seconds,
                                   int(environment.get("PREALLOCATED_VUS", "128")))
        total += submitted
        if (completed.returncode != 0 or submitted != admitted
                or any((rejected, unexpected, errors, dropped))):
            failures.append(f"{phase} exit={completed.returncode}: submitted={submitted} admitted={admitted} "
                            f"rejected={rejected} unexpected={unexpected} errors={errors} dropped={dropped} "
                            f"scheduleDelta={window['scheduleDelta']}")
    return total, failures


def stats(url):
    with urlopen(url + "/stats", timeout=5) as response:
        return json.loads(response.read(262145))


def wait_for_health(url, seconds):
    deadline = time.monotonic() + seconds
    last_error = None
    while True:
        try:
            with urlopen(url + "/healthz", timeout=5) as response:
                if response.status != 200:
                    raise RuntimeError(f"Unexpected health status: {response.status}")
                return
        except HTTPError as error:
            if error.code not in (502, 503, 504):
                raise
            last_error = error
        except (URLError, TimeoutError) as error:
            last_error = error
        if time.monotonic() >= deadline:
            raise RuntimeError(f"Application health did not become ready within {seconds}s") from last_error
        time.sleep(1)


def main(phases_runner=None):
    root = Path(__file__).resolve().parent
    wait = int(os.environ.get("MEDIUM_WAIT_FOR_HEALTH_SECONDS", "0"))
    if not 0 <= wait <= 900:
        raise ValueError("MEDIUM_WAIT_FOR_HEALTH_SECONDS must be in 0..900")
    if wait:
        print(f"Waiting up to {wait}s for native application health", flush=True)
        wait_for_health(os.environ["TARGET_URL"].rsplit("/", 1)[0], wait)
    event = json.loads(os.environ["MEDIUM_PREWARM_EVENT"])
    with urlopen(Request(os.environ["TARGET_URL"], data=json.dumps(event).encode(),
                         headers={"Content-Type": "application/json"}), timeout=5) as response:
        if response.status != 202 or json.loads(response.read(16385)) != {"eventId": event["eventId"]}:
            raise RuntimeError("end-to-end readiness probe was not admitted correctly")
    deadline = time.monotonic() + 15
    while True:
        application = stats(os.environ["TARGET_URL"].rsplit("/", 1)[0])
        if application["sinkAcknowledged"] == 1:
            break
        if application["sinkFailed"] or application["drainDropped"] or time.monotonic() >= deadline:
            raise RuntimeError("end-to-end readiness probe did not finish cleanly")
        time.sleep(0.1)
    (root / "prewarm.json").write_text(json.dumps(
        {"input": event, "acknowledgedEvents": 1, "stats": application}, indent=2) + "\n")
    total, failures = (phases_runner or run_phases)(root)
    total += 1
    deadline = time.monotonic() + 15
    gauges = ("queued", "inFlight", "pendingBatch", "pendingBatchEvents", "sending", "sendingEvents",
              "activeIntake")
    while True:
        application = stats(os.environ["TARGET_URL"].rsplit("/", 1)[0])
        if all(application[key] == 0 for key in gauges):
            break
        if time.monotonic() >= deadline:
            failures.append("application did not settle before the observation deadline")
            break
        time.sleep(0.1)
    receiver = stats(os.environ["MEDIUM_RECEIVER_URL"])
    for name, value in (("application", application), ("receiver", receiver)):
        (root / f"{name}-stats.json").write_text(json.dumps(value, indent=2) + "\n")
    if (application["received"] != total or application["admittedToQueue"] != total
            or application["sinkAcknowledged"] != total
            or any(application[key] for key in ("invalid", "payloadTooLarge", "duplicate",
                                               "capacityRejectedIntake", "capacityRejectedQueue",
                                               "drainRejected", "sinkFailed", "drainDropped"))):
        failures.append("application terminal counters do not reconcile with submitted events")
    if (receiver["runId"] != os.environ["MEDIUM_RUN"] or receiver["acceptedRecords"] != total
            or receiver["receivedBatches"] != receiver["acceptedBatches"]
            or any(receiver[key] for key in ("activeBatches", "invalidBatches", "payloadTooLargeBatches",
                                            "capacityRejectedBatches", "abortedBatches"))):
        failures.append("receiver counters do not reconcile with submitted events")
    if failures:
        raise RuntimeError("; ".join(failures))


if __name__ == "__main__":
    main()
