// Test app for cshttp. The pages are described in CONTRACT.md.
using System;
using System.Linq;
using System.Net;
using System.Threading;
using cshttp;

static class Program
{
    static void Main(string[] args)
    {
        var options = new ServerOptions
        {
            ContentRoot = args[1],
            MaxRequestBodySize = 1024 * 1024,
            RequestHeadersTimeout = TimeSpan.FromSeconds(2),
            BodyReadTimeout = TimeSpan.FromSeconds(2),
            KeepAliveTimeout = TimeSpan.FromSeconds(3),
        };
        options.ListenHttp(IPAddress.Loopback, int.Parse(args[0]));
        new HttpServer(options).Run(ctx => OnRequest());
    }

    static void OnRequest()
    {
        if (StaticFiles.TryServe("/static/", "public/static")) return;

        string path = Request.Path;
        if (path.StartsWith("/mapped/", StringComparison.Ordinal))
        {
            // Deliberately naive: the server's own MapPath is the only protection.
            if (!Response.TransmitFile(WebApp.MapPath(path))) Text("not found", 404);
            return;
        }
        if (path.StartsWith("/echo/", StringComparison.Ordinal)) { Text("path:" + path); return; }

        switch (path)
        {
            case "/hello": Response.Write("hello"); return;
            case "/echo": Text($"{Request.HttpMethod}|{path}|{Request.QueryString["a"]}|{Request.Form["a"]}|{Request.Files.Count}|{Request.ContentLength}"); return;
            case "/host": Text(Request.Url.Authority); return;
            case "/body":
                Response.ContentType = "application/octet-stream";
                Response.BinaryWrite(Request.BodyBytes);
                return;
            case "/upload":
                string files = "";
                for (int i = 0; i < Request.Files.Count; i++)
                {
                    HttpPostedFile f = Request.Files[i];
                    byte[] data = new byte[f.ContentLength];
                    f.InputStream.ReadExactly(data);
                    files += $"|{Request.Files.GetKey(i)}:{f.FileName}:{data.Length}:{data.Sum(b => (long)b)}";
                }
                Text(Request.Form["note"] + files);
                return;
            case "/json":
                Response.SetHeader("Content-Type", "application/json");
                Response.SetHeader("Cache-Control", "no-store");
                Response.Write("{}");
                return;
            case "/cookie":
                Response.SetCookie(new HttpCookie("sid", "abc") { HttpOnly = true, SameSite = SameSiteMode.Lax });
                Text("theme=" + Request.Cookies["theme"]?.Value);
                return;
            case "/inject":
                Response.SetHeader("X-Value", Request.QueryString["v"]);
                Text("ok");
                return;
            case "/redirect": Response.Redirect("/hello", false); return;
            case "/stream":
                foreach (string part in new[] { "a", "b", "c" }) { Response.Write(part); Response.Flush(); }
                return;
            case "/big": Text(new string('x', 1024 * 1024)); return;
            case "/slow":
                Thread.Sleep(int.Parse(Request.QueryString["ms"]));
                Text("slow");
                return;
            case "/throw": throw new InvalidOperationException("boom-detail");
            case "/throw-late":
                Response.Write("partial");
                Response.Flush();
                throw new InvalidOperationException("boom-detail");
            default: Text("not found", 404); return;
        }
    }

    static void Text(string body, int status = 200)
    {
        Response.StatusCode = status;
        Response.ContentType = "text/plain";
        Response.Write(body);
    }
}
