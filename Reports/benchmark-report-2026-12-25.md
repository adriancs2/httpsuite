# A Performance Benchmark for 5 Different Zero Dependency Web Framework Across 5 Different Platforms - cshttp, rusthttp, zighttp, nodehttp, pythonhttp

> Using "httpsuite" to produce a benchmark report and raw results of 5 different web frameworks for 5 different platforms.

# httpsuite - Cross-Server Benchmark Report

The following reports are conducted by using `httpsuite`, a HTTP application benchmark program. 

Github: https://github.com/adriancs2/httpsuite

---

## 1. Test Machine & Environment

All five servers were benchmarked sequentially on the same machine, one at a time, ~16.5 GB of free RAM, and idle CPU below 5% before starting. Each server ran as its own separate OS process via `ServerHost`, so RAM (Working Set) and OS thread counts were sampled strictly from the server process itself.

### Hardware & Operating System
| Component | Specification |
| :--- | :--- |
| **OS** | Microsoft Windows 10 Pro, Version `10.0.19045` (Build 19045), 64-bit |
| **CPU** | Intel(R) Core(TM) i7-4770S @ 3.10 GHz (4 Physical Cores / 8 Logical Threads, Max Clock 3101 MHz) |
| **RAM** | 24 GB DDR3 (3 x 8 GB Kingston @ 1600 MHz; 23.94 GB usable, 16.50 GB free at start) |
| **Hard Disks / SSDs** | Samsung SSD 870 EVO 500 GB (466 GB), Samsung SSD 860 EVO 250 GB (233 GB) |

### Server, Language & Runtime Versions
| Server | Project Version | Language / Runtime | Runtime Version |
| :--- | :--- | :--- | :--- |
| **cshttp** | `2.1.1` | C# / .NET SDK | `.NET 11.0.101` (Release build, targeting `net10.0`) |
| **nodehttp** | `0.2.2` | JavaScript / Node.js | `Node.js v26.13.0` |
| **rusthttp** | `0.1.5` | Rust / Cargo | `rustc 1.100.1` (`20ddd0171`), `cargo 1.100.1` (`--release`) |
| **zighttp** | `0.1.2` | Zig | `Zig 0.17.1` (`-Doptimize=ReleaseSafe`) |
| **pythonhttp** | `0.1.0` | Python (CPython) | `Python 3.14.10` (standard GIL build) |

### Reproducing
```powershell
cd httpsuite
dotnet build src\HttpSuite -c Release
.\src\HttpSuite\bin\Release\net10.0\httpsuite.exe bench --json benchmark-results.json
```

---

## 2. Benchmark Results

### Scenario 1: Keep-Alive Throughput (`GET /hello`, 32 Persistent Connections, 3s)
Measures raw HTTP/1.1 parser, dispatcher, and socket I/O ceiling over 32 persistent loopback connections (similar to an Nginx upstream keep-alive pool).

| Server | Req / sec | Avg (ms) | p99 (ms) | Server Threads | Server RAM (MB) | Errors |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| **cshttp** | **75,321** | **0.42** | **1.38** | 50 | 46.9 | 0 |
| **rusthttp** | 26,110 | 1.24 | 5.04 | 70 | **7.5** | 64* |
| **zighttp** | 25,036 | 1.32 | 5.77 | 69 | 32.5 | 64* |
| **nodehttp** | 17,664 | 1.83 | 4.31 | **12** | 124.0 | 0 |
| **pythonhttp** | 3,515 | 9.87 | 46.00 | 22 | 25.5 | 0 |

*\*Note: `rusthttp` and `zighttp` enforce a default per-connection request cap, closing keep-alive connections cleanly after N requests; the load generator reconnects on EOF and counts those expected closes.*

---

### Scenario 2: Static File Serving (`GET /static/site.css`, 32 Persistent Connections, 3s)
Measures real-world static asset serving through each server's own static file handler (path safety, stat/ETag/Last-Modified headers, and disk read).

