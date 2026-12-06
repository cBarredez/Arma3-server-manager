export function buildMetricSessionQuery(filters = {}, cursor = null, limit = 25) {
  const query = new URLSearchParams({ limit: String(limit) });
  if (filters.from) query.set('from', new Date(`${filters.from}T00:00:00`).toISOString());
  if (filters.to) query.set('to', new Date(`${filters.to}T23:59:59.999`).toISOString());
  if (filters.status) query.set('status', filters.status);
  if (filters.query?.trim()) query.set('q', filters.query.trim());
  if (filters.sort === 'oldest') query.set('sort', 'oldest');
  if (cursor) query.set('cursor', cursor);
  return query.toString();
}

export function newestSessions(items, limit = 10) {
  return [...(items || [])]
    .sort((a, b) => new Date(b.startedAt).getTime() - new Date(a.startedAt).getTime())
    .slice(0, limit);
}

export function cpuCores(value) {
  const percent = Number(value);
  return Number.isFinite(percent) ? percent / 100 : null;
}

export function chartSeries(samples = []) {
  return {
    labels: samples.map(sample => sample.sampledAt),
    cpu: samples.map(sample => finiteOrNull(sample.cpuUsagePercent)),
    memory: samples.map(sample => finiteOrNull(sample.memoryPercent)),
    players: samples.map(sample => finiteOrNull(sample.activePlayers)),
    headless: samples.map(sample => finiteOrNull(sample.activeHeadlessClients)),
    fps: samples.map(sample => finiteOrNull(sample.serverFps)),
  };
}

function finiteOrNull(value) {
  if (value === null || value === undefined || value === '') return null;
  const number = Number(value);
  return Number.isFinite(number) ? number : null;
}

/** Hex CPU mask (bit N = core N) for -cpuAffinity; '' when no core is chosen. */
export function maskFromCores(cores = []) {
  if (!cores.length) return '';
  let mask = 0n;
  for (const core of cores) mask |= 1n << BigInt(core);
  return `0x${mask.toString(16)}`;
}

/** Cores set in a hex CPU mask such as 0xf0; [] for an empty or invalid mask. */
export function coresFromMask(mask) {
  if (!/^0x[0-9a-f]{1,16}$/i.test(String(mask || '').trim())) return [];
  let value = BigInt(String(mask).trim());
  const cores = [];
  for (let core = 0; value > 0n; core++, value >>= 1n) if (value & 1n) cores.push(core);
  return cores;
}

/** Dashboard wording for the server FPS card, from GET /api/metrics serverPerformance. */
export function describeServerFps(perf) {
  const state = perf?.state || 'stopped';
  const fps = finiteOrNull(perf?.fps);
  const live = (state === 'ok' || state === 'stale') && fps !== null;
  const round = value => (finiteOrNull(value) === null ? '—' : String(Math.round(value)));
  let detail;
  if (state === 'ok') {
    const parts = [`min ${round(perf.minFps)} (5 min)`];
    if (finiteOrNull(perf.players) !== null) parts.push(`${perf.players} ${perf.players === 1 ? 'player' : 'players'}`);
    detail = parts.join(' · ');
  } else if (state === 'stale') detail = 'No recent report';
  else if (state === 'waiting') detail = 'Waiting for data…';
  else if (state === 'unavailable') detail = 'Unavailable';
  else detail = 'Server stopped';
  return {
    value: live ? round(fps) : '—',
    detail,
    level: !live || state === 'stale' ? '' : fps < 15 ? 'bad' : fps < 30 ? 'warn' : 'good',
    title: perf?.message || (state === 'ok'
      ? `Simulation FPS reported by #monitords every ${perf.intervalSeconds}s. Below 15 the AI and vehicles start to lag.`
      : ''),
  };
}
