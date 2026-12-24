#!/bin/bash
# watch.sh <harness arguments>: when the output stops for 25 s, shows where every thread is, and ends the process.
log=$(mktemp)
dotnet "$(dirname "$0")/bin/Release/net10.0/MacSampler.dll" "$@" >"$log" 2>&1 &
pid=$!
size=-1; quiet=0
while kill -0 $pid 2>/dev/null; do
  sleep 1
  now=$(wc -c <"$log")
  if [ "$now" = "$size" ]; then quiet=$((quiet + 1)); else quiet=0; size=$now; fi
  if [ $quiet -ge 25 ]; then
    echo "FROZEN: no output for 25 s"
    ps -M $pid | awk '{print $NF, $0}' | cut -c1-150 | head -60
    ${SUDO:-} sample $pid 1 -mayDie -file /tmp/sample.txt >/dev/null 2>&1
    awk '/^Call graph/,/^Total number/' /tmp/sample.txt | cut -c1-190 | head -700
    kill -9 $pid; break
  fi
done
wait $pid; echo "exit $?"
cat "$log" | grep -v alive | cut -c1-500; grep alive "$log" | tail -1