| Server | Req / sec | Avg (ms) | p99 (ms) | Server Threads | Server RAM (MB) | Errors |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| **zighttp** | **11,460** | **2.78** | **5.61** | 69 | 32.4 | 32* |
| **cshttp** | 7,222 | 4.45 | 6.72 | 58 | 45.9 | 0 |
| **rusthttp** | 6,387 | 5.02 | 5.69 | 70 | **6.7** | 0 |
| **nodehttp** | 3,365 | 9.55 | 14.88 | **16** | 110.1 | 0 |
| **pythonhttp** | 2,013 | 17.30 | 85.79 | 23 | 28.4 | 0 |

---

### Scenario 3: Blocking / Slow Handler Burst (`GET /slow?ms=15`, 128 Concurrent Clients, 3s)
Simulates 128 concurrent clients hitting a 15 ms blocking database or I/O query simultaneously.

| Server | Req / sec | Avg (ms) | p99 (ms) | Server Threads | Server RAM (MB) | Errors |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| **cshttp** | **4,104** | **30.98** | **44.13** | 153 | 72.9 | 0 |
| **rusthttp** | 3,986 | 32.20 | 69.18 | 70 | **7.0** | 0 |
| **nodehttp** | 3,944 | 31.74 | 46.45 | **12** | 110.7 | 0 |
| **pythonhttp** | 3,310 | 50.18 | 451.19 | 70 | 41.2 | 0 |
| **zighttp** | 2,502 | 50.76 | 62.91 | 69 | 32.4 | 0 |

---

### Scenario 4: Idle Keep-Alive Flood (1,500 Idle Sockets + 50 Active Clients on `/hello`, 2s)
Simulates 250 browser tabs (6 sockets each = 1,500 idle keep-alive sockets) held open while 50 active clients continuously send requests.

| Server | Idle Conns | Active RPS | p99 (ms) | Threads (+delta) | RAM MB (+delta) | Errors |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| **cshttp** | 1500/1500 | **65,777** | **2.07** | 21 (+7) | 135.1 (+108.9) | 0 |
| **nodehttp** | 1500/1500 | 16,472 | 9.97 | 12 (+0) | 76.8 (+36.3) | 0 |
| **zighttp** | 1500/1500 | 12,165 | 6.37 | 69 (+0) | 36.0 (+31.5) | 0 |
| **rusthttp** | 1500/1500 | 10,662 | 25.05 | 70 (+0) | **7.7 (+2.4)** | 0 |
| **pythonhttp** | 1500/1500 | 3,450 | 172.85 | **7 (+0)** | 123.0 (+100.3) | 0 |

---

## 3. Performance Analysis: What Can `pythonhttp` Serve in Production?

1. **Zero Errors Under Load and 1,500+ Idle Connections on Windows:**
   - `pythonhttp` accepted **1,500 / 1,500 idle keep-alive sockets** with **+0 OS threads added** (7 threads total) thanks to `asyncio.Protocol` running on Windows IOCP (`ProactorEventLoop`).
   - Active throughput dropped by less than **2%** under the 1,500-socket idle flood (`3,515 RPS` -> `3,450 RPS`), with 0 errors across all 4 scenarios.

2. **Real-World Capacity on a Single 4-Core Process:**
   - **Dynamic / API / Database-backed pages (`Scenario 3`)**: **3,310 req/sec** with 128 concurrent clients waiting 15 ms per request, which is **80% of `cshttp` (4,104 RPS)** and **84% of `nodehttp` (3,944 RPS)**, and ahead of `zighttp` (2,502 RPS). Blocking I/O in Python (SQLite, MySQL, Postgres, HTTP calls, disk reads) releases the GIL, so `pythonhttp`'s `ThreadPoolExecutor` handles concurrent I/O-bound web traffic very well.
   - **Static files (`Scenario 2`)**: **2,013 req/sec** at **28.4 MB RAM** (about 60% of `nodehttp`'s 3,365 RPS while using one-quarter of Node's 110 MB RAM).
   - **Raw tiny responses (`Scenario 1`)**: **3,515 req/sec** (~300 million requests/day capacity on a single 10-year-old 4-core CPU).

3. **Memory Footprint:**
   - Under normal traffic (32 concurrent clients), `pythonhttp` uses only **25.5 to 28.4 MB RAM** (lighter than `cshttp`'s 46 MB and `nodehttp`'s 110-124 MB).
   - Under 1,500 idle sockets, `pythonhttp` uses **123 MB** (+100 MB, ~67 KB per idle socket for `asyncio` transport + Python protocol state), similar to `cshttp`'s 135 MB (+109 MB).

