using System.Text;
using static HttpSuite.Check;
using static HttpSuite.Level;

namespace HttpSuite.Rules;

/// <summary>Request bodies, forms, cookies, and what responses look like.</summary>
static class Messages
{
    const string H = "Host: h\r\n";

    static string PostTo(string path, string type, string body) =>
        $"POST {path} HTTP/1.1\r\n{H}Content-Type: {type}\r\nContent-Length: {body.Length}\r\n\r\n{body}";

    static long Sum(string latin1) => latin1.Sum(ch => (long)ch);

    public static readonly Rule[] Rules =
    [
        // ---------------- request bodies ----------------
        new("body/chunked", Must, "RFC 9112 7.1", "Chunked request bodies are decoded, extensions and trailers ignored", c =>
        {
            foreach (var (name, coding, body) in new[] { ("plain", "chunked", "5\r\nhello\r\n6\r\n world\r\n0\r\n\r\n"), ("extension and trailer", "chunked", "5;x=\"y\"\r\nhello\r\n6\r\n world\r\n0\r\nX-T: 1\r\n\r\n"),
                ("upper case, leading zeros", "Chunked", "0005\r\nhello\r\n006\r\n world\r\n000\r\n\r\n") })
                c.Case(name, () =>
                {
                    using var k = c.Connect();
                    k.Send($"POST /body HTTP/1.1\r\n{H}Transfer-Encoding: {coding}\r\n\r\n{body}");
                    Same("hello world", k.Read().Text, "body");
                    Same("hello", k.Get("/hello").Text, "next request on the connection");
                });
        }),
        new("body/binary", Must, "RFC 9110 8.6", "All 256 byte values survive in a request and a response", c => c.Case("256 values", () =>
        {
            string all = new(Enumerable.Range(0, 256).Select(i => (char)i).ToArray());
            using var k = c.Connect();
            k.Send(PostTo("/body", "application/octet-stream", all));
            Same(all, Bytes.Text(k.Read().Body), "body");
        })),
        new("body/too-large", Should, "RFC 9110 15.5.14", "Bodies over the limit (1 MiB in the contract) get 413", c =>
        {
            c.Refuses("declared", $"POST /body HTTP/1.1\r\n{H}Content-Length: 3000000\r\n\r\n", 413);
            c.Refuses("chunked", $"POST /body HTTP/1.1\r\n{H}Transfer-Encoding: chunked\r\n\r\n" + string.Concat(Enumerable.Repeat("10000\r\n" + new string('a', 65536) + "\r\n", 20)) + "0\r\n\r\n", 413);
        }),
        new("form/urlencoded", Must, "WHATWG URL 5.1", "Query strings and urlencoded forms are decoded", c =>
        {
            c.Accepts("query and form", PostTo("/echo?a=q%26+x", "application/x-www-form-urlencoded", "a=f%20o+rm"), "POST|/echo|q& x|f o rm|0|10");
            c.Accepts("UTF-8", $"GET /echo?a=%E4%BD%A0 HTTP/1.1\r\n{H}\r\n", "GET|/echo|\u4f60||0|0");
            c.Accepts("path is decoded, plus is kept", $"GET /echo%2F..x+y%20z HTTP/1.1\r\n{H}\r\n", "path:/echo/..x+y z");
        }),
        new("form/multipart", Must, "RFC 7578", "multipart/form-data fields and files arrive unchanged", c =>
        {
            string file = new(Enumerable.Range(0, 300_000).Select(i => (char)(i * 7 % 256)).ToArray());
            string body = "--B-1\r\nContent-Disposition: form-data; name=\"note\"\r\n\r\nn\u00c3\u00b6te\r\n--B-1\r\nContent-Disposition: form-data; name=\"doc\"; filename=\"big.bin\"\r\n"
                + "Content-Type: application/octet-stream\r\n\r\n" + file + "\r\n--B-1--\r\n";
            c.Accepts("field and binary file", PostTo("/upload", "multipart/form-data; boundary=B-1", body), $"n\u00f6te|doc:big.bin:{file.Length}:{Sum(file)}");
            c.Accepts("quoted boundary", PostTo("/upload", "multipart/form-data; boundary=\"B-1\"", body), $"n\u00f6te|doc:big.bin:{file.Length}:{Sum(file)}");
        }),
        new("form/multipart-broken", Should, "RFC 7578", "A broken multipart body does not cause a 500 and keeps the connection in sync", c =>
        {
            foreach (var (name, body) in new[] { ("never ends", "--B\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nx"), ("no boundary in body", "hello"), ("no header end", "--B\r\nContent-Disposition: form-data") })
                c.Case(name, () =>
                {
                    using var k = c.Connect();
                    k.Send(PostTo("/upload", "multipart/form-data; boundary=B", body));
                    var r = k.Read();
                    That(r.Status < 500, "got " + r.Status);
                    if (r.Header("Connection")?.ToLowerInvariant() != "close") Same("hello", k.Get("/hello").Text, "next request");
                });
        }),
        new("cookies/read-and-set", Must, "RFC 6265 4", "Cookies are read, and set with their attributes", c => c.Case("theme and sid", () =>
        {
            using var k = c.Connect();
            var r = k.Get("/cookie", "Cookie: a=1; theme=dark\r\n");
            Same("theme=dark", r.Text, "body");
            string set = r.Header("Set-Cookie") ?? "";
            That(set.StartsWith("sid=abc;"), "Set-Cookie: " + set);
            That(set.Contains("HttpOnly", StringComparison.OrdinalIgnoreCase) && set.Contains("SameSite=Lax", StringComparison.OrdinalIgnoreCase), "attributes are missing: " + set);
        })),

        // ---------------- responses ----------------
        new("response/basics", Must, "RFC 9110 6.6.1, 8.6", "Responses have a Date, one Content-Type and the right length", c => c.Case("GET /hello", () =>
        {
            using var k = c.Connect();
            var r = k.Get("/hello");
            Same("HTTP/1.1", r.Version, "version");
            Same("5", r.Header("Content-Length"), "Content-Length");
            Same(1, r.Count("Content-Type"), "number of Content-Type fields");
            That(DateTime.TryParseExact(r.Header("Date"), "R", null, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var d), "Date is missing or invalid: " + r.Header("Date"));
            That(Math.Abs((DateTime.UtcNow - d).TotalMinutes) < 2, "Date is wrong: " + d);
            Same(404, k.Get("/missing").Status, "unknown page");
        })),
        new("response/single-fields", Must, "RFC 9110 5.3", "Fields the application sets itself are not sent twice", c => c.Case("GET /json", () =>
        {
            using var k = c.Connect();
            var r = k.Get("/json");
            foreach (string f in new[] { "Content-Type", "Cache-Control" }) Same(1, r.Count(f), "number of " + f + " fields");
            That(r.Header("Content-Type").StartsWith("application/json"), "Content-Type: " + r.Header("Content-Type"));
            Same("no-store", r.Header("Cache-Control"), "Cache-Control");
        })),
        new("response/head", Must, "RFC 9110 9.3.2", "HEAD answers like GET, without a body", c =>
        {
            foreach (string path in new[] { "/hello", "/static/site.css" })
                c.Case(path, () =>
                {
                    using var k = c.Connect();
                    string length = k.Get(path).Header("Content-Length");
                    k.Send($"HEAD {path} HTTP/1.1\r\n{H}\r\n");
                    var r = k.Read(headRequest: true);
                    Same(200, r.Status, "status");
                    if (r.Header("Content-Length") != null) Same(length, r.Header("Content-Length"), "Content-Length");
                    Same("hello", k.Get("/hello").Text, "next request (a body was sent?)");
                });
        }),
        new("response/streaming", Must, "RFC 9112 7.1", "Streamed answers are chunked in HTTP/1.1, and never in HTTP/1.0", c =>
        {
            c.Case("HTTP/1.1", () =>
            {
                using var k = c.Connect();
                var r = k.Get("/stream");
                Same("abc", r.Text, "body");
                That(r.Chunked, "not chunked");
                Same("hello", k.Get("/hello").Text, "next request");
            });
            c.Case("HTTP/1.0", () =>
            {
                using var k = c.Connect();
                k.Send("GET /stream HTTP/1.0\r\nConnection: keep-alive\r\n\r\n");
                var r = k.Read();
                That(r.Header("Transfer-Encoding") == null, "Transfer-Encoding was sent to an HTTP/1.0 client");
                Same("abc", r.Text, "body");
            });
        }),
        new("response/large", Must, "RFC 9112 6", "A 1 MiB answer arrives complete", c => c.Case("1 MiB", () =>
        {
            using var k = c.Connect(10000);
            Same(1024 * 1024, k.Get("/big").Body.Length, "length");
        })),
        new("response/redirect", Must, "RFC 9110 15.4.3", "A redirect has its status and Location", c => c.Case("/redirect", () =>
        {
            using var k = c.Connect();
            var r = k.Get("/redirect");
            Same(302, r.Status, "status");
            Same("/hello", r.Header("Location"), "Location");
        })),
        new("response/header-injection", Security, "RFC 9110 5.5", "User input in a header value cannot add another header", c =>
        {
            foreach (string v in new[] { "a%0d%0aX-Evil:%201", "a%0aX-Evil:%201", "a%0dX-Evil:%201", "a%0d%0a%0d%0a<script>", "a%00b" })
                c.Case(v, () =>
                {
                    using var k = c.Connect();
                    var r = k.Get("/inject?v=" + v);
                    That(r.Header("X-Evil") == null, "X-Evil was injected");
                    That(!r.Text.Contains("<script>"), "the body was injected");
                    foreach (var h in r.Headers) That(h.Value.IndexOfAny(['\r', '\n', '\0']) < 0, "control character in " + h.Key);
                });
        }),
        new("response/error-page", Security, "RFC 9110 15.6.1", "An error in the application gives a 500 without internal details", c => c.Case("/throw", () =>
        {
            using var k = c.Connect();
            var r = k.Get("/throw");
            Same(500, r.Status, "status");
            That(!r.Text.Contains("boom-detail"), "the error message was shown to the client");
        })),
        new("response/late-error", Must, "RFC 9112 8", "An error after sending began leaves the answer visibly incomplete", c => c.Case("/throw-late", () =>
        {
            using var k = c.Connect();
            try { k.Get("/throw-late"); }
            catch (ClosedException) { return; }
            throw new CheckFailed("the answer looked complete");
        })),
    ];
}
