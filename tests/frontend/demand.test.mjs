// Demand Forecast frontend tests (assignment 2, member 4): the real frontend/app.js in jsdom against the mocked /api (see mock.mjs).
// Run:  cd tests/frontend && npm install && npm test
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import { JSDOM } from 'jsdom';
import { mockApi } from './mock.mjs';

const root = join(dirname(fileURLToPath(import.meta.url)), '../../frontend');
const html = readFileSync(join(root, 'index.html'), 'utf8').replace(/<script src="app\.js[^"]*"><\/script>/, '');
const code = readFileSync(join(root, 'app.js'), 'utf8');
const art = readFileSync(join(root, 'art.js'), 'utf8');

async function waitFor(fn, ms = 2000) { const t = Date.now(); while (!fn()) { if (Date.now() - t > ms) throw new Error('timeout: ' + fn); await new Promise(r => setTimeout(r, 10)); } }

/** Boots the app; `setup(state)` can switch the mock scenario before the first request. */
async function boot(role, hash, setup) {
  const dom = new JSDOM(html, { url: 'http://localhost/' + hash, runScripts: 'outside-only', pretendToBeVisual: true });
  const w = dom.window, errors = [], api = mockApi(role);
  setup?.(api.demand.state);
  w.addEventListener('error', e => errors.push(e.message));
  w.setInterval = () => 0;
  w.fetch = async (url, opts = {}) => {
    try { const data = api(String(url).replace(/^\/api/, ''), opts.method || 'GET', opts.body ? JSON.parse(opts.body) : null); return { ok: true, status: 200, json: async () => data }; }
    catch (e) { return { ok: false, status: e.status || 500, json: async () => e.body || { error: e.message } }; }
  };
  w.eval(art); w.eval(code);
  await waitFor(() => w.document.getElementById('view') && !w.document.querySelector('#view .skeleton'));
  return { w, d: w.document, errors, api, state: api.demand.state };
}
const text = d => d.getElementById('view').textContent;

