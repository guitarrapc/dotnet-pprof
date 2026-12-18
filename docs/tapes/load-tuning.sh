#!/usr/bin/env bash
# Sends requests to the TuningWeb sample for N seconds: 4 clients search, 2 clients ask for reports.
# Usage: load-tuning.sh [seconds] [base url]
seconds="${1:-30}"; base="${2:-http://127.0.0.1:5300}"
end=$((SECONDS + seconds))
search() { while [ $SECONDS -lt $end ]; do curl -s "$base/search?q=ultra%20chair%20model%204999" >/dev/null; done; }
report() { local n=0; while [ $SECONDS -lt $end ]; do n=$((n + 1)); curl -s "$base/report?id=$((n % 100))&t=$(date +%s%N)" >/dev/null; done; }
for _ in 1 2 3 4; do search & done
for _ in 1 2; do report & done
wait
