#!/bin/bash
# run.sh <limit seconds> <harness arguments>: ends the process also when it is frozen.
limit=$1; shift
perl -e 'alarm shift; exec @ARGV' "$limit" dotnet "$(dirname "$0")/bin/Release/net10.0/MacSampler.dll" "$@"
code=$?
[ $code = 142 ] && echo "KILLED after ${limit}s: the whole process was frozen"
echo "exit $code"
