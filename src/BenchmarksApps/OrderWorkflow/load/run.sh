#!/bin/sh
# Large v1 campaign run, inside the k6 container on CLIENT (operator-only;
# every lab session needs explicit user approval).
#
# Gate 3 smoke (run_smoke.sh) plus a ~1 s sampler (decision L6): host
# /proc/stat (not namespaced; the R12 generator-headroom criterion), the
# k6 container's cgroup usage_usec and host NIC counters. The measured window
# is located in two clocks: CLIENT uptime for the sampler and CLIENT epoch for
# aligning Crank's application CPU samples (analyzed by large_campaign.py).
# Env: TARGET_URL, STUB_URL, J1_RATE, WARMUP_S, MEASURE_S, RUN_SEED, ZIPF_S,
# RUN_LABEL.
set -u
: "${TARGET_URL:?TARGET_URL is required}" "${STUB_URL:?STUB_URL is required}"
cd /tmp || exit 90

up() { cut -d' ' -f1 /proc/uptime; }
sample() {
    while :; do
        t=$(up)
        cpu=$(head -n 1 /proc/stat)
        cg=$(awk '$1 == "usage_usec" { print $2 }' /sys/fs/cgroup/cpu.stat 2>/dev/null)
        net=$(awk -F'[: ]+' 'NR > 2 && $2 != "lo" { rx += $3; tx += $11 } END { printf "%.0f %.0f", rx, tx }' /proc/net/dev)
        echo "S $t ${cg:-0} $net $cpu"
        sleep 1
    done
}

echo "RUN_START schema=large-campaign-run-v1 label=${RUN_LABEL:-} target=$TARGET_URL stub=$STUB_URL j1=${J1_RATE:-} warmup=${WARMUP_S:-} measure=${MEASURE_S:-} seed=${RUN_SEED:-} zipf=${ZIPF_S:-}"
echo "RUN_ENV arch=$(uname -m) nproc=$(nproc) k6=$(k6 version 2>/dev/null | head -n 1 | tr ' ' '_')"
ok=0
for i in $(seq 1 30); do
    if [ "$(wget -q -T 5 -O - "$TARGET_URL/healthz" 2>/dev/null)" = "ready" ] \
        && wget -q -T 5 -O - "$STUB_URL/stats" >/dev/null 2>&1; then ok=1; break; fi
    sleep 1
done
if [ "$ok" != 1 ]; then echo "PREFLIGHT_FAIL"; echo "RUN_DONE"; exit 3; fi
echo "PREFLIGHT_OK"
sample &
sampler=$!
trap 'kill $sampler 2>/dev/null' EXIT INT TERM
sleep 2
echo "K6_BEGIN uptime=$(up) epoch=$(date +%s)"
k6 run --quiet /k6/journeys.js > /tmp/out.txt 2> /tmp/err.txt
rc=$?
echo "K6_END uptime=$(up) epoch=$(date +%s)"
kill "$sampler" 2>/dev/null
echo "K6_EXIT $rc"
grep '^LARGE_RESULT ' /tmp/out.txt
echo "K6_STDERR_LINES $(wc -l < /tmp/err.txt)"
tail -n 20 /tmp/err.txt | sed 's/^/K6ERR /'
sleep 2
echo "APP_STATS $(wget -q -T 10 -O - "$TARGET_URL/stats" 2>/dev/null | tr -d '\r\n')"
echo "STUB_STATS $(wget -q -T 10 -O - "$STUB_URL/stats" 2>/dev/null | tr -d '\r\n')"
echo "SALES_REPORT $(wget -q -T 10 -O - "$TARGET_URL/reports/sales" 2>/dev/null | tr -d '\r\n')"
echo "RUN_DONE"
# 99 = k6 thresholds crossed: the run completed but is invalid. The qualifier
# judges it from K6_EXIT; the job exit stays 0 so the session records it and
# continues. Any other nonzero k6 exit is a harness failure that stops it.
if [ "$rc" = 99 ]; then exit 0; fi
exit "$rc"
