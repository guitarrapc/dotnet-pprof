#!/bin/bash
# Sends requests to the web sample (127.0.0.1:5199) for N seconds, so the profile has something to show.
end=$((SECONDS+${1:-40}))
while [ $SECONDS -lt $end ]; do curl -s 127.0.0.1:5199/cpu >/dev/null; curl -s 127.0.0.1:5199/alloc >/dev/null; curl -s 127.0.0.1:5199/lock >/dev/null; done
