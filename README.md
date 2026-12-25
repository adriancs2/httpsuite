# httpsuite

One black-box HTTP/1.1 test suite for several servers: [cshttp](https://github.com/adriancs2/cshttp), [nodehttp](https://github.com/adriancs2/nodehttp), [rusthttp](https://github.com/adriancs2/rusthttp), [zighttp](https://github.com/adriancs2/zighttp) and [pythonhttp](https://github.com/adriancs2/pythonhttp).

It talks to each server only over the network, so the same rules apply to all of them, whatever language they are written in. It grew out of cshttp's own tests.

## Setup

Put the repositories next to each other (`cshttp/github`, `nodehttp`, `rusthttp`, `zighttp`, `httpsuite`, `pythonhttp`). You need the .NET 10 SDK, and Node.js, Rust, Zig or Python 3.11+ for the servers you want to test.

```sh
dotnet build src/HttpSuite -c Release
```

The program is then `src/HttpSuite/bin/Release/net10.0/httpsuite`. Run it from this folder.

## Use

```sh
httpsuite build                                   # build the test apps
httpsuite test                                    # all rules, all servers, one table
httpsuite test nodehttp --only smuggling          # one server, some rules
httpsuite test --level security --json results.json
httpsuite debug nodehttp headers/host             # every byte sent and received
httpsuite send rusthttp "GET /hello HTTP/1.1\r\nHost: h\r\n\r\n"
httpsuite list
httpsuite bench                                   # speed, memory and threads, one server at a time
httpsuite bench rusthttp zighttp --json bench.json
```

Run `build` again after changing a server; `test` and `bench` use the test apps as they were last built.

## Levels

| Level | Meaning | Fails the run |
| :--- | :--- | :--- |
| `must` | the RFC says MUST, or the answer would be broken | yes |
| `security` | a weakness, whatever the RFC says | yes |
| `should` | the RFC says SHOULD or recommends it | no |
| `choice` | the RFC leaves it open; how these servers agreed to behave | no |

A difference that is understood and accepted can be listed with its reason under `known` in `servers.json`. It is then shown as `known` instead of `FAIL`. This works only for `should` and `choice` rules.

## Rules

- **request-line, headers**: syntax, `Host`, versions, limits
- **smuggling**: `Content-Length` and `Transfer-Encoding` conflicts, malformed chunks
- **connection**: keep-alive, pipelining, closing
- **body, form, cookies, response**: what the application receives and what the client gets
- **files**: static files, validators, ranges, odd paths
- **private, traversal**: private files stay private. Ways to write `..` (plain, encoded, double-encoded, overlong UTF-8, decorated) are combined with ways to write `/`, four depths, five private files and four entry folders, plus absolute paths, drive letters, device names and dot files
- **slow, load, fuzz**: slow clients, many clients, randomly damaged requests

## Benchmark

`httpsuite bench` runs four loads against each server: small answers, static files, slow handlers, and active clients next to 1,500 idle connections. Memory and threads are read from the server's own process. All five servers take about a minute and a half. Close other programs first, and compare only results from the same machine.

rusthttp and zighttp close a connection after a set number of requests. The benchmark counts those closes under `Errors`; they are expected.

## Structure

```text
servers.json          the servers: how to build and start each test app
CONTRACT.md           the pages and files every test app offers
servers/<name>/       one test app per server, in its own language
src/HttpSuite/        the suite: raw client, runner, benchmark, and Rules/
```

What a network client cannot see (class behaviour, memory use, API details) belongs in each project's own tests.

## Latest Benchmark Report

- [benchmark-report-2026-12-25.md](Reports/benchmark-report-2026-12-25.md)

## License

The Unlicense (public domain).