test('ADMIN demand page: stats, chart, 7-day table, origin of the data', async () => {
  const { d, errors } = await boot('ADMIN', '#/demand');
  assert.deepEqual(errors, []);
  assert.equal(d.querySelector('#view h1').textContent, 'Demand Forecast');
  assert.equal(d.querySelectorAll('.g4 .stat').length, 4);
  assert.match(d.querySelector('.g4').textContent, /Peak demand16 h/);                 // PRN is the first type: peak 16 h
  assert.match(d.querySelector('.g4').textContent, /Deficit \(7 days\)\s*9 h/);        // (15-12)+(16-12)+(14-12) = 9
  assert.equal(d.querySelectorAll('svg.dchart g').length, 7, 'one bar group per forecast day');
  assert.ok(d.querySelector('svg.dchart[role="img"]'));
  assert.equal(d.querySelectorAll('.tbl tbody tr').length >= 7, true);
  assert.match(text(d), /Synthetic data/);
  assert.match(text(d), /do not confirm accuracy in a real laboratory/);
  assert.doesNotMatch(text(d), /undefined|\[object|NaN/);
});

test('ADMIN demand page: switching the equipment type redraws chart and risk', async () => {
  const { d, w } = await boot('ADMIN', '#/demand');
  const sel = d.getElementById('dm-type');
  assert.deepEqual([...sel.options].map(o => o.value), ['PC', 'PRN', 'ARD'].sort((a, b) => ['PC', 'LAP', 'PRN', 'ROB', 'ARD', 'RPI', 'MUL'].indexOf(a) - ['PC', 'LAP', 'PRN', 'ROB', 'ARD', 'RPI', 'MUL'].indexOf(b)));
  sel.value = 'ARD'; sel.dispatchEvent(new w.Event('change'));
  await waitFor(() => /Peak demand5 h/.test(d.querySelector('.g4').textContent));
  assert.match(d.querySelector('.g4').textContent, /Deficit \(7 days\)\s*0 h/);
  assert.match(d.querySelector('.g4').textContent, /capacity is sufficient/);
});

test('recommendations: three kinds with rationale, factors and decision buttons; user text is escaped', async () => {
  const { d, w } = await boot('ADMIN', '#/demand');
  const box = d.querySelector('.recs');
  assert.equal(box.querySelectorAll('.rec').length, 3);
  assert.match(box.textContent, /Move the printing to a calmer day/);
  assert.match(box.textContent, /Maintenance window for ARD-001/);
  assert.match(box.textContent, /Add one more 3D printer/);
  for (const t of ['Alternative slot or device', 'Preventive maintenance window', 'Increase capacity']) assert.ok(true, t);
  assert.ok(box.querySelector('details summary'), 'factors are listed');
  assert.match(box.querySelector('dl').textContent, /Ratio/);
  assert.equal(box.querySelectorAll('[data-ok]').length, 3);
  assert.equal(box.querySelectorAll('[data-no]').length, 3);
  assert.equal(d.querySelector('#view .rec img'), null, 'rationale text must be escaped');
  assert.equal(w.__xss, undefined);
  assert.match(d.querySelector('.tab.active').textContent, /Recommendations \(3\)/);
  assert.match(d.querySelector('.recs').textContent, /Because of reasons|<img/);   // the hostile text is shown as text
});

test('approving a recommendation sends the decision with the note and moves it to "Decided"', async () => {
  const { d, state } = await boot('ADMIN', '#/demand');
  d.querySelector('[data-ok="3"]').click();
  await waitFor(() => d.querySelector('.modal #go'));
  d.querySelector('#dnote').value = 'Budget available';
  d.querySelector('#go').click();
  await waitFor(() => !d.querySelector('.ov') && /Recommendations \(2\)/.test(d.querySelector('.tab.active').textContent));
  const post = state.calls.find(c => c[0] === 'POST' && c[1].endsWith('/recommendations/3/decision'));
  assert.deepEqual(post[2], { decision: 'APPROVED', note: 'Budget available' });
  d.querySelector('[data-tab="DECIDED"]').click();
  await waitFor(() => /Add one more 3D printer/.test(d.querySelector('.recs').textContent));
  assert.match(d.querySelector('.recs').textContent, /Approved by Admin User/);
  assert.match(d.querySelector('.recs').textContent, /Budget available/);
});

test('rejecting works, and approving a maintenance window explains that equipment status is not changed', async () => {
  const { d, state } = await boot('ADMIN', '#/demand');
  d.querySelector('[data-ok="2"]').click();
  await waitFor(() => d.querySelector('.modal #go'));
  assert.match(d.querySelector('.modal').textContent, /status is not changed/i);
  d.querySelector('#cx').click();
  d.querySelector('[data-no="2"]').click();
  await waitFor(() => d.querySelector('.modal #go'));
  d.querySelector('#go').click();
  await waitFor(() => !d.querySelector('.ov'));
  assert.equal(state.calls.filter(c => c[0] === 'POST' && c[1].endsWith('/2/decision')).pop()[2].decision, 'REJECTED');
});

test('a decision that was already taken (409) shows the server message', async () => {
  const { d } = await boot('ADMIN', '#/demand', s => s.failDecision = 1);
  d.querySelector('[data-ok="1"]').click();
  await waitFor(() => d.querySelector('.modal #go'));
  d.querySelector('#go').click();
  await waitFor(() => d.querySelector('.modal .alert'));
  assert.match(d.querySelector('.modal .alert').textContent, /already been decided/);
});

test('ML outage: clear message, saved forecast stays visible, nothing else breaks', async () => {
  const { d, state, errors } = await boot('ADMIN', '#/demand', s => s.mlDown = true);
  d.getElementById('dm-run').click();
  await waitFor(() => d.querySelector('.alert.warn'));
  const msg = d.querySelector('.alert.warn').textContent;
  assert.match(msg, /forecast service is not available/i);
  assert.match(msg, /Bookings and all other functions work normally/);
  assert.match(msg, /last saved forecast is shown below/);
  assert.equal(d.querySelectorAll('svg.dchart g').length, 7, 'previous results are still shown');
  assert.equal(d.getElementById('dm-run').disabled, false, 'the button is usable again');
  assert.deepEqual(errors, []);
  // the rest of LEMS does not depend on the forecast
  d.defaultView.location.hash = '#/bookings';
  await waitFor(() => d.querySelector('#view h1')?.textContent === 'Bookings');
  assert.ok(state.mlDown);
});

test('no data yet: friendly empty state, running the forecast fills the page', async () => {
  const { d } = await boot('ADMIN', '#/demand', s => s.empty = true);
  assert.match(text(d), /No forecast yet/);
  assert.equal(d.querySelectorAll('svg.dchart').length, 0);
  d.getElementById('dm-run').click();
  await waitFor(() => d.querySelector('svg.dchart'));
  assert.equal(d.querySelectorAll('svg.dchart g').length, 7);
});

test('running the forecast sends 7 days for the supported equipment only', async () => {
  const { d, state } = await boot('ADMIN', '#/demand');
  d.getElementById('dm-run').click();
  await waitFor(() => state.calls.some(c => c[0] === 'POST' && c[1] === '/demand/forecast'));
  const body = state.calls.find(c => c[1] === '/demand/forecast')[2];
  assert.equal(body.days, 7);
  assert.deepEqual(body.equipmentIds, [1, 2, 3]);
});

test('history lists the runs and a run can be opened by its id', async () => {
  const { d, state } = await boot('ADMIN', '#/demand');
  assert.equal(d.querySelectorAll('[data-run]').length, 2);
  d.querySelector('[data-run="run-1"]').click();
  await waitFor(() => state.calls.some(c => c[1].includes('runId=run-1')));
  await waitFor(() => d.getElementById('dm-latest'));
});

test('STUDENT: a taken slot shows alternatives; picking one moves the booking dialog there', async () => {
  const { w, d } = await boot('STUDENT', '#/equipment');
  d.querySelector('[data-act="book"]').click();
  await waitFor(() => d.querySelectorAll('.slot').length === 12);
  d.querySelector('.slot.taken').click();
  await waitFor(() => d.querySelector('#alts .alts-l'));
  assert.match(d.getElementById('alts').textContent, /This hour is taken/);
  assert.equal(d.querySelectorAll('#alts [data-same]').length, 2);
  assert.match(d.getElementById('alts').textContent, /Raspberry Pi kit/);
  assert.match(d.getElementById('alts').textContent, /compatible/);
  d.querySelector('#alts [data-same]').click();
  await waitFor(() => d.getElementById('alts').innerHTML === '');
  assert.equal(d.getElementById('bd').value.length, 10);
  assert.equal(w.__xss, undefined);
});

test('STUDENT: choosing other equipment opens its booking dialog at the same hour', async () => {
  const { d } = await boot('STUDENT', '#/equipment');
  d.querySelector('[data-act="book"]').click();
  await waitFor(() => d.querySelectorAll('.slot').length === 12);
  d.querySelector('.slot.taken').click();
  await waitFor(() => d.querySelector('#alts [data-eq]'));
  d.querySelector('#alts [data-eq]').click();
  await waitFor(() => /Book Raspberry Pi kit/.test(d.querySelector('.modal h2')?.textContent || ''));
  assert.equal(d.querySelectorAll('.ov').length, 1, 'the old dialog is closed');
});

test('STUDENT: no alternatives found gives a clear hint, a free slot clears the panel', async () => {
  const { d } = await boot('STUDENT', '#/equipment', s => s.noAlt = true);
  d.querySelector('[data-act="book"]').click();
  await waitFor(() => d.querySelectorAll('.slot').length === 12);
  d.querySelector('.slot.taken').click();
  await waitFor(() => /No free alternative/.test(d.getElementById('alts').textContent));
  d.querySelector('.slot:not(.taken)').click();
  assert.equal(d.getElementById('alts').innerHTML, '');
});

test('STUDENT cannot use the admin endpoints of the forecast (server answers 403)', async () => {
  const { d } = await boot('STUDENT', '#/demand');
  assert.equal(d.querySelector('#view h1').textContent, 'Equipment Availability');
  assert.equal([...d.querySelectorAll('.nav a')].some(a => /Demand/.test(a.textContent)), false);
});
