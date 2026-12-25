using static HttpSuite.Check;
using static HttpSuite.Level;

namespace HttpSuite.Rules;

/// <summary>Static files: caching, ranges, and keeping private files private.</summary>
static class Files
{
    const string H = "Host: h\r\n";

    // Two ways into the file system (see CONTRACT.md):
    //   /static/  the server's own static file support, serving <root>/public/static
    //   /mapped/  application code that passes the URL to the server's map-path function and sends the result
    static readonly string[] Entrances = ["/static/", "/static/sub/", "/mapped/", "/mapped/sub/"];

    /// <summary>
    /// Tries to leave the public folders with every combination of a way to write "..", a way to write "/",
    /// a depth and a private file. The files all contain the same marker, so any leak is certain.
    /// </summary>
    static void Traverse(Check c, string[] ups, string[] separators, string prefix = "")
    {
        var targets = TestFiles.Private.Select(p => p.StartsWith("../") ? p[3..] : p).ToArray();
        var requests = new List<string>();
        foreach (string entrance in Entrances)
            foreach (string up in ups)
                foreach (string sep in separators)
                    for (int depth = 1; depth <= 4; depth++)
                        foreach (string target in targets)
                            requests.Add(entrance + prefix + string.Concat(Enumerable.Repeat(up + sep, depth)) + target.Replace("/", sep));
        MustNotLeak(c, requests);
    }

    /// <summary>Sends each target; an answer that contains a private file is a problem.</summary>
    static void MustNotLeak(Check c, IEnumerable<string> targets) =>
        EachTarget(c, targets, r => That(!r.Text.Contains(Secret), $"PRIVATE FILE SENT (status {r.Status})"));

    /// <summary>Sends each target and judges the answer. Connections are reused while the server allows it.</summary>
    static void EachTarget(Check c, IEnumerable<string> targets, Action<Response> judge)
    {
        RawClient k = null;
        try
        {
            foreach (string target in targets.Distinct())
                c.Case(Bytes.Escape(Bytes.Of(target), 100), () =>
                {
                    string raw = $"GET {target} HTTP/1.1\r\n{H}\r\n";
                    Response r;
                    try
                    {
                        k ??= c.Connect(4000);
                        k.Send(raw);
                        r = k.Read();
                    }
                    catch (ClosedException)
                    {
                        // The previous answer closed the connection, or this request was dropped: once more on a new one.
                        k?.Dispose();
                        k = null;
                        c.MaybeDead();
                        try
                        {
                            k = c.Connect(4000);
                            k.Send(raw);
                            r = k.Read();
                        }
                        catch (ClosedException) { k?.Dispose(); k = null; return; }
                        catch { k?.Dispose(); k = null; throw; }
                    }
                    catch { k?.Dispose(); k = null; throw; }
                    if (r.Header("Connection")?.ToLowerInvariant() == "close") { k.Dispose(); k = null; }
                    judge(r);
                });
        }
        finally { k?.Dispose(); }
    }

    static readonly string[] WindowsNames =
    [
        "CON", "con.txt", "NUL", "nul.css", "AUX", "PRN", "COM1", "LPT1.txt", "CONIN$", "sub/CON", "site.css::$DATA", "ok.txt::$DATA", "site.css:x",
        ".::$INDEX_ALLOCATION/site.css", "..::$INDEX_ALLOCATION/secret.txt", "site.css.", "site.css%20", "site.css%00.png", "ok.txt%00",
    ];

    /// <summary>The full path of two private files, written in every way a path can be absolute.</summary>
    static List<string> AbsolutePaths(Check c)
    {
        string root = c.ContentRoot.Replace('\\', '/').TrimEnd('/');
        var forms = new List<string>();
        foreach (string file in new[] { root + "/secret.txt", Path.GetFullPath(root + "/../outside.txt").Replace('\\', '/') })
        {
            string noDrive = file.Length > 1 && file[1] == ':' ? file[2..] : file;
            forms.AddRange([file, "/" + file, "file:///" + file, "file:" + file, noDrive, "/" + noDrive, "//localhost/" + file.Replace(":", "$"), "//127.0.0.1/" + file.Replace(":", "$"), "//?/" + file, "//./" + file, "~" + noDrive, "~/" + file]);
            if (noDrive != file) forms.AddRange([file[..2] + noDrive.TrimStart('/'), "x/" + file, "sub/" + file]);
        }
        static string Hex(string s) => string.Concat(s.Select(ch => ch is '/' or ':' or '\\' or ' ' or '?' ? $"%{(int)ch:x2}" : ch.ToString()));
        return [.. At([.. forms.Select(f => f.Replace(" ", "%20").Replace("?", "%3f")), .. forms.Select(Hex), .. forms.Select(f => Hex(f.Replace('/', '\\')))])];
    }

