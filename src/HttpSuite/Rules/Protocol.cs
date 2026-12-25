using static HttpSuite.Check;
using static HttpSuite.Level;

namespace HttpSuite.Rules;

/// <summary>Request line, header fields, message framing and connections (RFC 9112, RFC 9110).</summary>
static class Protocol
{
    const string H = "Host: h\r\n";
    const string Post = "POST /echo HTTP/1.1\r\n" + H;

    static string Get(string headers) => "GET /hello HTTP/1.1\r\n" + headers + "\r\n";

    public static readonly Rule[] Rules =
    [
        // ---------------- request line ----------------
        new("request-line/malformed", Should, "RFC 9112 3", "An invalid request line is answered with 400", c =>
        {
            c.Refuses("invalid character in method", "GE(T /hello HTTP/1.1\r\n" + H + "\r\n", 400, 501);
            c.Refuses("control character in target", "GET /a\x7f" + "b HTTP/1.1\r\n" + H + "\r\n", 400);
            c.Refuses("fragment in target", "GET /hello#frag HTTP/1.1\r\n" + H + "\r\n", 400);
            c.Refuses("relative target", "GET hello HTTP/1.1\r\n" + H + "\r\n", 400);
            c.Refuses("method only", "GET\r\n\r\n", 400);
            c.Refuses("no version", "GET /hello\r\n\r\n", 400, 505);
            c.Refuses("asterisk target with GET", "GET * HTTP/1.1\r\n" + H + "\r\n", 400);
            c.Refuses("userinfo in target (RFC 9110 4.2.4)", "GET http://user@evil/hello HTTP/1.1\r\n" + H + "\r\n", 400);
        }),
        new("request-line/not-http", Should, "RFC 9112 3", "A TLS handshake on the plain port is refused at once", c => c.Case("TLS hello", () =>
        {
            string got = c.Outcome("\x16\x03\x01\x02\x00\x01\x00\x01\xfc\x03\x03\r\n\r\n");
            That(got is "400" or "closed", "got " + got);
        })),
        new("request-line/whitespace", Choice, "RFC 9112 3", "Extra whitespace in the request line is not tolerated", c =>
        {
            c.Refuses("two spaces", "GET  /hello HTTP/1.1\r\n" + H + "\r\n", 400);
            c.Refuses("trailing space", "GET /hello HTTP/1.1 \r\n" + H + "\r\n", 400);
            c.Refuses("leading space", " GET /hello HTTP/1.1\r\n" + H + "\r\n", 400);
            c.Refuses("tab", "GET\t/hello HTTP/1.1\r\n" + H + "\r\n", 400);
        }),
        new("request-line/version", Should, "RFC 9112 2.3", "Versions are checked, and a later 1.x is served as 1.1", c =>
        {
            c.Refuses("HTTP/2.0", "GET /hello HTTP/2.0\r\n" + H + "\r\n", 505, 400);
            c.Refuses("lower case", "GET /hello http/1.1\r\n" + H + "\r\n", 400);
            c.Refuses("trailing character", "GET /hello HTTP/1.1x\r\n" + H + "\r\n", 400);
            c.Refuses("missing minor", "GET /hello HTTP/1\r\n" + H + "\r\n", 400);
            c.Accepts("HTTP/1.2", "GET /hello HTTP/1.2\r\n" + H + "\r\n", "hello");
        }),
        new("request-line/empty-line-first", Should, "RFC 9112 2.2", "An empty line before the request line is ignored",
            c => c.Accepts("one CRLF", "\r\n" + Get(H), "hello")),
        new("request-line/absolute-form", Must, "RFC 9112 3.2.2", "The absolute form is accepted, and its host replaces the Host header", c =>
        {
            c.Accepts("path", "GET http://example.com/hello HTTP/1.1\r\nHost: example.com\r\n\r\n", "hello");
            c.Accepts("host from the target", "GET http://right.example/host HTTP/1.1\r\nHost: wrong.example\r\n\r\n", "right.example");
        }),
        new("request-line/connect", Choice, "RFC 9110 9.3.6", "CONNECT is answered, not just dropped",
            c => c.Refuses("CONNECT", "CONNECT example.com:443 HTTP/1.1\r\nHost: example.com:443\r\n\r\n", 400, 404, 405, 501)),
        new("request-line/unknown-method", Should, "RFC 9110 9.1", "An unknown method reaches the application or gets 501/405", c => c.Case("BREW", () =>
        {
            string got = c.Outcome("BREW /hello HTTP/1.1\r\n" + H + "\r\n");
            That(got is "200" or "501" or "405", "got " + got);
        })),
        new("request-line/length", Must, "RFC 9112 3", "Targets of 7900 characters work; far too long ones get 414", c =>
        {
            c.Accepts("7900 characters", "GET /hello?" + new string('a', 7900) + " HTTP/1.1\r\n" + H + "\r\n", "hello");
            c.Refuses("70000 characters", "GET /" + new string('a', 70000) + " HTTP/1.1\r\n" + H + "\r\n", 414);
        }),

        // ---------------- header fields ----------------
        new("headers/host", Must, "RFC 9112 3.2", "Missing, repeated and invalid Host fields get 400", c =>
        {
            c.Refuses("missing", Get(""), 400);
            c.Refuses("two different", Get("Host: a\r\nHost: b\r\n"), 400);
            c.Refuses("two equal", Get("Host: a\r\nHost: a\r\n"), 400);
            c.Refuses("slash", Get("Host: a/b\r\n"), 400);
            c.Refuses("userinfo", Get("Host: a@b\r\n"), 400);
            c.Refuses("space", Get("Host: a b\r\n"), 400);
            c.Accepts("IPv6 with port", Get("Host: [::1]:8080\r\n"), "hello");
            c.Accepts("HTTP/1.0 without Host", "GET /hello HTTP/1.0\r\n\r\n", "hello");
        }),
        new("headers/space-before-colon", Must, "RFC 9112 5.1", "Whitespace between field name and colon gets 400", c =>
        {
            c.Refuses("space", Get(H + "X : a\r\n"), 400);
            c.Refuses("tab", Get(H + "X\t: a\r\n"), 400);
            c.Refuses("Content-Length", Post + "Content-Length : 5\r\n\r\nhello", 400);
        }),
        new("headers/malformed", Should, "RFC 9112 5", "Invalid field lines get 400", c =>
        {
            c.Refuses("empty name", Get(H + ": a\r\n"), 400);
            c.Refuses("no colon", Get(H + "NoColon\r\n"), 400);
            c.Refuses("invalid character in name", Get(H + "X(Y): a\r\n"), 400);
            c.Refuses("NUL in value", Get(H + "X: a\0b\r\n"), 400);
            c.Refuses("bare CR in value", Get(H + "X: a\rb\r\n"), 400);
            c.Refuses("bare CR at line start", "GET /hello HTTP/1.1\r\n" + H + "\rX: 1\r\n\r\n", 400);
        }),
        new("headers/strict", Choice, "RFC 9112 2.2, 5.2", "Bare LF, folded lines and control characters are refused", c =>
        {
            c.Refuses("bare LF everywhere", "GET /hello HTTP/1.1\nHost: h\n\n", 400);
            c.Refuses("bare LF after a field", "GET /hello HTTP/1.1\r\nHost: h\n\r\n", 400);
            c.Refuses("folded line", Get(H + "X: a\r\n b\r\n"), 400);
            c.Refuses("control character in value", Get(H + "X: a\x01" + "b\r\n"), 400);
        }),
        new("headers/too-large", Should, "RFC 6585 5", "A header section of 70 KB gets 431", c =>
        {
            c.Refuses("one field", Get(H + "X: " + new string('a', 70000) + "\r\n"), 431);
            c.Refuses("many fields", Get(H + string.Concat(Enumerable.Range(0, 7000).Select(i => $"X{i}: 1\r\n"))), 431);
        }),
        new("headers/expect", Must, "RFC 9110 10.1.1", "Expect: 100-continue gets an interim or a final answer before the body", c =>
        {
            c.Case("100-continue", () =>
            {
                using var k = c.Connect();
                k.Send("POST /body HTTP/1.1\r\n" + H + "Expect: 100-continue\r\nContent-Length: 5\r\n\r\n");
                var r = k.Read();
                if (r.Status != 100) { That(r.Status >= 200, "unexpected status " + r.Status); return; }
                k.Send("hello");
                r = k.Read();
                Same(200, r.Status, "final status");
                Same("hello", r.Text, "body");
            });
            c.Case("unknown expectation gets 417 or is ignored", () =>
            {
                string got = c.Outcome(Get(H + "Expect: something\r\n"));
                That(got is "417" or "200", "got " + got);
            });
        }),

        // ---------------- request smuggling ----------------
        new("smuggling/length-and-chunked", Security, "RFC 9112 6.1", "Content-Length with Transfer-Encoding never lets a hidden request through", c =>
        {
            void Try(string name, string framing) => c.Case(name, () =>
            {
                using var k = c.Connect(1500);
                k.Send(Post + framing + "\r\n0\r\n\r\nGET /hello HTTP/1.1\r\n" + H + "\r\n");
                k.Read();
                That(k.ClosesWithin(2000), "the connection stayed open or the hidden request was answered");
            });
            Try("length first", "Content-Length: 6\r\nTransfer-Encoding: chunked\r\n");
            Try("chunked first", "Transfer-Encoding: chunked\r\nContent-Length: 6\r\n");
            Try("length covers everything", "Content-Length: 44\r\nTransfer-Encoding: chunked\r\n");
        }),
        new("smuggling/content-length", Must, "RFC 9112 6.3", "Invalid or conflicting Content-Length gets 400 and closes", c =>
        {
            foreach (var (name, value) in new[] { ("list with different values", "5, 6"), ("plus sign", "+5"), ("negative", "-1"), ("trailing letter", "5a"),
                ("hexadecimal", "0x5"), ("empty", ""), ("decimal point", "5.0"), ("two numbers", "5 5"), ("underscore", "1_0") })
                c.RefusesAndCloses(name, Post + $"Content-Length: {value}\r\n\r\nhello", 400);
            c.RefusesAndCloses("two different fields", Post + "Content-Length: 5\r\nContent-Length: 6\r\n\r\nhello", 400);
            c.RefusesAndCloses("larger than 64 bits", Post + "Content-Length: 99999999999999999999\r\n\r\nhello", 400, 413);
        }),
        new("smuggling/transfer-encoding", Must, "RFC 9112 6.1, 6.3", "A Transfer-Encoding that is not exactly \"chunked\" is refused", c =>
        {
            foreach (var (name, field) in new[] { ("chunked not last", "Transfer-Encoding: chunked, gzip"), ("unknown coding", "Transfer-Encoding: xchunked"),
                ("identity", "Transfer-Encoding: identity"), ("quoted", "Transfer-Encoding: \"chunked\""), ("vertical tab", "Transfer-Encoding: \x0b" + "chunked"),
                ("split over two fields", "Transfer-Encoding: chunked\r\nTransfer-Encoding: identity") })
                c.RefusesAndCloses(name, Post + field + "\r\n\r\n0\r\n\r\n", 400, 501);
        }),
        new("smuggling/transfer-encoding-other", Should, "RFC 9112 6.1", "Unusual but well-formed codings are refused with 400 or 501", c =>
        {
            c.Refuses("gzip, chunked", Post + "Transfer-Encoding: gzip, chunked\r\n\r\n0\r\n\r\n", 501, 400);
            c.Refuses("chunked twice", Post + "Transfer-Encoding: chunked, chunked\r\n\r\n0\r\n\r\n", 400, 501);
            c.Refuses("empty", Post + "Transfer-Encoding: \r\n\r\n", 400, 501);
        }),
        new("smuggling/http10-chunked", Must, "RFC 9112 6.1", "Transfer-Encoding in HTTP/1.0 is refused, or the connection closes after it", c => c.Case("HTTP/1.0", () =>
        {
            using var k = c.Connect(1500);
            k.Send("POST /echo HTTP/1.0\r\nConnection: keep-alive\r\nTransfer-Encoding: chunked\r\n\r\n0\r\n\r\n");
            k.Read();
            That(k.ClosesWithin(2000), "the connection stayed open");
        })),
        new("smuggling/chunk-format", Security, "RFC 9112 7.1", "Malformed chunked bodies are refused and the connection closes", c =>
        {
            foreach (var (name, body) in new[] { ("size is not a number", "x\r\n"), ("empty size", "\r\n"), ("no CRLF after data", "5\r\nhelloXX"),
                ("bare LF after size", "5\nhello\r\n0\r\n\r\n"), ("size overflow", "FFFFFFFFFFFFFFFFF\r\n"), ("space inside size", "5 x\r\n"),
                ("negative size", "-5\r\n"), ("0x prefix", "0x5\r\nhello\r\n0\r\n\r\n"), ("plus sign", "+5\r\nhello\r\n0\r\n\r\n"),
                ("bare CR in extension", "5;a\rb\r\nhello\r\n0\r\n\r\n"), ("bare LF in extension", "5;a\nb\r\nhello\r\n0\r\n\r\n") })
                c.RefusesAndCloses(name, Post + "Transfer-Encoding: chunked\r\n\r\n" + body, 400, 413);
        }),
        new("smuggling/chunk-strict", Choice, "RFC 9112 7.1", "Control characters in chunk extensions and trailers are refused", c =>
        {
            c.Refuses("extension", Post + "Transfer-Encoding: chunked\r\n\r\n5;a\x01\r\nhello\r\n0\r\n\r\n", 400);
            c.Refuses("trailer", Post + "Transfer-Encoding: chunked\r\n\r\n0\r\nBad Trailer\x01\r\n\r\n", 400);
            c.Refuses("end of body", Post + "Transfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\rX", 400);
        }),
        new("smuggling/repeated-length", Choice, "RFC 9112 6.3", "Equal Content-Length values are merged or refused, never misread", c =>
        {
            foreach (string f in new[] { "Content-Length: 5\r\nContent-Length: 5\r\n", "Content-Length: 5, 5\r\n" })
                c.Case(Bytes.Escape(Bytes.Of(f.TrimEnd())), () =>
                {
                    using var k = c.Connect();
                    k.Send("POST /body HTTP/1.1\r\n" + H + f + "\r\nhello");
                    var r = k.Read();
                    That(r.Status == 400 || r.Status == 200 && r.Text == "hello", $"got {r.Status} <{r.Text}>");
                });
        }),

        // ---------------- connections ----------------
        new("connection/keep-alive", Must, "RFC 9112 9.3", "HTTP/1.1 connections are reused, and requests are answered in order", c =>
        {
            c.Case("20 requests, one connection", () =>
            {
                using var k = c.Connect();
                for (int i = 0; i < 20; i++) Same($"GET|/echo|{i}||0|0", k.Get("/echo?a=" + i).Text, "answer " + i);
            });
            c.Case("pipelined", () =>
            {
                using var k = c.Connect();
                k.Send(string.Concat(Enumerable.Range(1, 5).Select(i => $"GET /echo?a={i} HTTP/1.1\r\n{H}\r\n")));
                for (int i = 1; i <= 5; i++) Same($"GET|/echo|{i}||0|0", k.Read().Text, "answer " + i);
            });
            c.Case("pipelined after a body", () =>
            {
                using var k = c.Connect();
                k.Send("POST /body HTTP/1.1\r\n" + H + "Content-Length: 5\r\n\r\nhelloGET /hello HTTP/1.1\r\n" + H + "\r\n");
                Same("hello", k.Read().Text, "first");
                Same(200, k.Read().Status, "second");
            });
        }),
        new("connection/close", Must, "RFC 9112 9.6", "Connection: close and HTTP/1.0 close the connection after the answer", c =>
        {
            foreach (var (name, raw) in new[] { ("close", Get(H + "Connection: close\r\n")), ("close in a list", Get(H + "Connection: foo, Close\r\n")), ("HTTP/1.0", "GET /hello HTTP/1.0\r\n\r\n") })
                c.Case(name, () =>
                {
                    using var k = c.Connect();
                    k.Send(raw);
                    Same("hello", k.Read().Text, "body");
                    That(k.ClosesWithin(2000), "the connection stayed open");
                });
        }),
        new("connection/http10-keep-alive", Choice, "RFC 9112 9.3", "HTTP/1.0 with Connection: keep-alive is reused", c => c.Case("keep-alive", () =>
        {
            using var k = c.Connect();
            for (int i = 0; i < 2; i++)
            {
                k.Send("GET /hello HTTP/1.0\r\nConnection: keep-alive\r\n\r\n");
                var r = k.Read();
                Same("hello", r.Text, "body");
                Same("keep-alive", r.Header("Connection")?.ToLowerInvariant(), "Connection");
            }
        })),
        new("connection/split-delivery", Must, "RFC 9112 2.1", "A request that arrives one byte at a time is understood", c => c.Case("byte by byte", () =>
        {
            using var k = c.Connect();
            foreach (char b in "POST /body HTTP/1.1\r\n" + H + "Content-Length: 11\r\n\r\nhello world") k.Send(b.ToString());
            Same("hello world", k.Read().Text, "body");
        })),
    ];
}
