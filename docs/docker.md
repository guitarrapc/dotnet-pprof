# Docker: an accurate cpu profile

Docker blocks `perf_event_open` by default. dotnet-pprof then takes the cpu profile from the .NET runtime's sampler, where the order of short functions is only a guide. One setting gives you the accurate one:

```console
$ docker run --cap-add PERFMON ...
```

In Compose, on the service:

```yaml
cap_add:
  - PERFMON
```

Run the app as a non-root user, for example with `USER $APP_UID` in the Dockerfile: Microsoft's .NET images run as root unless you say so. [Why it matters](#what-the-setting-allows).

## Try it

With this repository, Docker and Go ([Dockerfile](../Dockerfile), [compose.yaml](../compose.yaml)). The commands are for bash; on Windows, use Git Bash:

```console
$ docker compose up --build -d
$ curl -s -o /dev/null --retry 20 --retry-all-errors --retry-delay 1 http://127.0.0.1:5199/cpu   # wait until it answers
$ while true; do curl -s -o /dev/null http://127.0.0.1:5199/cpu; done & load=$!
$ go tool pprof -top "http://127.0.0.1:5199/debug/pprof/profile?seconds=10"
$ kill $load; docker compose down
```

The lines above the table say who recorded it:

| Line | Meaning |
|---|---|
| `on-CPU, sampled by the OS` | The accurate one |
| `cpu from the .NET runtime's SampleProfiler, because ...` | The OS sampler could not run; the text after `because` says why |

In this sample most of the time is SHA-256 in OpenSSL. The accurate profile shows it, in `[libcrypto.so.3]`. Without the setting there is no such entry: the time is at the endpoint that called it, `dynamicClass.lambda_method1`.

## Still refused?

The host has a limit too, and a container cannot change it. On a Linux host, see it with `cat /proc/sys/kernel/perf_event_paranoid`. With Docker Desktop the limit is that of its Linux VM. Ask the running sample, also from Git Bash:

```console
$ MSYS_NO_PATHCONV=1 docker compose exec -T app cat /proc/sys/kernel/perf_event_paranoid
```

With `--cap-add PERFMON` and a non-root user, each profile comes from:

| Value | `profile` (cpu) | `wall` | `block` |
|---|---|---|---|
| 1 or lower | OS | OS | OS |
| 2 (on Ubuntu 3 too) | OS | runtime's sampler | refused |
| 4 (Ubuntu's default) | runtime's sampler | runtime's sampler | refused |

For an accurate cpu profile, set it to 2 on the Linux host: `sudo sysctl kernel.perf_event_paranoid=2`. Docker Desktop on Windows had 2 already when we tried it.

This holds until the host restarts. It applies to the whole host: every user there can then profile their own processes. On a development machine that you cannot change, a root user in the container (`--user 0`) works without it, but see below.

## What the setting allows

- **Non-root user:** the app can profile itself. It could not sample the rest of the host when we tried it: the process does not hold the capability, Docker only stops blocking the call.
- **Root in the container:** the process does hold it, and could sample every process on the host, and the kernel. Do not run a production container like that.

You do not need `--privileged` or `seccomp=unconfined`, which open far more. Protect `/debug/pprof` in production as anywhere else: `RequireAuthorization()`, or a port that is not public.

Tested with Docker Engine 29 on Linux x64 (Ubuntu too), and Docker Desktop on Windows x64. Not tested: Docker Desktop on macOS, Podman, Kubernetes (there the setting is `securityContext.capabilities.add: ["PERFMON"]`).
