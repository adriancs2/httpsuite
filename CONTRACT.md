# The test app contract

`httpsuite` treats every server as a closed box. Each server needs one small **test app** that offers the pages below. The suite starts it, talks to it over the network, and stops it.

To add a server: write its test app in `servers/<name>/`, add it to `servers.json`, and run `httpsuite test <name>`.

Write the app the way a normal user of the server would. Do not add checks to make a rule pass: if the server lets something through, the suite should see it.

## Starting

The app gets two arguments: the **port** to listen on (`127.0.0.1` only) and the **content root**, an absolute folder. It must use these settings:

| Setting | Value |
| :--- | :--- |
| Largest request body | 1 MiB |
| Time to receive all request headers | 2 s |
| Time to wait for the next part of a body | 2 s |
| Idle keep-alive time | 3 s |

Everything else stays at the server's defaults. Error details must be off.

## Pages

Unless stated otherwise: status 200, `text/plain`, UTF-8.

| Path | Answer |
| :--- | :--- |
| `/hello` | `hello`, with the server's default content type |
| `/echo` | `METHOD\|path\|query a\|form a\|number of files\|body length` |
| `/echo/...` (anything below) | `path:` and the decoded path |
| `/host` | the host the application sees for this request |
| `/body` | the request body, unchanged, as `application/octet-stream` |
| `/upload` | form field `note`, then for each file `\|field:filename:length:sum` (sum of all byte values) |
| `/json` | `{}`; `Content-Type: application/json` and `Cache-Control: no-store` are set with the general "set header" function |
| `/cookie` | `theme=` and the cookie `theme`; sets the cookie `sid=abc`, HttpOnly, SameSite=Lax |
| `/inject` | `ok`; sets the header `X-Value` to the query value `v` |
| `/redirect` | the server's redirect (302) to `/hello` |
| `/stream` | `a`, `b`, `c`, flushed one by one |
| `/big` | 1 MiB of `x` |
| `/slow?ms=N` | waits N ms, then `slow` |
| `/throw` | the handler fails with the message `boom-detail` |
| `/throw-late` | writes and flushes `partial`, then fails the same way |
| `/static/...` | files from `<root>/public/static`, using the server's **own static file support** |
| `/mapped/...` | see below |
| anything else | 404 |

### `/mapped/`

This page is **deliberately naive**. It passes the decoded URL path to the server's map-path function (content root = `<root>`) and sends the resulting file, or 404. There is no other check. It shows whether the server protects an application that relies on that function alone.

## Files

The suite creates a fresh copy for each run:

```text
work/
  outside.txt                         private
  root-private/x.txt                  private (name starts like "root")
  root/                               <- content root
    secret.txt                        private
    app_data/config.json              private
    public-private/x.txt              private (name starts like "public")
    mapped/ok.txt, mapped/sub/deep.txt
    public/static/site.css, sub/a b.txt, .well-known/token.txt
    public/static/.env, .env.json, .git/config, .git/config.txt, sub/.hidden.txt     private
```

Every private file contains the same marker, so a leak is never a matter of interpretation.
