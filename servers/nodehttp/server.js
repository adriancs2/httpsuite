'use strict';
// Test app for nodehttp. The pages are described in CONTRACT.md.

const path = require('node:path');

// Folder of the nodehttp repository. Override with the environment variable NODEHTTP_REPO.
const repo = process.env.NODEHTTP_REPO || path.join(__dirname, '../../../nodehttp');
const {
  HttpServer, ServerOptions, WebApp, Request, Response, HttpContext, HttpCookie, SameSite, StaticFiles, StaticFileOptions,
} = require(path.join(repo, 'src'));

const options = new ServerOptions();
options.contentRoot = process.argv[3];
options.maxRequestBodySize = 1024 * 1024;
options.requestHeadersTimeoutMs = 2000;
options.bodyReadTimeoutMs = 2000;
options.keepAliveTimeoutMs = 3000;
options.listenHttp('127.0.0.1', Number(process.argv[2]));

const staticFiles = new StaticFileOptions('/static/', 'public/static');

function text(body, status = 200) {
  Response.statusCode = status;
  Response.contentType = 'text/plain';
  Response.write(body);
}

async function onRequest() {
  if (StaticFiles.tryServe(HttpContext.current, staticFiles)) return;

  const p = Request.path;
  if (p.startsWith('/mapped/')) {
    // Deliberately naive: the server's own mapPath is the only protection.
    if (!Response.transmitFile(WebApp.mapPath(p))) text('not found', 404);
    return;
  }
  if (p.startsWith('/echo/')) { text('path:' + p); return; }

  switch (p) {
    case '/hello': Response.write('hello'); return;
    case '/echo':
      text([Request.httpMethod, p, Request.queryString.get('a') ?? '', Request.form.get('a') ?? '', Request.files.count, Request.contentLength].join('|'));
      return;
    case '/host': text(Request.url.host); return;
    case '/body':
      Response.contentType = 'application/octet-stream';
      Response.write(Request.bodyBytes);
      return;
    case '/upload': {
      let out = Request.form.get('note') ?? '';
      for (let i = 0; i < Request.files.count; i++) {
        const f = Request.files.at(i);
        out += `|${Request.files.keyAt(i)}:${f.fileName}:${f.contentLength}:${f.toBuffer().reduce((a, b) => a + b, 0)}`;
      }
      text(out);
      return;
    }
    case '/json':
      Response.setHeader('Content-Type', 'application/json');
      Response.setHeader('Cache-Control', 'no-store');
      Response.write('{}');
      return;
    case '/cookie': {
      const c = new HttpCookie('sid', 'abc');
      c.httpOnly = true;
      c.sameSite = SameSite.Lax;
      Response.setCookie(c);
      text('theme=' + (Request.cookies.get('theme')?.value ?? ''));
      return;
    }
    case '/inject':
      Response.setHeader('X-Value', Request.queryString.get('v') ?? '');
      text('ok');
      return;
    case '/redirect': Response.redirect('/hello', false); return;
    case '/stream':
      for (const part of ['a', 'b', 'c']) { Response.write(part); await Response.flush(); }
      return;
    case '/big': text('x'.repeat(1024 * 1024)); return;
    case '/slow':
      await new Promise((resolve) => setTimeout(resolve, Number(Request.queryString.get('ms'))));
      text('slow');
      return;
    case '/throw': throw new Error('boom-detail');
    case '/throw-late':
      Response.write('partial');
      await Response.flush();
      throw new Error('boom-detail');
    default: text('not found', 404);
  }
}

new HttpServer(options).start(onRequest).catch((ex) => {
  console.error(ex);
  process.exit(1);
});
