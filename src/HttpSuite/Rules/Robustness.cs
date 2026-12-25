using System.Diagnostics;
using static HttpSuite.Check;
using static HttpSuite.Level;

namespace HttpSuite.Rules;

/// <summary>Slow clients, many clients, and random damage. Timeouts are fixed by CONTRACT.md.</summary>
static class Robustness
{
    const string H = "Host: h\r\n";
    const int Patience = 7000; // the contract sets 2-3 s; this allows for coarse timers

    static void EndsWithin(Check c, string name, string start, string drip = null) => c.Case(name, () =>
    {
        using var k = c.Connect();
        var clock = Stopwatch.StartNew();
        k.Send(start);
        while (clock.ElapsedMilliseconds < Patience)
        {
            k.TimeoutMs = 400;
            try { var r = k.Read(); Same(408, r.Status, "status"); return; }
            catch (ClosedException) { return; }
            catch (NoAnswerException) { if (drip != null) k.Send(drip); }
        }
        throw new CheckFailed($"still open after {Patience / 1000} s");
    });

    public static readonly Rule[] Rules =
    [
        new("slow/headers", Security, "CWE-400 (slowloris)", "A header section must arrive in time, however slowly it trickles in", c =>
        {
            EndsWithin(c, "stops in the middle", "GET /hello HTTP/1.1\r\nHost:");
            EndsWithin(c, "one field every 0.4 s", "GET /hello HTTP/1.1\r\n" + H, "X-Drip: 1\r\n");
        }),
        new("slow/body", Security, "CWE-400", "A body that stops arriving is given up", c =>
        {
            EndsWithin(c, "Content-Length", $"POST /body HTTP/1.1\r\n{H}Content-Length: 10\r\n\r\nab");
            EndsWithin(c, "chunked", $"POST /body HTTP/1.1\r\n{H}Transfer-Encoding: chunked\r\n\r\n5\r\nhe");
        }),
        new("slow/idle", Should, "RFC 9112 9.5", "Idle connections are closed after a while", c =>
        {
            c.Case("after a request", () => { using var k = c.Connect(); k.Get("/hello"); That(k.ClosesWithin(Patience), "still open"); });
            c.Case("without any request", () => { using var k = c.Connect(); That(k.ClosesWithin(Patience), "still open"); });
        }),
        new("load/slow-handlers", Must, "", "Eight waiting requests do not hold up a quick one", c => c.Case("8 x /slow", () =>
        {
            var slow = Enumerable.Range(0, 8).Select(_ => { var k = c.Connect(5000); k.Send($"GET /slow?ms=1000 HTTP/1.1\r\n{H}\r\n"); return k; }).ToList();
            try
            {
                Thread.Sleep(100);
                var clock = Stopwatch.StartNew();
                using (var k = c.Connect()) Same("hello", k.Get("/hello").Text, "body");
                That(clock.ElapsedMilliseconds < 600, $"the quick request took {clock.ElapsedMilliseconds} ms");
                foreach (var k in slow) Same("slow", k.Read().Text, "slow answer");
            }
            finally { slow.ForEach(k => k.Dispose()); }
        })),
        new("load/idle-connections", Must, "", "300 silent connections do not hold up a request", c => c.Case("300 connections", () =>
        {
            var idle = new List<RawClient>();
            try
            {
                for (int i = 0; i < 300; i++) idle.Add(c.Connect());
                var clock = Stopwatch.StartNew();
                using var k = c.Connect();
                Same("hello", k.Get("/hello").Text, "body");
                That(clock.ElapsedMilliseconds < 1500, $"took {clock.ElapsedMilliseconds} ms");
            }
            finally { idle.ForEach(k => k.Dispose()); }
        })),
        new("load/concurrent", Must, "", "16 clients with 50 requests each get their own answers", c => c.Case("800 requests", () =>
        {
            string wrong = null;
            InParallel(16, id =>
            {
                try
                {
                    using var k = c.Connect(10000);
                    for (int i = 0; i < 50 && wrong == null; i++)
                    {
                        string got = k.Get($"/echo?a={id}-{i}").Text;
                        if (got != $"GET|/echo|{id}-{i}||0|0") wrong = got;
                    }
                }
                catch (Exception ex) { wrong = ex.Message; }
            });
            That(wrong == null, "wrong answer: " + wrong);
        })),
        new("fuzz/mutated-requests", Security, "", "480 randomly damaged requests: valid answers only, and the server lives on", c =>
        {
            var problems = new List<string>();
            InParallel(8, id =>
            {
                var rnd = new Random(1000 + id); // fixed seeds, so a failure can be repeated
                for (int i = 0; i < 60; i++)
                {
                    byte[] input = Mutate(rnd, Bytes.Of(Seeds[rnd.Next(Seeds.Length)]));
                    try
                    {
                        using var k = c.Connect(250);
                        k.Send(input);
                        k.Read();
                    }
                    catch (Exception ex) when (ex is ClosedException or NoAnswerException) { }
                    catch (BadResponseException ex) { lock (problems) problems.Add($"{ex.Message} for {Bytes.Escape(input, 200)}"); }
                }
            });
            foreach (string p in problems) c.Case("random request", () => throw new CheckFailed(p));
            c.Case("still serving", () => { using var k = c.Connect(5000); Same("hello", k.Get("/hello").Text, "body"); });
        }),
    ];

