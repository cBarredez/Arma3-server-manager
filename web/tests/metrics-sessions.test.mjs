import test from 'node:test';
import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { buildMetricSessionQuery, chartSeries, coresFromMask, cpuCores, describeServerFps, maskFromCores, newestSessions } from '../src/scripts/metrics-sessions.js';

test('dashboard keeps exactly the ten newest sessions', () => {
  const sessions = Array.from({ length: 14 }, (_, index) => ({
    runId: `run-${index}`,
    startedAt: new Date(Date.UTC(2026, 0, index + 1)).toISOString(),
  })).reverse();

  const newest = newestSessions(sessions, 10);

  assert.equal(newest.length, 10);
  assert.equal(newest[0].runId, 'run-13');
  assert.equal(newest.at(-1).runId, 'run-4');
});

test('session explorer query encodes filters and pagination', () => {
  const query = new URLSearchParams(buildMetricSessionQuery({
    from: '2026-07-01',
    to: '2026-07-15',
    status: 'ended',
    query: ' ab c ',
    sort: 'oldest',
  }, '25', 25));

  assert.equal(query.get('limit'), '25');
  assert.equal(query.get('status'), 'ended');
  assert.equal(query.get('q'), 'ab c');
  assert.equal(query.get('sort'), 'oldest');
  assert.equal(query.get('cursor'), '25');
  assert.match(query.get('from'), /^2026-07-01T/);
  assert.ok(Number.isFinite(Date.parse(query.get('to'))));
  assert.ok(Date.parse(query.get('to')) > Date.parse(query.get('from')));
});

test('chart series preserves unavailable population instead of inventing zeros', () => {
  const series = chartSeries([
    { sampledAt: '2026-07-15T12:00:00Z', cpuUsagePercent: 235, memoryPercent: 61, activePlayers: null, activeHeadlessClients: null },
    { sampledAt: '2026-07-15T12:00:05Z', cpuUsagePercent: 250, memoryPercent: 64, activePlayers: 20, activeHeadlessClients: 2 },
  ]);

  assert.deepEqual(series.cpu, [235, 250]);
  assert.deepEqual(series.players, [null, 20]);
  assert.deepEqual(series.headless, [null, 2]);
  assert.equal(cpuCores(235), 2.35);
});

test('dashboard exposes the accessible session explorer and recent-session action', async () => {
  const markup = await readFile(new URL('../src/pages/index.astro', import.meta.url), 'utf8');

  assert.match(markup, /id="btn-open-session-explorer"/);
  assert.match(markup, /id="session-explorer-modal"[^>]*aria-labelledby="session-explorer-title"/);
  assert.match(markup, /data-session-range="90"/);
  assert.match(markup, /id="chart-session-detail"[^>]*aria-label=/);
  assert.match(markup, /Peak Players \/ HC/);
});

test('session chart carries server FPS with gaps where no report arrived', () => {
  const series = chartSeries([
    { sampledAt: '2026-12-06T12:00:00Z', serverFps: 47 },
    { sampledAt: '2026-12-06T12:00:05Z', serverFps: null },
    { sampledAt: '2026-12-06T12:00:10Z' },
  ]);

  assert.deepEqual(series.fps, [47, null, null]);
});

test('CPU masks round-trip between hex and core lists', () => {
  assert.equal(maskFromCores([]), '');
  assert.equal(maskFromCores([0]), '0x1');
  assert.equal(maskFromCores([4, 5, 6, 7]), '0xf0');
  assert.equal(maskFromCores([63]), '0x8000000000000000');
  assert.deepEqual(coresFromMask('0xF0'), [4, 5, 6, 7]);
  assert.deepEqual(coresFromMask(' 0x1 '), [0]);
  assert.deepEqual(coresFromMask(''), []);
  assert.deepEqual(coresFromMask('255'), []);
  assert.deepEqual(coresFromMask('0xzz'), []);
});

test('server FPS card colours the value and explains missing data', () => {
  const ok = describeServerFps({ state: 'ok', fps: 47.4, minFps: 31, players: 1, intervalSeconds: 10 });
  assert.equal(ok.value, '47');
  assert.equal(ok.detail, 'min 31 (5 min) · 1 player');
  assert.equal(ok.level, 'good');
  assert.match(ok.title, /every 10s/);

  assert.equal(describeServerFps({ state: 'ok', fps: 22, minFps: 18 }).level, 'warn');
  assert.equal(describeServerFps({ state: 'ok', fps: 9, minFps: 4 }).level, 'bad');

  const stale = describeServerFps({ state: 'stale', fps: 40, message: 'No report for 45s.' });
  assert.equal(stale.value, '40');
  assert.equal(stale.level, '');
  assert.equal(stale.title, 'No report for 45s.');

  const unavailable = describeServerFps({ state: 'unavailable', fps: null, message: 'Server FPS needs BattlEye' });
  assert.equal(unavailable.value, '—');
  assert.equal(unavailable.detail, 'Unavailable');
  assert.equal(unavailable.title, 'Server FPS needs BattlEye');

  assert.equal(describeServerFps(undefined).detail, 'Server stopped');
});

test('dashboard and startup form expose the FPS card and performance settings', async () => {
  const markup = await readFile(new URL('../src/pages/index.astro', import.meta.url), 'utf8');
  for (const id of ['m-fps-card', 'm-fps', 'm-fps-detail', 'session-stat-fps', 'startup-idle-fps', 'startup-cpu-cores', 'startup-main-core']) {
    assert.match(markup, new RegExp(`id="${id}"`));
  }
});
