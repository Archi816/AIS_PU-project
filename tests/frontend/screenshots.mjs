// Takes the screenshots used in docs/demand-frontend.md. Needs Playwright (not a dependency of the tests): npm i -D playwright
// Run:  node screenshots.mjs [outDir]   (with a global Playwright: NODE_PATH=$(npm root -g) node screenshots.mjs)    (the UI is served by a tiny static server, /api comes from mock.mjs)
import { createServer } from 'node:http';
import { readFileSync, mkdirSync, existsSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join, extname } from 'node:path';
import { createRequire } from 'node:module';
import { mockApi, EVIL } from './mock.mjs';
const { chromium } = createRequire(import.meta.url)('playwright');

const root = join(dirname(fileURLToPath(import.meta.url)), '../../frontend');
const out = process.argv[2] || join(dirname(fileURLToPath(import.meta.url)), '../../docs/assets');
mkdirSync(out, { recursive: true });
const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' };
const server = createServer((req, res) => {
  const f = join(root, req.url.split('?')[0] === '/' ? 'index.html' : req.url.split('?')[0]);
  if (!existsSync(f)) { res.writeHead(404).end(); return; }
  res.writeHead(200, { 'content-type': types[extname(f)] || 'application/octet-stream' }).end(readFileSync(f));
}).listen(0);
const base = `http://localhost:${server.address().port}`;

const browser = await chromium.launch();
async function open(role, hash, setup, viewport = { width: 1440, height: 900 }) {
  const ctx = await browser.newContext({ viewport, deviceScaleFactor: 2 });
  const page = await ctx.newPage(), api = mockApi(role); setup?.(api.demand.state);
  await page.route('**/api/**', route => {
    const u = new URL(route.request().url()); const body = route.request().postData();
    try {
      // the mock holds hostile test strings (XSS checks); the documentation screenshots show normal text instead
      const bad = JSON.stringify(EVIL).slice(1, -1);
      const clean = JSON.stringify(api(u.pathname.replace(/^\/api/, '') + u.search, route.request().method(), body ? JSON.parse(body) : null))
        .split(`"rationale":"${bad}"`).join('"rationale":"Demand is above capacity on several days. A calmer day with free slots exists."').split(bad).join('Arduino development kit');
      route.fulfill({ contentType: 'application/json', body: clean });
    }
    catch (e) { route.fulfill({ status: e.status || 500, json: e.body || { error: e.message } }); }
  });
  await page.goto(base + '/' + hash); await page.waitForSelector('#view h1'); await page.waitForTimeout(300);
  return page;
}

let p = await open('ADMIN', '#/demand');
await p.screenshot({ path: join(out, 'demand_forecast.png'), fullPage: true });
await p.click('[data-ok="3"]'); await p.waitForSelector('.modal #go'); await p.fill('#dnote', 'Budget is available, order one more printer.');
await p.screenshot({ path: join(out, 'demand_decision.png') });
await p.close();

p = await open('ADMIN', '#/demand', s => s.mlDown = true);
await p.click('#dm-run'); await p.waitForSelector('.alert.warn');
await p.screenshot({ path: join(out, 'demand_ml_down.png'), fullPage: true });
await p.close();

p = await open('STUDENT', '#/equipment');
await p.click('[data-act="book"]'); await p.waitForSelector('.slot'); await p.click('.slot.taken'); await p.waitForSelector('#alts .alts-l');
await p.screenshot({ path: join(out, 'demand_student_alternatives.png') });
await p.close();

p = await open('ADMIN', '#/demand', undefined, { width: 390, height: 844 });
await p.screenshot({ path: join(out, 'demand_mobile.png'), fullPage: true });
await browser.close(); server.close();
console.log('screenshots in', out);
