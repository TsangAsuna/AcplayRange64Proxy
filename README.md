# AcplayRange64Proxy

Fix for the dandanplay Acplay streamer answering **HTTP 500** to any *bounded*
`Range` request whose start or end crosses `2,147,483,647` (Int32), which makes
Erika / any strict HTTP client unable to resume playback past ~2 GiB
(kaedei/dandanplay#31).

A tiny standalone reverse proxy that rewrites only the broken request shapes
and forwards everything else verbatim. **No client change needed** — point the
player (NipaPlay dandanplay media library, mpv, VLC, ffmpeg…) at the proxy.

## Root cause

`Acplay` (the dandanplay streaming host, `Kaedei.Acplay.Client.WebHost`)
parses both bounds of `Range: bytes=a-b` with `Int32`. Any bound ≥ 2,147,483,647
throws `System.OverflowException` inside `PartialContentResponse..ctor` and the
endpoint answers **500**. Open-ended ranges (`bytes=a-`) are served correctly
from any anchor, at full speed, because only the start bound is parsed.

| Client request                | Direct to Acplay      | Through this proxy            |
| ----------------------------- | --------------------- | ----------------------------- |
| `bytes=0-4095` (inside Int32) | 206                   | 206 (verbatim)                |
| `bytes=2300000000-2300004095` | **500** Overflow      | 206 (open-ended from anchor, body capped) |
| `bytes=2147480000-2147484095` | **500** Overflow      | 206 (open-ended from anchor, body capped) |
| `bytes=-7898` (suffix)        | **500** Overflow      | 206 (total probed, anchored at total-N, capped) |
| `bytes=2530000000-`           | 206                   | 206 (verbatim)                |

Verified byte-exact against the local file with SHA-256 at the re-anchored
offsets (2.3 GB, 2^31 boundary, and file tail).

## Usage

Self-contained single-file builds are produced by GitHub Actions:

- artifact `AcplayRange64Proxy-win-x64` → `AcplayRange64Proxy.exe`
- artifact `AcplayRange64Proxy-linux-x64` → `AcplayRange64Proxy`

```text
AcplayRange64Proxy.exe --listen http://0.0.0.0:30001 --upstream http://192.168.3.39:30000
```

- `--upstream` — base URL of the Acplay/dandanplay host (default `http://127.0.0.1:30000`).
- `--listen`  — local listen URL (default `http://127.0.0.1:30001`).
- Environment variables `upstream` / `listen` work too.
- `--selftest` — pure-logic Range rewrite asserts, no network, exit code 0.

Then point the player at `http://<proxy-host>:30001` instead of the Acplay host.
`/api/v1/stream/*` gets the rewrite; the library API and web UI pass through
untouched (same status/size verified).

Run the proxy on the Acplay host itself, or any box that can reach it. Streaming
is one upstream connection per client range; no buffering beyond 64 KiB chunks.

## Notes

- .NET 10 (`Microsoft.NET.Sdk.Web`), no external packages.
- The suffix-range total is probed once per resource (`bytes=0-0`) and cached
  for 10 minutes.
- Built from scratch because `kaedei/dandanplay` ships no streamer source and
  the released `dandanplay.exe` is ConfuserEx-protected; a client-side fix in
  Erika (open-ended seeks, like ffmpeg/mpv already do) is in `AimesSoft/liberika`.
- Upstream issue with full reproduction matrix and stack trace:
  https://github.com/kaedei/dandanplay/issues/31