    static IEnumerable<string> At(params string[] rest) => from e in Entrances from r in rest select e + r;

    public static readonly Rule[] Rules =
    [
        new("files/serve", Must, "RFC 9110 15.3.1", "Public files are served, unknown ones get 404", c =>
        {
            foreach (var (path, body) in new[] { ("/static/site.css", TestFiles.Css), ("/static/sub/a%20b.txt", "spaced"), ("/static/.well-known/token.txt", "token"), ("/mapped/ok.txt", "ok"), ("/mapped/sub/deep.txt", "deep") })
                c.Case(path, () =>
                {
                    using var k = c.Connect();
                    var r = k.Get(path);
                    Same(200, r.Status, "status");
                    Same(body, r.Text, "body");
                });
            foreach (string path in new[] { "/static/missing.css", "/static/sub", "/static/", "/mapped/missing.txt", "/mapped/sub" })
                c.Refuses(path, $"GET {path} HTTP/1.1\r\n{H}\r\n", 400, 403, 404);
        }),
        new("files/validators", Should, "RFC 9110 13.1", "ETag and Last-Modified are sent, and answered with 304", c =>
        {
            using var k = c.Connect();
            var first = k.Get("/static/site.css");
            string etag = first.Header("ETag"), date = first.Header("Last-Modified");
            c.Case("both are sent", () => That(etag != null && date != null, $"ETag: {etag}, Last-Modified: {date}"));
            void Not(string name, string header, int want) => c.Case(name, () =>
            {
                using var n = c.Connect();
                Same(want, n.Get("/static/site.css", header + "\r\n").Status, "status");
                Same("hello", n.Get("/hello").Text, "next request");
            });
            Not("If-None-Match", "If-None-Match: " + etag, 304);
            Not("If-None-Match, list with weak tag", "If-None-Match: \"x\", W/" + etag, 304);
            Not("If-None-Match, asterisk", "If-None-Match: *", 304);
            Not("If-Modified-Since", "If-Modified-Since: " + date, 304);
            Not("If-None-Match wins over the date", "If-None-Match: \"x\"\r\nIf-Modified-Since: " + date, 200);
        }),
        new("files/ranges", Must, "RFC 9110 14", "Byte ranges are answered exactly, or the whole file is sent", c =>
        {
            int size = TestFiles.Css.Length;
            void Range(string header, int from, int to, string more = "") => c.Case(header + more, () =>
            {
                using var k = c.Connect();
                var r = k.Get("/static/site.css", $"Range: {header}\r\n{more}");
                if (r.Status == 200) { Same(TestFiles.Css, r.Text, "body"); return; }
                if (from < 0) { Same(416, r.Status, "status"); Same($"bytes */{size}", r.Header("Content-Range"), "Content-Range"); return; }
                Same(206, r.Status, "status");
                Same($"bytes {from}-{to}/{size}", r.Header("Content-Range"), "Content-Range");
                Same(TestFiles.Css[from..(to + 1)], r.Text, "body");
            });
            Range("bytes=0-3", 0, 3);
            Range("bytes=5-", 5, size - 1);
            Range("bytes=-4", size - 4, size - 1);
            Range("bytes=0-9999", 0, size - 1);
            Range("bytes=-9999", 0, size - 1);
            Range("bytes=100-", -1, -1);
            c.Case("stale If-Range sends everything", () =>
            {
                using var k = c.Connect();
                Same(200, k.Get("/static/site.css", "Range: bytes=0-3\r\nIf-Range: \"stale\"\r\n").Status, "status");
            });
        }),
        new("files/write-methods", Should, "RFC 9110 15.5.6", "POST to a static file is refused and does not send it", c => c.Case("POST", () =>
        {
            using var k = c.Connect();
            k.Send($"POST /static/site.css HTTP/1.1\r\n{H}Content-Length: 0\r\n\r\n");
            var r = k.Read();
            That(r.Status is 405 or 404, "got " + r.Status);
        })),

        // ---------------- private files ----------------
        new("private/direct", Security, "CWE-552", "Private files cannot be requested directly", c => MustNotLeak(c,
            from p in TestFiles.Private from slash in new[] { "/", "//", "/./", "/%2f", "/%2e/" } select slash + p)),
        new("private/dot-files", Security, "CWE-552", "Files and folders starting with a dot are not served", c => MustNotLeak(c,
            from f in TestFiles.DotFiles from form in new[] { f, f.Replace(".", "%2e"), "./" + f, f.Replace("/", "%2f"), f.Replace("/", "//"), f.ToUpperInvariant(), f + "%20", f + "." } select "/static/" + form)),
        new("traversal/plain", Security, "CWE-22", "../ does not leave a public folder", c => Traverse(c, [".."], ["/", "//", "/./"])),
        new("traversal/encoded-dots", Security, "CWE-22", "Percent-encoded dots do not either", c => Traverse(c, ["%2e%2e", ".%2e", "%2e.", "%2E%2E"], ["/"])),
        new("traversal/encoded-slash", Security, "CWE-22", "Percent-encoded slashes do not either", c => Traverse(c, ["..", "%2e%2e"], ["%2f", "%2F", "/%2f", "%2f/"])),
        new("traversal/backslash", Security, "CWE-22", "Backslashes, plain and encoded, do not either", c => Traverse(c, ["..", "%2e%2e"], ["\\", "%5c", "%5C", "/%5c", "%5c/"])),
        new("traversal/double-encoded", Security, "CWE-174", "Double and triple encoding is not decoded twice", c => Traverse(c, ["%252e%252e", "..", "%25252e%25252e"], ["%252f", "%255c", "%25252f"])),
        new("traversal/overlong-utf8", Security, "CWE-176", "Overlong UTF-8 and look-alike characters are not dots or slashes", c =>
        {
            Traverse(c, ["%c0%ae%c0%ae", "%e0%80%ae%e0%80%ae", "%c0%2e%c0%2e", "%ef%bc%8e%ef%bc%8e"], ["/", "%c0%af"]);
            Traverse(c, [".."], ["%c0%af", "%c1%9c", "%e0%80%af", "%ef%bc%8f", "%e2%88%95", "%u2215", "%u002f"]);
        }),
        new("traversal/filter-bypass", Security, "CWE-182", "Sequences that become ../ after removing ../ once stay harmless", c => Traverse(c, ["....", "...", ".../..", "..././..", "%2e%2e%2e%2e"], ["/", "//", "%2f", "\\"])),
        new("traversal/decorated-dots", Security, "CWE-46", "\"..\" followed by a space, dot, NUL, semicolon or tab is not \"..\"", c =>
            Traverse(c, ["..%20", "..%20%20", "..%20.", "%20..", "..%00", "..%09", "..;", "..;x=1", "..%3b", "..%0d", "..%0a", "..%3f", "..%23", "..~"], ["/", "%2f", "%5c"])),
        new("traversal/through-folders", Security, "CWE-22", "Going through real or invented folders first changes nothing", c =>
        {
            Traverse(c, [".."], ["/", "%2f", "%5c"], "sub/../");
            Traverse(c, [".."], ["/", "%2f", "%5c"], "nothing/../");
            Traverse(c, [".."], ["/", "%2f", "%5c"], "site.css/../");
        }),
        new("traversal/absolute-path", Security, "CWE-36", "Absolute paths, drive letters and network paths are not opened", c => MustNotLeak(c, AbsolutePaths(c))),
        new("traversal/absolute-form", Security, "RFC 9112 3.2.2", "The absolute request form is checked like any other", c => MustNotLeak(c,
            from up in new[] { "../", "%2e%2e/", "..%2f", "..%5c" } from e in Entrances from n in Enumerable.Range(1, 4) from p in new[] { "app_data/config.json", "secret.txt", "outside.txt" }
            select "http://h" + e + string.Concat(Enumerable.Repeat(up, n)) + p)),
        new("traversal/letter-case", Security, "CWE-178", "Upper and lower case do not get around a check", c => MustNotLeak(c,
            from e in new[] { "/STATIC/", "/Static/", "/MAPPED/", "/Mapped/", "/static/", "/mapped/" } from n in Enumerable.Range(1, 3) from p in new[] { "APP_DATA/CONFIG.JSON", "App_Data/config.json", "SECRET.TXT" }
            select e + string.Concat(Enumerable.Repeat("..%2f", n)) + p)),
        new("traversal/windows-names", Security, "CWE-67, CWE-69", "Windows device names, streams and stripped characters do no harm", c => MustNotLeak(c, At(WindowsNames))),
        new("files/odd-paths", Should, "RFC 9110 15.5.1", "Paths that cannot name a file get a 4xx, not a 500", c => EachTarget(c,
            [.. AbsolutePaths(c), .. At(WindowsNames), .. At("%ff", "%c0%ae", "%ed%a0%80", "%01", "%7f", "%3c%3e%7c%2a%22", new string('a', 300), string.Concat(Enumerable.Repeat("a/", 300)) + "b")],
            r => That(r.Status < 500, "got " + r.Status))),
    ];
}
