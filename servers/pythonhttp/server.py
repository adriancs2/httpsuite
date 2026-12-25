"""Test app for pythonhttp. The pages are described in CONTRACT.md."""

from __future__ import annotations

import os
import sys
import time

# Add sibling pythonhttp/src to sys.path (works with embeddable Python too)
_REPO_SRC = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", "..", "..", "pythonhttp", "src"))
if _REPO_SRC not in sys.path:
    sys.path.insert(0, _REPO_SRC)

from pythonhttp import (
    HttpCookie,
    HttpServer,
    Request,
    Response,
    SameSiteMode,
    ServerOptions,
    StaticFiles,
    WebApp,
)


def text(body: str, status: int = 200) -> None:
    Response.status_code = status
    Response.content_type = "text/plain"
    Response.write(body)


def on_request() -> None:
    if StaticFiles.try_serve("/static/", "public/static"):
        return

    path = Request.path
    if path.startswith("/mapped/"):
        # Deliberately naive: the server's own map_path is the only protection.
        if not Response.transmit_file(WebApp.map_path(path)):
            text("not found", 404)
        return
    if path.startswith("/echo/"):
        text("path:" + path)
        return

    if path == "/hello":
        Response.write("hello")
        return
    if path == "/echo":
        qa = Request.query_string["a"] or ""
        fa = Request.form["a"] or ""
        text(f"{Request.http_method}|{path}|{qa}|{fa}|{Request.files.count}|{Request.content_length}")
        return
    if path == "/host":
        text(Request.url.authority)
        return
    if path == "/body":
        Response.content_type = "application/octet-stream"
        Response.binary_write(Request.body_bytes)
        return
    if path == "/upload":
        parts = [Request.form["note"] or ""]
        for i in range(Request.files.count):
            f = Request.files[i]
            assert f is not None
            data = f.to_bytes()
            parts.append(f"{Request.files.get_key(i)}:{f.file_name}:{len(data)}:{sum(data)}")
        text("|".join(parts))
        return
    if path == "/json":
        Response.set_header("Content-Type", "application/json")
        Response.set_header("Cache-Control", "no-store")
        Response.write("{}")
        return
    if path == "/cookie":
        Response.set_cookie(HttpCookie("sid", "abc", http_only=True, same_site=SameSiteMode.LAX))
        ck = Request.cookies["theme"]
        text("theme=" + (ck.value if ck is not None else ""))
        return
    if path == "/inject":
        Response.set_header("X-Value", Request.query_string["v"])
        text("ok")
        return
    if path == "/redirect":
        Response.redirect("/hello", end_response=False)
        return
    if path == "/stream":
        for part in ("a", "b", "c"):
            Response.write(part)
            Response.flush()
        return
    if path == "/big":
        text("x" * (1024 * 1024))
        return
    if path == "/slow":
        ms = int(Request.query_string["ms"] or "0")
        time.sleep(ms / 1000.0)
        text("slow")
        return
    if path == "/throw":
        raise RuntimeError("boom-detail")
    if path == "/throw-late":
        Response.write("partial")
        Response.flush()
        raise RuntimeError("boom-detail")

    text("not found", 404)


def main() -> None:
    port = int(sys.argv[1])
    root = sys.argv[2]
    options = ServerOptions()
    options.content_root = root
    options.max_request_body_size = 1024 * 1024
    options.request_headers_timeout = 2.0
    options.body_read_timeout = 2.0
    options.keep_alive_timeout = 3.0
    options.listen_http(port, "127.0.0.1")
    HttpServer(options).run(lambda _ctx: on_request())


if __name__ == "__main__":
    main()