4. **One Tuning Opportunity Spotted in Scenario 3:**
   - In Scenario 3 (128 concurrent blocking clients), `pythonhttp`'s default `max_workers` was `64` (`8 cores * 8`), so half the 128 clients waited in queue, raising `p99` to 451 ms. Setting `options.max_workers = 128` (or higher for I/O-heavy sites) eliminates queueing for 128 concurrent blocking requests.
   - For CPU-heavy Python sites that need more than ~3,500 RPS, placing Nginx in front of multiple `pythonhttp` processes (or running on free-threaded Python) scales linearly across cores.

## 70 HTTP Rules

Aside from benchmark tests, httpsuite also performs 70 HTTP rules test.

**Levels:** 28 **Must** and 22 **Security** rules fail the run if broken. 14 **Should** and 6 **Choice** rules are reported but don't fail it.

### Request line
| # | Rule | Level | What is checked |
|---|---|---|---|
| 1 | `request-line/malformed` | Should | An invalid request line gets 400 |
| 2 | `request-line/not-http` | Should | A TLS handshake on the plain port is refused at once |
| 3 | `request-line/whitespace` | Choice | Extra whitespace is not tolerated |
| 4 | `request-line/version` | Should | Versions are checked; a later 1.x is served as 1.1 |
| 5 | `request-line/empty-line-first` | Should | An empty line before the request is ignored |
| 6 | `request-line/absolute-form` | Must | A full URL is accepted, and its host replaces the Host header |
| 7 | `request-line/connect` | Choice | CONNECT is answered, not just dropped |
| 8 | `request-line/unknown-method` | Should | An unknown method reaches the app or gets 501/405 |
| 9 | `request-line/length` | Must | 7,900-character targets work; far too long ones get 414 |

### Headers
| # | Rule | Level | What is checked |
|---|---|---|---|
| 10 | `headers/host` | Must | Missing, repeated or invalid Host gets 400 |
| 11 | `headers/space-before-colon` | Must | A space between name and colon gets 400 |
| 12 | `headers/malformed` | Should | Invalid header lines get 400 |
| 13 | `headers/strict` | Choice | Bare LF, folded lines and control characters are refused |
| 14 | `headers/too-large` | Should | 70 KB of headers gets 431 |
| 15 | `headers/expect` | Must | `Expect: 100-continue` is answered before the body is sent |

### Request smuggling
| # | Rule | Level | What is checked |
|---|---|---|---|
| 16 | `smuggling/length-and-chunked` | Security | Content-Length plus Transfer-Encoding never lets a hidden request through |
| 17 | `smuggling/content-length` | Must | Invalid or conflicting Content-Length gets 400 and closes |
| 18 | `smuggling/transfer-encoding` | Must | Anything not exactly `chunked` is refused |
| 19 | `smuggling/transfer-encoding-other` | Should | Unusual but well-formed codings get 400 or 501 |
| 20 | `smuggling/http10-chunked` | Must | Transfer-Encoding in HTTP/1.0 is refused, or the connection closes after it |
| 21 | `smuggling/chunk-format` | Security | Malformed chunked bodies are refused and the connection closes |
| 22 | `smuggling/chunk-strict` | Choice | Control characters in chunk extensions and trailers are refused |
| 23 | `smuggling/repeated-length` | Choice | Equal Content-Length values are merged or refused, never misread |

### Connections
| # | Rule | Level | What is checked |
|---|---|---|---|
| 24 | `connection/keep-alive` | Must | Connections are reused, with answers in order |
| 25 | `connection/close` | Must | `Connection: close` and HTTP/1.0 close after the answer |
| 26 | `connection/http10-keep-alive` | Choice | HTTP/1.0 with keep-alive is reused |
| 27 | `connection/split-delivery` | Must | A request arriving one byte at a time is understood |

