//! Test app for zighttp. The pages are described in CONTRACT.md.

const std = @import("std");
const zighttp = @import("zighttp");
const HttpContext = zighttp.HttpContext;

pub fn main(init: std.process.Init) !void {
    const arena = init.arena.allocator();
    const args = try init.minimal.args.toSlice(arena);
    const binding = try std.fmt.allocPrint(arena, "127.0.0.1:{s}", .{args[1]});
    var server = try zighttp.HttpServer.bind(init.gpa, init.io, .{
        .bindings = &.{binding},
        .content_root = args[2],
        .static_root = try std.fs.path.join(arena, &.{ args[2], "public" }),
        .max_body_bytes = 1024 * 1024,
        .header_timeout_ms = 2000,
        .io_timeout_ms = 2000,
        .keep_alive_timeout_ms = 3000,
    });
    try server.run(onRequest);
}

fn text(ctx: *HttpContext, status: u16, body: []const u8) !void {
    ctx.response.status_code = status;
    try ctx.response.setContentType("text/plain; charset=utf-8");
    try ctx.response.write(body);
}

fn print(ctx: *HttpContext, comptime fmt: []const u8, args: anytype) !void {
    const s = try std.fmt.allocPrint(ctx.allocator, fmt, args);
    defer ctx.allocator.free(s);
    try ctx.response.write(s);
}

fn onRequest(ctx: *HttpContext) anyerror!void {
    // Files under /static/ were served before this handler ran (static_root).
    const req = &ctx.request;
    const res = &ctx.response;
    const path = req.path();
    const is = struct {
        fn is(a: []const u8, b: []const u8) bool {
            return std.mem.eql(u8, a, b);
        }
    }.is;

    if (std.mem.startsWith(u8, path, "/mapped/")) {
        // Deliberately naive: the server's own mapPath is the only protection.
        const file = try req.mapPath(ctx.allocator, path);
        defer ctx.allocator.free(file);
        res.transmitFile(file) catch return text(ctx, 404, "not found");
        return;
    }
    if (std.mem.startsWith(u8, path, "/echo/")) {
        try text(ctx, 200, "path:");
        return res.write(path);
    }

    if (is(path, "/hello")) return res.write("hello");
    if (is(path, "/echo")) {
        try text(ctx, 200, "");
        return print(ctx, "{s}|{s}|{s}|{s}|{d}|{d}", .{
            req.httpMethod(), path, req.queryString().getOrEmpty("a"), req.form().getOrEmpty("a"), req.files().len(), req.contentLength(),
        });
    }
    if (is(path, "/host")) return text(ctx, 200, req.host());
    if (is(path, "/body")) {
        try res.setContentType("application/octet-stream");
        return res.writeBytes(req.bodyBytes());
    }
    if (is(path, "/upload")) {
        try text(ctx, 200, req.form().getOrEmpty("note"));
        for (req.files().items()) |f| {
            var sum: u64 = 0;
            for (f.data) |b| sum += b;
            try print(ctx, "|{s}:{s}:{d}:{d}", .{ f.field_name, f.file_name, f.data.len, sum });
        }
        return;
    }
    if (is(path, "/json")) {
        try res.setHeader("Content-Type", "application/json");
        try res.setHeader("Cache-Control", "no-store");
        return res.write("{}");
    }
    if (is(path, "/cookie")) {
        try res.setCookie(.{ .name = "sid", .value = "abc", .http_only = true, .same_site = .lax });
        try text(ctx, 200, "theme=");
        return res.write(req.cookies().getOrEmpty("theme"));
    }
    if (is(path, "/inject")) {
        try res.setHeader("X-Value", req.queryString().getOrEmpty("v"));
        return text(ctx, 200, "ok");
    }
    if (is(path, "/redirect")) return res.redirect("/hello");
    if (is(path, "/stream")) {
        for ([_][]const u8{ "a", "b", "c" }) |part| {
            try res.write(part);
            try res.flush();
        }
        return;
    }
    if (is(path, "/big")) {
        try text(ctx, 200, "");
        const chunk: [1024]u8 = @splat('x');
        for (0..1024) |_| try res.write(&chunk);
        return;
    }
    if (is(path, "/slow")) {
        const ms = try std.fmt.parseInt(i64, req.queryString().getOrEmpty("ms"), 10);
        try ctx.io.sleep(.fromMilliseconds(ms), .awake);
        return text(ctx, 200, "slow");
    }
    if (is(path, "/throw")) return error.BoomDetail;
    if (is(path, "/throw-late")) {
        try res.write("partial");
        try res.flush();
        return error.BoomDetail;
    }
    return text(ctx, 404, "not found");
}
