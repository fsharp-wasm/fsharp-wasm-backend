// End-to-end of the typed API: one contract (demos/api-todo/Contract.fs), three programs.  The server is ApiTodo.wasm on the host of fsharp-wasm-edge, the page is
// ApiTodoWeb.wasm in a real Chromium, the desktop client runs under .NET; what one does the others see.
//   eval "$(bash ../fsharp-wasm-core/tools/fw/latest.sh --export)"
//   bash build/build.sh --module api && bash build/build.sh --module api-web && node tests/e2e/api.mjs
//   EDGE_DIR            a checkout of fsharp-wasm-edge (default ../fsharp-wasm-edge)
import { execFile } from 'node:child_process';
import http from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { promisify } from 'node:util';

const root = fileURLToPath(new URL('../..', import.meta.url));
const edge = process.env.EDGE_DIR ?? join(root, '../fsharp-wasm-edge');
const { createServer } = await import(pathToFileURL(join(edge, 'host/runtime/server.js')).href);
const { memoryStore } = await import(pathToFileURL(join(edge, 'host/runtime/stores.js')).href);
const { launch, checker } = await import('@fsharp-wasm/runtime/testing');

const app = createServer({ module: await readFile(join(root, 'dist/ApiTodo.wasm')), hostName: 'e2e', store: memoryStore() });
const types = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.wasm': 'application/wasm' };
const pages = join(root, 'dist/api-web');
const server = http.createServer(async (req, res) => {
  const url = new URL(req.url, 'http://x');
  if (url.pathname.startsWith('/web/')) {
    try {
      const path = normalize(join(pages, url.pathname.slice('/web/'.length) || 'index.html'));
      if (!path.startsWith(pages)) throw new Error('outside');
      const content = await readFile(path);
      res.writeHead(200, { 'content-type': types[extname(path)] ?? 'application/octet-stream' });
      return res.end(content);
    } catch { res.writeHead(404); return res.end('not found'); }
  }
  const chunks = [];
  for await (const c of req) chunks.push(c);
  const hasBody = req.method !== 'GET' && req.method !== 'HEAD';
  const response = await app.fetch(new Request(`http://${req.headers.host}${req.url}`, {
    method: req.method, headers: Object.entries(req.headers).map(([k, v]) => [k, String(v)]), body: hasBody && chunks.length ? Buffer.concat(chunks) : undefined }));
  res.writeHead(response.status, Object.fromEntries(response.headers));
  res.end(Buffer.from(await response.arrayBuffer()));
});
await new Promise((resolve) => server.listen(0, resolve));
const base = `http://127.0.0.1:${server.address().port}`;
const api = async (path, init) => { const r = await fetch(base + path, init); const text = await r.text(); return { status: r.status, body: text ? JSON.parse(text) : null }; };

const { check, failures } = checker();
const { browser, page, errors } = await launch();
const rows = () => page.$$eval('#app li span', (els) => els.map((e) => e.textContent));
const shows = (expected) => page.waitForFunction((e) => JSON.stringify([...document.querySelectorAll('#app li span')].map((s) => s.textContent)) === e, JSON.stringify(expected), { timeout: 8000 })
  .then(() => true, () => false);

try {
  // the server alone
  const empty = await api('/api/todos');
  check('an empty list', empty.status === 200 && JSON.stringify(empty.body) === '[]', JSON.stringify(empty));
  const refused = await api('/api/todos', { method: 'POST', body: '{"text":"  "}' });
  check('a draft without text is refused with its place', refused.status === 400 && refused.body.issues?.[0]?.at === '/text', JSON.stringify(refused));
  check('an unknown id is 404', (await api('/api/todos/99/toggle', { method: 'POST' })).status === 404);
  check('a method the path does not have is 405', (await api('/api/todos', { method: 'PUT' })).status === 405);
  const document_ = await api('/openapi.json');
  check('the OpenAPI document names the paths', Object.keys(document_.body.paths).join() === '/api/todos,/api/todos/{id}/toggle,/api/todos/{id}', JSON.stringify(Object.keys(document_.body.paths)));

  // the page
  await page.goto(`${base}/web/`);
  await page.waitForSelector('#add', { timeout: 30000 });
  await page.fill('#draft', 'from the page');
  await page.click('#add');
  check('the page adds a todo', await shows(['☐ from the page']), JSON.stringify(await rows()));
  await page.click('#add');
  check('the refusal of the server reaches the page', await page.waitForFunction(() => document.getElementById('problem').textContent.includes('/text'), null, { timeout: 8000 }).then(() => true, () => false));

  // the desktop client
  const { stdout } = await promisify(execFile)('dotnet', ['run', '-c', 'Release', '--project', join(root, 'demos/api-todo/desktop'), '--', base], { env: process.env });
  const listed = JSON.parse(stdout.trim().split('\n').at(-1));
  check('the desktop client adds, toggles and lists', listed.length === 2 && listed[1].text === 'from the desktop' && listed[1].done === true, stdout);

  await page.reload();
  check('the page shows what the desktop did', await shows(['☐ from the page', '☑ from the desktop']), JSON.stringify(await rows()));
  await page.click('#app li:first-child span');
  check('the page toggles', await shows(['☑ from the page', '☑ from the desktop']), JSON.stringify(await rows()));
  await page.click('#app li:first-child button');
  check('the page removes (an answer without a body)', await shows(['☑ from the desktop']), JSON.stringify(await rows()));

  // Chromium logs the 400 that was asked for above; nothing else may be in the console
  const unexpected = errors.filter((e) => !e.includes('status of 400'));
  check('no page errors', unexpected.length === 0 && errors.length === 1, JSON.stringify(errors).slice(0, 300));
} catch (e) {
  check('ran to the end', false, String(e.message).split('\n').slice(0, 3).join(' '));
}

await browser.close();
server.close();
const failed = failures();
console.log(failed ? `\n${failed} check(s) failed` : '\nall e2e checks passed');
process.exit(failed ? 1 : 0);