### Bodies, forms and cookies
| # | Rule | Level | What is checked |
|---|---|---|---|
| 28 | `body/chunked` | Must | Chunked bodies are decoded; extensions and trailers are ignored |
| 29 | `body/binary` | Must | All 256 byte values survive both ways |
| 30 | `body/too-large` | Should | Bodies over the limit (1 MiB in the test apps) get 413 |
| 31 | `form/urlencoded` | Must | Query strings and urlencoded forms are decoded |
| 32 | `form/multipart` | Must | Multipart fields and files arrive unchanged |
| 33 | `form/multipart-broken` | Should | A broken multipart body causes no 500 and keeps the connection in sync |
| 34 | `cookies/read-and-set` | Must | Cookies are read, and set with their attributes |

### Responses
| # | Rule | Level | What is checked |
|---|---|---|---|
| 35 | `response/basics` | Must | A Date, one Content-Type and the right length |
| 36 | `response/single-fields` | Must | Headers set by the app are not sent twice |
| 37 | `response/head` | Must | HEAD answers like GET, without a body |
| 38 | `response/streaming` | Must | Streaming is chunked in HTTP/1.1, never in HTTP/1.0 |
| 39 | `response/large` | Must | A 1 MiB answer arrives complete |
| 40 | `response/redirect` | Must | A redirect has its status and Location |
| 41 | `response/header-injection` | Security | User input in a header value cannot add another header |
| 42 | `response/error-page` | Security | An app error gives a 500 without internal details |
| 43 | `response/late-error` | Must | An error after sending began leaves the answer visibly incomplete |

### Static files
| # | Rule | Level | What is checked |
|---|---|---|---|
| 44 | `files/serve` | Must | Public files are served; unknown ones get 404 |
| 45 | `files/validators` | Should | ETag and Last-Modified are sent, and answered with 304 |
| 46 | `files/ranges` | Must | Byte ranges are exact, or the whole file is sent |
| 47 | `files/write-methods` | Should | POST to a static file is refused |
| 48 | `files/odd-paths` | Should | Paths that cannot name a file get a 4xx, not a 500 |

### Private files and folder traversal
| # | Rule | Level | What is checked |
|---|---|---|---|
| 49 | `private/direct` | Security | Private files cannot be requested directly |
| 50 | `private/dot-files` | Security | Names starting with a dot are not served |
| 51 | `traversal/plain` | Security | `../` |
| 52 | `traversal/encoded-dots` | Security | `%2e%2e` |
| 53 | `traversal/encoded-slash` | Security | `..%2f` |
| 54 | `traversal/backslash` | Security | `..\` and `..%5c` |
| 55 | `traversal/double-encoded` | Security | `%252e%252e`, and triple encoding |
| 56 | `traversal/overlong-utf8` | Security | Overlong UTF-8 and look-alike characters |
| 57 | `traversal/filter-bypass` | Security | `....//`, which becomes `../` if a filter removes `../` once |
| 58 | `traversal/decorated-dots` | Security | `..` followed by a space, dot, NUL, semicolon or tab |
| 59 | `traversal/through-folders` | Security | Going through real or invented folders first |
| 60 | `traversal/absolute-path` | Security | Absolute paths, drive letters and network paths |
| 61 | `traversal/absolute-form` | Security | Attacks inside a full-URL request |
| 62 | `traversal/letter-case` | Security | Upper and lower case tricks |
| 63 | `traversal/windows-names` | Security | Device names, file streams and characters Windows strips |

### Slow clients, load and random damage
| # | Rule | Level | What is checked |
|---|---|---|---|
| 64 | `slow/headers` | Security | Headers must arrive in time (slowloris attack) |
| 65 | `slow/body` | Security | A body that stops arriving is given up |
| 66 | `slow/idle` | Should | Idle connections are closed after a while |
| 67 | `load/slow-handlers` | Must | Eight waiting requests do not hold up a quick one |
| 68 | `load/idle-connections` | Must | 300 silent connections do not hold up a request |
| 69 | `load/concurrent` | Must | 16 clients with 50 requests each get their own answers |
| 70 | `fuzz/mutated-requests` | Security | 480 randomly damaged requests get only valid answers, and the server survives |

In the last full run, all five servers passed all 70. nodehttp has two accepted differences, both from Node's own parser: it can't see an extra space in the request line (rule 3), and it refuses `HTTP/1.2` (rule 4).

To print the list yourself, including the RFC or CWE reference for each rule:

```powershell
httpsuite.exe list
```