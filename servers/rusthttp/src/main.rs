//! Test app for rusthttp. The pages are described in CONTRACT.md.

use rusthttp::{HttpContext, HttpCookie, HttpServer, SameSite, ServerOptions};
use std::path::PathBuf;
use std::time::Duration;

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let root = PathBuf::from(&args[2]);
    let mut o = ServerOptions::new(format!("127.0.0.1:{}", args[1]));
    o.static_root = Some(root.join("public"));
    o.content_root = root;
    o.max_body_bytes = 1024 * 1024;
    o.header_timeout = Duration::from_secs(2);
    o.io_timeout = Duration::from_secs(2);
    o.keep_alive_timeout = Duration::from_secs(3);
    HttpServer::bind(o).unwrap().run(on_request).unwrap();
}

fn text(ctx: &mut HttpContext, status: u16, body: impl AsRef<str>) {
    ctx.response.status_code = status;
    ctx.response.content_type = "text/plain; charset=utf-8".to_string();
    ctx.response.write(body);
}

fn on_request(ctx: &mut HttpContext) {
    // Files under /static/ were served before this handler ran (static_root).
    let path = ctx.request.path();
    if path.starts_with("/mapped/") {
        // Deliberately naive: the server's own map_path is the only protection.
        let file = ctx.request.map_path(&path);
        if !(file.is_file() && ctx.response.transmit_file(file).is_ok()) {
            text(ctx, 404, "not found");
        }
        return;
    }
    if path.starts_with("/echo/") {
        return text(ctx, 200, format!("path:{path}"));
    }
    match path.as_str() {
        "/hello" => ctx.response.write("hello"),
        "/echo" => {
            let r = &ctx.request;
            let line = format!(
                "{}|{path}|{}|{}|{}|{}",
                r.http_method(), &r.query_string()["a"], &r.form()["a"], r.files().len(), r.content_length()
            );
            text(ctx, 200, line)
        }
        "/host" => {
            let host = ctx.request.host().to_string();
            text(ctx, 200, host)
        }
        "/body" => {
            ctx.response.content_type = "application/octet-stream".to_string();
            let body = ctx.request.body_bytes().to_vec();
            ctx.response.write_bytes(&body)
        }
        "/upload" => {
            let mut out = ctx.request.form()["note"].to_string();
            for f in ctx.request.files().iter() {
                let sum: u64 = f.data.iter().map(|&b| u64::from(b)).sum();
                out += &format!("|{}:{}:{}:{sum}", f.field_name, f.file_name, f.data.len());
            }
            text(ctx, 200, out)
        }
        "/json" => {
            ctx.response.set_header("Content-Type", "application/json");
            ctx.response.set_header("Cache-Control", "no-store");
            ctx.response.write("{}")
        }
        "/cookie" => {
            ctx.response.set_cookie(HttpCookie::new("sid", "abc").with_http_only(true).with_same_site(SameSite::Lax));
            let theme = ctx.request.cookies().get("theme").unwrap_or("").to_string();
            text(ctx, 200, format!("theme={theme}"))
        }
        "/inject" => {
            let v = ctx.request.query_string()["v"].to_string();
            ctx.response.set_header("X-Value", v);
            text(ctx, 200, "ok")
        }
        "/redirect" => ctx.response.redirect("/hello"),
        "/stream" => {
            for part in ["a", "b", "c"] {
                ctx.response.write(part);
                if ctx.response.flush().is_err() {
                    return;
                }
            }
        }
        "/big" => text(ctx, 200, "x".repeat(1024 * 1024)),
        "/slow" => {
            let ms = ctx.request.query_string()["ms"].parse().unwrap_or(0);
            std::thread::sleep(Duration::from_millis(ms));
            text(ctx, 200, "slow")
        }
        "/throw" => panic!("boom-detail"),
        "/throw-late" => {
            ctx.response.write("partial");
            let _ = ctx.response.flush();
            panic!("boom-detail")
        }
        _ => text(ctx, 404, "not found"),
    }
}