    static void InParallel(int count, Action<int> work)
    {
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() => work(i))).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
    }

    static readonly string[] Seeds =
    [
        "GET / HTTP/1.1\r\nHost: a\r\n\r\n",
        "GET /echo?x=1&y=%20 HTTP/1.1\r\nHost: example.com:80\r\nUser-Agent: fuzz\r\nCookie: a=1; b=2\r\nAccept: */*\r\n\r\n",
        "POST /echo HTTP/1.1\r\nHost: h\r\nContent-Type: application/x-www-form-urlencoded\r\nContent-Length: 7\r\n\r\na=1&b=2",
        "POST /body HTTP/1.1\r\nHost: h\r\nTransfer-Encoding: chunked\r\n\r\n5\r\nhello\r\n0\r\n\r\n",
        "POST /upload HTTP/1.1\r\nHost: h\r\nContent-Type: multipart/form-data; boundary=B\r\nContent-Length: 70\r\n\r\n--B\r\nContent-Disposition: form-data; name=\"f\"; filename=\"x\"\r\n\r\nhi\r\n--B--",
        "HEAD /static/site.css HTTP/1.0\r\nConnection: keep-alive\r\n\r\n",
        "OPTIONS * HTTP/1.1\r\nHost: h\r\n\r\n",
        "GET http://proxy.example/hello?q HTTP/1.1\r\nHost: other\r\nExpect: 100-continue\r\n\r\n",
        "GET /static/site.css HTTP/1.1\r\nHost: h\r\nRange: bytes=0-3\r\nIf-Range: \"x\"\r\n\r\n",
    ];

    static readonly string[] Tokens =
        ["\r", "\n", "\r\n", " ", "\t", ":", "\0", "%", ",", ";", "\x80", "\xff", "chunked", "../", "Content-Length: 5\r\n", "Transfer-Encoding: chunked\r\n", "Host: x\r\n", "HTTP/1.1", "\r\n\r\n", "--", "=", "&"];

    static byte[] Mutate(Random rnd, byte[] source)
    {
        var b = new List<byte>(source);
        for (int n = rnd.Next(1, 5); n > 0; n--)
        {
            int at = b.Count == 0 ? 0 : rnd.Next(b.Count);
            switch (rnd.Next(6))
            {
                case 0: if (b.Count > 0) b[at] = (byte)rnd.Next(256); break;
                case 1: b.InsertRange(at, Bytes.Of(Tokens[rnd.Next(Tokens.Length)])); break;
                case 2: if (b.Count > 0) b.RemoveRange(at, Math.Min(b.Count - at, rnd.Next(1, 8))); break;
                case 3: if (b.Count > 0) b.InsertRange(at, b.GetRange(at, Math.Min(b.Count - at, rnd.Next(1, 20)))); break;
                case 4: b.RemoveRange(at, b.Count - at); break;
                case 5: b.Insert(at, (byte)rnd.Next(256)); break;
            }
        }
        return [.. b];
    }
}
