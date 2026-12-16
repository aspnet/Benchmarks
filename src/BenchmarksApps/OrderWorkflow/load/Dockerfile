# Large v1 k6 load image. Build context is this load/ folder.
# Same grafana/k6 index digest as Gate 1, Gate 2.6 and Gate 3 (k6 v2.0.0).
FROM grafana/k6@sha256:632ddbc81a4a9fdc9e597da91ab1d8fcf1916dd988b43b4a4559d2f8d8e73d47
COPY journeys.js plan.js /k6/
COPY run.sh /k6/run_campaign.sh
ENTRYPOINT ["/bin/sh", "/k6/run_campaign.sh"]
