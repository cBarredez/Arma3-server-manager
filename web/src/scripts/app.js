/* ═══════════════════════════════════════════════════════════════════════════
   Arma 3 Server Manager — Frontend SPA
   ═══════════════════════════════════════════════════════════════════════════ */
import {
  CircularLogBuffer,
  LOG_BUFFER_LIMIT,
  LOG_ROW_HEIGHT,
  LogConnectionGate,
  advanceLogCursor,
  countMissingLogEntries,
  headlessClientLabel,
  headlessClientSummary,
  isNearLogBottom,
  shouldStreamLogs,
  virtualLogRange,
} from './log-viewer.js';
import { buildPlayerQuery, connectionIdentity, friendlyReason, trackingFieldValue } from './player-activity.js';
import { lifecycleNotice, lifecyclePresentation, normalizeServerStatus } from './server-lifecycle.js';
import { buildMetricSessionQuery, chartSeries, coresFromMask, cpuCores, describeServerFps, maskFromCores, newestSessions } from './metrics-sessions.js';

'use strict';

const API_BASE = (window.ARMA3_API_BASE || '').replace(/\/$/, '');
const REST_ONLY = !!window.ARMA3_REST_ONLY;
const apiUrl = (url) => `${API_BASE}${url}`;

// ─── API helpers ──────────────────────────────────────────────────────────────
async function api(method, url, body) {
  const opts = {
    method,
    headers: { 'Content-Type': 'application/json' },
    credentials: API_BASE ? 'include' : 'same-origin',
  };
  if (body !== undefined) opts.body = JSON.stringify(body);
  const res = await fetch(apiUrl(url), opts);
  const data = await res.json().catch(() => ({}));
  if (!res.ok) {
    const err = new Error(data.error || `HTTP ${res.status}`);
    err.status = res.status;
    err.code = data.code;
    err.data = data;
    throw err;
  }
  return data;
}

const GET    = (u)       => api('GET',    u);
const POST   = (u, b)    => api('POST',   u, b);
const PUT    = (u, b)    => api('PUT',    u, b);
const DELETE = (u)       => api('DELETE', u);

// ─── Toast notifications ──────────────────────────────────────────────────────
function toast(msg, type = 'success') {
  const container = document.getElementById('toast-container');
  const id = `t${Date.now()}`;
  const icon = type === 'success' ? 'circle-check' : type === 'warning' ? 'triangle-exclamation' : 'circle-xmark';
  const color = type === 'success' ? 'var(--accent)' : type === 'warning' ? 'var(--warning)' : 'var(--danger)';
  container.insertAdjacentHTML('beforeend', `
    <div id="${id}" class="toast align-items-center border-0 mb-2" role="alert" aria-live="assertive" data-bs-autohide="true" data-bs-delay="3500">
      <div class="d-flex toast-header">
        <i class="fa fa-${icon} me-2" style="color:${color}"></i>
        <strong class="me-auto" style="font-size:.85rem">${msg}</strong>
        <button type="button" class="btn-close btn-close-white ms-2" data-bs-dismiss="toast"></button>
      </div>
    </div>`);
  const el = document.getElementById(id);
  const t  = new bootstrap.Toast(el);
  t.show();
  el.addEventListener('hidden.bs.toast', () => el.remove());
}

// ─── Byte formatter ───────────────────────────────────────────────────────────
function fmtBytes(b) {
  b = Number(b) || 0;
  if (b >= 1e9) return (b / 1e9).toFixed(1) + ' GB';
  if (b >= 1e6) return (b / 1e6).toFixed(1) + ' MB';
  if (b >= 1e3) return (b / 1e3).toFixed(1) + ' KB';
  return b + ' B';
}

function fmtPercent(value) {
  if (value === null || value === undefined || value === '') return '—';
  const n = Number(value);
  if (!Number.isFinite(n)) return '—';
  return n > 0 && n < 10 ? n.toFixed(1) + '%' : Math.round(n) + '%';
}

function fmtDate(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  if (isNaN(d.getTime())) return '—';
  return d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: '2-digit' }) +
    ' ' + d.toLocaleTimeString(undefined, { hour: '2-digit', minute: '2-digit' });
}

function metricNumber(value) {
  if (value === null || value === undefined || value === '') return null;
  const n = Number(value);
  return Number.isFinite(n) ? n : null;
}

function setText(id, value) {
  const el = document.getElementById(id);
  if (el) el.textContent = value;
}

async function copyText(text) {
  if (!text) throw new Error('Nothing to copy');
  if (navigator.clipboard?.writeText && window.isSecureContext) {
    try {
      await navigator.clipboard.writeText(text);
      return;
    } catch { /* Fall back while the click event still owns focus. */ }
  }

  const input = document.createElement('textarea');
  input.value = text;
  input.setAttribute('readonly', '');
  input.style.position = 'fixed';
  input.style.left = '-9999px';
  input.style.opacity = '0';
  document.body.appendChild(input);
  input.focus();
  input.select();
  input.setSelectionRange(0, input.value.length);
  const copied = document.execCommand('copy');
  input.remove();
  if (!copied) throw new Error('Clipboard permission denied');
}

function renderUsageMetric(valueId, detailId, metric) {
  if (!metric) return;
  setText(valueId, fmtPercent(metric.percent));
  if (Number(metric.total) > 0) {
    setText(detailId, `${fmtBytes(metric.used)} / ${fmtBytes(metric.total)}`);
  }
}

// ─── State ────────────────────────────────────────────────────────────────────
const state = {
  view        : 'dashboard',
  serverRunning: false,
  serverStatus : normalizeServerStatus(),
  currentConfig: 'server.cfg',
  currentFilePath: null,
  fileItems   : [],
  fileSortKey : 'name',
  fileSortDir : 'asc',
  socket      : null,
  cpuHistory  : [],
  memHistory  : [],
  chart       : null,
  steamCmdModal: null,
  factoryResetModal: null,
  restartAppModal: null,
  sessionExplorerModal: null,
  sessionDetailChart: null,
  presetMods  : [],
};

const MAX_HISTORY = 30;
const VIEWS = ['dashboard', 'mods', 'files', 'config', 'logs', 'rcon', 'settings'];

// ════════════════════════════════════════════════════════════════════════════════
// BOOTSTRAP — Auth check on load
// ════════════════════════════════════════════════════════════════════════════════
document.addEventListener('DOMContentLoaded', async () => {
  document.addEventListener('click', async e => {
    const btn = e.target.closest('.btn-reset-steamcmd');
    if (!btn) return;
    e.preventDefault();
    await resetSteamCmd(btn);
  });

  document.addEventListener('click', async e => {
    const btn = e.target.closest('#btn-download-cdlcs');
    if (!btn) return;
    e.preventDefault();
    await downloadCreatorDlcs(btn);
  });

  window.addEventListener('hashchange', () => {
    const route = routeFromHash();
    if (!VIEWS.includes(route.view)) return;
    if (state.view !== route.view) loadView(route.view, false, route.filePath || null);
    else if (route.view === 'files') loadFiles(route.filePath || null, false);
  });

  document.querySelectorAll('a[href="/auth/steam"]').forEach(a => {
    a.href = apiUrl('/auth/steam');
  });

  // Steam results come back as URL params: steam_error (signing in), steam_link_error / steam_linked (linking
  // Steam to a session that is already signed in with the password).
  const urlParams = new URLSearchParams(window.location.search);
  const steamMessages = {
    cancelled   : 'Steam sign-in was cancelled.',
    invalid     : 'Steam couldn\'t confirm your identity. Try again.',
    unauthorized: 'This Steam account isn\'t allowed to manage this panel.',
    no_id       : 'Steam didn\'t return a valid Steam ID. Try again.',
    expired     : 'The Steam sign-in expired or was already used. Start it again.',
    disabled    : 'Signing in with Steam is turned off on this server. Use your username and password.',
    server_error: 'Couldn\'t reach Steam to confirm the sign-in. Try again in a moment.',
  };
  const steamError = urlParams.get('steam_error');
  const steamLinkError = urlParams.get('steam_link_error');
  const steamLinked = urlParams.has('steam_linked');
  if (steamError || steamLinkError || steamLinked) history.replaceState({}, '', '/' + location.hash);

  const { authenticated } = await GET('/api/auth/check').catch(() => ({ authenticated: false }));
  if (authenticated) {
    showApp();
    if (steamLinked) toast('Steam account linked to this session');
    const problem = steamLinkError || steamError;
    if (problem) toast(`Steam link failed. ${steamMessages[problem] || ''}`.trim(), 'error');
  } else {
    if (steamError || steamLinkError) {
      const el = document.getElementById('login-error');
      el.textContent = steamMessages[steamError || steamLinkError] || 'Steam sign-in failed.';
      el.classList.remove('d-none');
    }
    document.getElementById('login-screen').classList.remove('d-none');
  }

  // Login form
  document.getElementById('login-form').addEventListener('submit', async e => {
    e.preventDefault();
    const username = document.getElementById('login-user').value;
    const password = document.getElementById('login-pass').value;
    try {
      await POST('/api/auth/login', { username, password });
      document.getElementById('login-screen').classList.add('d-none');
      showApp();
    } catch (err) {
      const el = document.getElementById('login-error');
      el.textContent = err.message;
      el.classList.remove('d-none');
    }
  });
});

// ════════════════════════════════════════════════════════════════════════════════
// SHOW APP
// ════════════════════════════════════════════════════════════════════════════════
function showApp() {
  document.getElementById('login-screen').classList.add('d-none');
  document.getElementById('app').classList.remove('d-none');
  initSocket();
  initNav();
  initServerControls();
  initRconControls();
  startHeadlessStatusPolling();
  refreshModJobs(); // shows downloads already running after a page reload
  const route = routeFromHash();
  const requestedView = route.view || localStorage.getItem('a3mgr.view') || 'dashboard';
  loadView(VIEWS.includes(requestedView) ? requestedView : 'dashboard', false, route.filePath || null);
}

// ─── Navigation ──────────────────────────────────────────────────────────────
function initNav() {
  if (initNav.bound) return;
  initNav.bound = true;

  document.querySelectorAll('[data-view]').forEach(link => {
    link.addEventListener('click', e => {
      e.preventDefault();
      loadView(link.dataset.view);
    });
  });

  document.getElementById('sidebar-toggle').addEventListener('click', () => {
    document.getElementById('sidebar').classList.toggle('collapsed');
  });

  document.getElementById('btn-logout').addEventListener('click', async () => {
    stopLogStream();
    await POST('/api/auth/logout').catch(() => {});
    location.reload();
  });

  window.addEventListener('offline', () => {
    if (state.view === 'logs') setLogStreamStatus('Offline', 'danger');
  });
  window.addEventListener('online', () => {
    if (state.view === 'logs') restartLogStream(document.getElementById('log-output'));
  });
  document.addEventListener('visibilitychange', () => {
    if (state.view !== 'logs' || activeLogPanel !== 'live') return;
    if (document.hidden) stopLogStream('Paused', 'secondary');
    else activateLiveConsole();
  });

}

function loadView(name, pushState = true, filePath = null) {
  if (!VIEWS.includes(name)) name = 'dashboard';
  document.querySelectorAll('.view').forEach(v => v.classList.add('d-none'));
  document.querySelectorAll('[data-view]').forEach(l => l.classList.remove('active'));

  // Close log stream when leaving the logs tab
  if (state.view === 'logs' && name !== 'logs') {
    stopLogStream();
    stopPlayerActivityPolling();
    cancelPlayerHistoryRequests();
  }

  document.getElementById(`view-${name}`).classList.remove('d-none');
  document.querySelector(`[data-view="${name}"]`)?.classList.add('active');
  document.getElementById('page-title').textContent =
    name.charAt(0).toUpperCase() + name.slice(1).replace('-', ' ');
  state.view = name;
  localStorage.setItem('a3mgr.view', name);
  if (pushState && location.hash !== `#${name}`) history.pushState({ view: name }, '', `#${name}`);

  switch (name) {
    case 'dashboard': initDashboard();  break;
    case 'mods':      loadMods();       break;
    case 'files':     loadFiles(filePath);  break;
    case 'config':    loadConfig('server.cfg'); break;
    case 'logs':      loadLogs();       break;
    case 'rcon':      loadRconPlayers(); break;
    case 'settings':  loadSettings();   break;
  }
}

// ════════════════════════════════════════════════════════════════════════════════
// SOCKET.IO
// ════════════════════════════════════════════════════════════════════════════════
function initSocket() {
  const pollStatus = () => GET('/api/server/status').then(d => {
    updateServerStatus(d);
    // The pre-start update check downloads Workshop mods; follow it even when started from the dashboard.
    if (d.stage === 'updating_mods' && !modJobs.active && !modJobs.timer && !modJobs.inFlight) refreshModJobs();
  }).catch(() => {});
  pollStatus();
  setInterval(pollStatus, 2000);

  if (REST_ONLY || typeof io !== 'function') {
    const pollDashboard = () => {
      if (state.view === 'dashboard') {
        GET('/api/metrics').then(d => {
          renderMetrics(d);
          pushHistory(metricNumber(d.cpu?.usagePercent ?? d.cpu?.load), metricNumber(d.memory?.percent));
        }).catch(() => {});
      }
    };
    pollDashboard();
    setInterval(pollDashboard, 2000);
    return;
  }

  state.socket = io({ transports: ['websocket'] });

  state.socket.on('server:status',  d => updateServerStatus(d));
  state.socket.on('server:started', d => {
    updateServerStatus({ ...state.serverStatus, phase: 'running', running: true, pid: d.pid });
    const pid = document.getElementById('dash-pid-text');
    if (pid) pid.textContent = `· PID ${d.pid}`;
    const info = document.getElementById('info-pid');
    if (info) info.textContent = d.pid;
    setActionBar(false);
    toast('Server started (PID ' + d.pid + ')');
  });
  state.socket.on('server:stopped', d => {
    updateServerStatus({ phase: 'stopped', running: false });
    const pid = document.getElementById('dash-pid-text');
    if (pid) pid.textContent = '';
    setActionBar(false);
    toast('Server stopped', d.code === 0 ? 'success' : 'error');
  });
  state.socket.on('server:error', d => {
    updateServerStatus({ phase: 'faulted', running: false, lastError: d.message });
    setActionBar(false);
    toast(d.message, 'error');
  });

  state.socket.on('server:log', entry => {
    if (state.view === 'logs' && !logConnections.hasSource) appendLog(entry);
  });

  state.socket.on('metrics:tick', d => {
    updateMetricCards(d);
    pushHistory(d.cpu, d.mem);
  });

  state.socket.on('mod:installing', d => {
    document.getElementById('install-progress').classList.remove('d-none');
    document.getElementById('install-log').textContent = `Installing ${d.name || d.workshopId}...\n`;
  });
  state.socket.on('mod:log', d => {
    const el = document.getElementById('install-log');
    if (el) el.textContent += d.data;
  });
  state.socket.on('mod:installed', d => {
    toast(`Mod installed: ${d.name}`);
    loadMods();
    document.getElementById('install-progress').classList.add('d-none');
  });
  state.socket.on('mod:error', d => toast(`Mod error: ${d.error}`, 'error'));

  state.socket.on('steamcmd:state', d => updateSteamCmdState(d));
  state.socket.on('steamcmd:log', entry => appendSteamCmdLog(entry));
  state.socket.on('steamcmd:done', d => {
    updateSteamCmdState(d);
    toast(d.exitCode === 0 ? 'SteamCMD session ready' : 'SteamCMD login failed', d.exitCode === 0 ? 'success' : 'error');
    if (state.view === 'mods') loadMods();
  });

  state.socket.on('install:log',  d => { if (state.view === 'dashboard') { /* could show in install log panel */ } });
  state.socket.on('install:done', d => toast(d.code === 0 ? 'Server installed/updated!' : 'Install failed (check logs)', d.code === 0 ? 'success' : 'error'));
  state.socket.on('update:done',  d => toast(d.code === 0 ? 'Server updated!' : 'Update failed', d.code === 0 ? 'success' : 'error'));
}

// ─── Server status helpers ────────────────────────────────────────────────────
function updateServerStatus(value) {
  const status = normalizeServerStatus(value);
  const presentation = lifecyclePresentation(status);
  state.serverStatus = status;
  state.serverRunning = status.running;
  window.dispatchEvent(new CustomEvent('arma3:status', { detail: status }));

  // ── Topbar badge ──────────────────────────────────────────────────────────
  const topDot  = document.querySelector('#server-status-badge .status-dot');
  const topText = document.getElementById('status-text');
  if (topDot)  topDot.className    = 'status-dot ' + presentation.tone;
  if (topText) topText.textContent = presentation.label;

  // Topbar mini-buttons
  const topStart   = document.getElementById('btn-start');
  const topStop    = document.getElementById('btn-stop');
  const topRestart = document.getElementById('btn-restart');
  if (topStart)   topStart.disabled   = !presentation.canStart;
  if (topStop)    topStop.disabled    = !presentation.canStop;
  if (topRestart) topRestart.disabled = !presentation.canRestart;

  // ── Dashboard control card ────────────────────────────────────────────────
  const ring    = document.getElementById('dash-status-ring');
  const dashDot = document.getElementById('dash-status-dot');
  const dashTxt = document.getElementById('dash-status-text');
  const dashPid = document.getElementById('dash-pid-text');
  const dStart  = document.getElementById('dash-btn-start');
  const dStop   = document.getElementById('dash-btn-stop');
  const dRestart= document.getElementById('dash-btn-restart');

  if (ring) {
    ring.className = 'status-ring ' + presentation.tone;
  }
  if (dashDot)  dashDot.className    = 'status-dot ' + presentation.tone;
  if (dashTxt)  dashTxt.textContent  = presentation.label;
  if (dashTxt)  dashTxt.style.color  = status.busy || status.phase === 'blocked' ? 'var(--warning)' : status.running ? 'var(--accent)' : 'var(--text-muted)';

  if (dStart)   dStart.disabled   = !presentation.canStart;
  if (dStop)    dStop.disabled    = !presentation.canStop;
  if (dRestart) dRestart.disabled = !presentation.canRestart;

  // ── Info panel badge ──────────────────────────────────────────────────────
  const badge = document.getElementById('info-status');
  if (badge) {
    badge.textContent = presentation.label;
    badge.className   = 'badge ' + (status.running ? 'bg-success' : status.busy || status.phase === 'blocked' ? 'bg-warning text-dark' : 'bg-danger');
  }

  if (dashPid) dashPid.textContent = status.pid ? `· PID ${status.pid}` : '';
  const infoPid = document.getElementById('info-pid');
  if (infoPid) infoPid.textContent = status.pid || '—';
  if (status.busy || status.phase === 'blocked' || status.phase === 'faulted') setActionBar(true, lifecycleNotice(status));
  else setActionBar(false);
}

// ─── Action bar helper ────────────────────────────────────────────────────────
function setActionBar(visible, msg = 'Processing…') {
  const bar = document.getElementById('dash-action-bar');
  const txt = document.getElementById('dash-action-msg');
  if (!bar) return;
  if (visible) {
    bar.classList.remove('d-none');
    if (txt) txt.textContent = msg;
  } else {
    bar.classList.add('d-none');
  }
}

// ─── Server control buttons ───────────────────────────────────────────────────
function initServerControls() {
  // Shared handler used by both topbar and dashboard buttons
  async function doStart() {
    setActionBar(true, 'Starting server…');
    try {
      const response = await POST('/api/server/start');
      updateServerStatus(response.status || { phase: 'preparing' });
    } catch (e) {
      if (e.data?.status) updateServerStatus(e.data.status);
      else setActionBar(false);
      toast(e.message, 'error');
    }
  }
  async function doStop() {
    setActionBar(true, 'Stopping server…');
    try {
      const response = await POST('/api/server/stop');
      updateServerStatus(response.status || { phase: 'stopped' });
    } catch (e) {
      if (e.data?.status) updateServerStatus(e.data.status);
      else setActionBar(false);
      toast(e.message, 'error');
    }
  }
  async function doRestart() {
    setActionBar(true, 'Restarting server…');
    try {
      const response = await POST('/api/server/restart');
      updateServerStatus(response.status || { phase: 'preparing' });
    } catch (e) {
      if (e.data?.status) updateServerStatus(e.data.status);
      else setActionBar(false);
      toast(e.message, 'error');
    }
  }

  // Topbar mini-buttons
  document.getElementById('btn-start').addEventListener('click',   doStart);
  document.getElementById('btn-stop').addEventListener('click',    doStop);
  document.getElementById('btn-restart').addEventListener('click', doRestart);

  // Dashboard big buttons (added lazily on initDashboard, but also listen here
  // in case dashboard is the first view)
  document.addEventListener('click', e => {
    if (e.target.closest('#dash-btn-start'))   doStart();
    if (e.target.closest('#dash-btn-stop'))    doStop();
    if (e.target.closest('#dash-btn-restart')) doRestart();
  });

  // Get initial status
  GET('/api/server/status').then(d => {
    updateServerStatus(d);
    const infoPort = document.getElementById('info-port');
    const joinAddress = document.getElementById('info-join-address');
    if (infoPort) infoPort.textContent = d.port || '—';
    if (joinAddress) joinAddress.textContent = getJoinAddress(d);
  }).catch(() => {});
}

// ════════════════════════════════════════════════════════════════════════════════
// RCON CONSOLE
// ════════════════════════════════════════════════════════════════════════════════
function initRconControls() {
  if (initRconControls.bound) return;
  initRconControls.bound = true;

  function rconLog(line) {
    const out = document.getElementById('rcon-output');
    out.textContent += `${line}\n`;
    out.scrollTop = out.scrollHeight;
  }

  async function sendCommand() {
    const input = document.getElementById('rcon-command-input');
    const command = input.value.trim();
    if (!command) return;
    rconLog(`> ${command}`);
    input.value = '';
    try {
      const { response } = await POST('/api/server/rcon/command', { command });
      if (response) rconLog(response);
    } catch (e) { toast(e.message, 'error'); }
  }

  document.getElementById('btn-rcon-send').addEventListener('click', sendCommand);
  document.getElementById('rcon-command-input').addEventListener('keydown', e => {
    if (e.key === 'Enter') sendCommand();
  });
  document.getElementById('btn-rcon-refresh-players').addEventListener('click', loadRconPlayers);

  document.getElementById('rcon-players-table').addEventListener('click', async e => {
    const row = e.target.closest('tr[data-id]');
    if (!row) return;
    const playerId = Number(row.dataset.id);
    if (e.target.closest('.btn-rcon-kick')) {
      try { await POST('/api/server/rcon/kick', { playerId }); toast(`Kicked player ${playerId}`); loadRconPlayers(); }
      catch (err) { toast(err.message, 'error'); }
    }
    if (e.target.closest('.btn-rcon-ban')) {
      try { await POST('/api/server/rcon/ban', { playerId, minutes: 60 }); toast(`Banned player ${playerId} for 60 minutes`); loadRconPlayers(); }
      catch (err) { toast(err.message, 'error'); }
    }
  });
}

async function loadRconPlayers() {
  const tbody = document.querySelector('#rcon-players-table tbody');
  try {
    const players = await GET('/api/server/rcon/players');
    tbody.innerHTML = players.map(p => `
      <tr data-id="${p.id}">
        <td>${p.id}</td>
        <td>${p.name}${p.lobby ? ' <span class="badge bg-secondary">Lobby</span>' : ''}</td>
        <td>${p.ip}</td>
        <td>${p.ping}</td>
        <td class="text-truncate" style="max-width:180px">${p.guid}</td>
        <td class="text-end">
          <button class="btn btn-sm btn-outline-warning btn-rcon-kick" title="Kick"><i class="fa fa-user-slash"></i></button>
          <button class="btn btn-sm btn-outline-danger btn-rcon-ban" title="Ban 60 min"><i class="fa fa-gavel"></i></button>
        </td>
      </tr>`).join('') || '<tr><td colspan="6" class="text-center text-muted">No players connected</td></tr>';
  } catch (e) {
    tbody.innerHTML = `<tr><td colspan="6" class="text-center text-muted">${e.message}</td></tr>`;
  }
}

// ════════════════════════════════════════════════════════════════════════════════
// DASHBOARD
// ════════════════════════════════════════════════════════════════════════════════
function initDashboard() {
  // Fetch initial metrics
  GET('/api/metrics').then(renderMetrics).catch(() => {});

  document.getElementById('btn-copy-join-address').onclick = async () => {
    const address = document.getElementById('info-join-address').textContent.trim();
    if (!address || address === '—') return;
    try {
      await copyText(address);
      toast('Join address copied');
    } catch {
      toast('Could not copy join address', 'warning');
    }
  };

  // Active mods count
  GET('/api/mods').then(mods => {
    const active = mods.filter(m => m.active).length;
    document.getElementById('info-mods').textContent = `${active} active`;
  }).catch(() => {});

  initChart();
  loadSessions();
  document.getElementById('btn-refresh-sessions').onclick = () => loadSessions();
  initSessionExplorer();
  document.getElementById('btn-open-session-explorer').onclick = () => openSessionExplorer();

  document.getElementById('btn-install-server').onclick = async event => {
    const button = event.currentTarget;
    if (button.disabled) return;
    const original = button.innerHTML;
    button.disabled = true;
    button.innerHTML = '<i class="fa fa-spinner fa-spin me-1"></i>Starting...';
    try {
      await POST('/api/server/install');
      loadView('logs');
      toast('Server installation started…', 'success');
    } catch (e) { handleSteamLoginRequired(e); }
    finally {
      button.disabled = false;
      button.innerHTML = original;
    }
  };
}

async function loadSessions() {
  const body = document.getElementById('sessions-table-body');
  if (!body) return;
  try {
    const page = await GET('/api/sessions?limit=10');
    const sessions = newestSessions(page.items, 10);
    if (!sessions.length) {
      body.innerHTML = '<tr><td colspan="7" class="text-muted py-3">No sessions recorded yet.</td></tr>';
      return;
    }
    body.innerHTML = sessions.map(session => {
      const started = new Date(session.startedAt);
      const endMs = session.endedAt ? new Date(session.endedAt).getTime() : Date.now();
      const duration = formatDuration(endMs - started.getTime());
      const cpu = `${fmtPercent(session.avgCpuUsagePercent)} / ${fmtPercent(session.peakCpuUsagePercent)}`;
      const cores = `${fmtCores(session.avgCpuCoresUsed)} / ${fmtCores(session.peakCpuCoresUsed)}`;
      const ram = `${fmtPercent(session.avgMemoryPercent)} / ${fmtPercent(session.peakMemoryPercent)}`;
      const ongoing = session.endedAt ? '' : ' <span class="badge bg-success ms-1">Live</span>';
      const population = `${fmtCount(session.peakActivePlayers)} <span>/</span> ${fmtCount(session.peakActiveHeadlessClients)}`;
      return `
        <tr data-explore-session="${escAttr(session.runId)}" tabindex="0" role="button" aria-label="Inspect session ${escAttr(session.runId)}">
          <td>${started.toLocaleString()}${ongoing}</td>
          <td>${duration}</td>
          <td class="metric-pair cpu-pair">${cpu}</td>
          <td class="metric-pair">${cores}</td>
          <td class="metric-pair ram-pair">${ram}</td>
          <td class="population-pair"><i class="fa fa-user-group"></i>${population}<i class="fa fa-robot"></i></td>
          <td class="text-end">
            <button class="btn btn-sm btn-outline-primary me-1" data-open-metric-session="${escAttr(session.runId)}" title="Inspect telemetry">
              <i class="fa fa-chart-line"></i>
            </button>
            <button class="btn btn-sm btn-outline-secondary" data-download-session="${escAttr(session.runId)}" title="Download CSV">
              <i class="fa fa-download"></i>
            </button>
          </td>
        </tr>`;
    }).join('');
    body.querySelectorAll('[data-download-session]').forEach(btn => {
      btn.onclick = event => { event.stopPropagation(); downloadSessionCsv(btn.dataset.downloadSession); };
    });
    body.querySelectorAll('[data-open-metric-session]').forEach(btn => {
      btn.onclick = event => { event.stopPropagation(); openSessionExplorer(btn.dataset.openMetricSession); };
    });
    body.querySelectorAll('[data-explore-session]').forEach(row => {
      row.onclick = () => openSessionExplorer(row.dataset.exploreSession);
      row.onkeydown = event => {
        if (event.key !== 'Enter' && event.key !== ' ') return;
        event.preventDefault();
        openSessionExplorer(row.dataset.exploreSession);
      };
    });
  } catch {
    body.innerHTML = '<tr><td colspan="7" class="text-danger py-3">Failed to load sessions.</td></tr>';
  }
}

let metricExplorerInitialized = false;
let metricSessions = [];
let metricSessionsCursor = null;
let selectedMetricRunId = null;
let metricSessionListAbort = null;
let metricSessionDetailAbort = null;

function initSessionExplorer() {
  if (metricExplorerInitialized) return;
  metricExplorerInitialized = true;
  state.sessionExplorerModal = new bootstrap.Modal(document.getElementById('session-explorer-modal'));
  setMetricSessionRange(90);

  document.querySelectorAll('[data-session-range]').forEach(button => {
    button.onclick = () => {
      setMetricSessionRange(Number(button.dataset.sessionRange));
      selectedMetricRunId = null;
      loadMetricSessions(false);
    };
  });
  document.getElementById('session-explorer-filters').onsubmit = event => {
    event.preventDefault();
    document.querySelectorAll('[data-session-range]').forEach(button => button.classList.remove('active'));
    selectedMetricRunId = null;
    loadMetricSessions(false);
  };
  document.getElementById('session-filter-reset').onclick = () => {
    document.getElementById('session-filter-status').value = '';
    document.getElementById('session-filter-query').value = '';
    document.getElementById('session-filter-sort').value = 'newest';
    setMetricSessionRange(90);
    selectedMetricRunId = null;
    loadMetricSessions(false);
  };
  document.getElementById('btn-load-more-metric-sessions').onclick = () => loadMetricSessions(true);
  document.getElementById('btn-session-detail-csv').onclick = () => selectedMetricRunId && downloadSessionCsv(selectedMetricRunId);
  document.getElementById('btn-session-player-activity').onclick = () => {
    if (!selectedMetricRunId) return;
    const runId = selectedMetricRunId;
    state.sessionExplorerModal.hide();
    pendingLogSession = runId;
    loadView('logs');
    selectLogPanel('players');
  };
  document.getElementById('session-explorer-modal').addEventListener('hidden.bs.modal', () => {
    metricSessionListAbort?.abort();
    metricSessionDetailAbort?.abort();
  });
}

function openSessionExplorer(runId = null) {
  initSessionExplorer();
  selectedMetricRunId = runId;
  state.sessionExplorerModal.show();
  loadMetricSessions(false, runId);
}

function setMetricSessionRange(days) {
  const to = new Date();
  const from = new Date();
  from.setDate(from.getDate() - Math.max(days - 1, 0));
  document.getElementById('session-filter-from').value = localDateInput(from);
  document.getElementById('session-filter-to').value = localDateInput(to);
  document.querySelectorAll('[data-session-range]').forEach(button => {
    button.classList.toggle('active', Number(button.dataset.sessionRange) === days);
  });
}

function localDateInput(date) {
  const offset = date.getTimezoneOffset() * 60_000;
  return new Date(date.getTime() - offset).toISOString().slice(0, 10);
}

function metricSessionFilters() {
  return {
    from: document.getElementById('session-filter-from').value,
    to: document.getElementById('session-filter-to').value,
    status: document.getElementById('session-filter-status').value,
    query: document.getElementById('session-filter-query').value,
    sort: document.getElementById('session-filter-sort').value,
  };
}

async function loadMetricSessions(append = false, preferredRunId = null) {
  if (!append) {
    metricSessionListAbort?.abort();
    metricSessionListAbort = new AbortController();
    metricSessionsCursor = null;
    metricSessions = [];
    document.getElementById('session-explorer-list').innerHTML = '<div class="session-explorer-message"><i class="fa fa-spinner fa-spin"></i> Loading sessions…</div>';
  }
  const signal = metricSessionListAbort?.signal;
  const query = buildMetricSessionQuery(metricSessionFilters(), append ? metricSessionsCursor : null, 25);
  try {
    const page = await getJsonWithSignal(`/api/sessions?${query}`, signal);
    if (signal?.aborted) return;
    metricSessions = append ? [...metricSessions, ...page.items] : page.items;
    metricSessionsCursor = page.nextCursor;
    renderMetricSessionList();
    document.getElementById('btn-load-more-metric-sessions').classList.toggle('d-none', !metricSessionsCursor);
    const selectedInResults = metricSessions.some(session => session.runId === selectedMetricRunId);
    const target = preferredRunId || (selectedInResults ? selectedMetricRunId : metricSessions[0]?.runId);
    if (target) loadMetricSessionDetail(target);
    else showMetricSessionEmpty('No runs match these filters', 'Try a wider date range or clear the Run ID filter.');
  } catch (error) {
    if (error.name === 'AbortError') return;
    document.getElementById('session-explorer-list').innerHTML = `<div class="session-explorer-message text-danger"><i class="fa fa-triangle-exclamation"></i> ${escHtml(error.message)}</div>`;
  }
}

function renderMetricSessionList() {
  const list = document.getElementById('session-explorer-list');
  document.getElementById('session-explorer-count').textContent = `${metricSessions.length}${metricSessionsCursor ? '+' : ''}`;
  if (!metricSessions.length) {
    list.innerHTML = '<div class="session-explorer-message">No matching sessions.</div>';
    return;
  }
  list.innerHTML = metricSessions.map(session => {
    const active = session.runId === selectedMetricRunId ? ' active' : '';
    const end = session.endedAt ? new Date(session.endedAt).getTime() : Date.now();
    const status = session.endedAt ? escHtml(session.endReason || 'ended') : 'LIVE';
    return `<button type="button" class="session-run-item${active}" data-metric-run="${escAttr(session.runId)}">
      <span class="session-run-rail"></span>
      <span class="session-run-main"><strong>${fmtDate(session.startedAt)}</strong><small>${escHtml(session.runId.slice(0, 12))} · ${formatDuration(end - new Date(session.startedAt).getTime())}</small></span>
      <span class="session-run-load"><b>${fmtPercent(session.peakCpuUsagePercent)}</b><small>${status}</small></span>
    </button>`;
  }).join('');
  list.querySelectorAll('[data-metric-run]').forEach(button => {
    button.onclick = () => loadMetricSessionDetail(button.dataset.metricRun);
  });
}

function showMetricSessionEmpty(title, message) {
  document.getElementById('session-detail-content').classList.add('d-none');
  const empty = document.getElementById('session-detail-empty');
  empty.classList.remove('d-none');
  empty.querySelector('strong').textContent = title;
  empty.querySelector('span').textContent = message;
}

async function loadMetricSessionDetail(runId) {
  selectedMetricRunId = runId;
  renderMetricSessionList();
  showMetricSessionEmpty('Loading telemetry…', 'Aligning CPU, memory and population samples.');
  metricSessionDetailAbort?.abort();
  metricSessionDetailAbort = new AbortController();
  try {
    const detail = await getJsonWithSignal(`/api/metrics/sessions/${encodeURIComponent(runId)}`, metricSessionDetailAbort.signal);
    if (metricSessionDetailAbort.signal.aborted || selectedMetricRunId !== runId) return;
    renderMetricSessionDetail(detail);
  } catch (error) {
    if (error.name !== 'AbortError') showMetricSessionEmpty('Telemetry unavailable', error.message);
  }
}

function renderMetricSessionDetail(detail) {
  const summary = detail.session;
  document.getElementById('session-detail-empty').classList.add('d-none');
  document.getElementById('session-detail-content').classList.remove('d-none');
  const live = !summary.endedAt;
  const status = document.getElementById('session-detail-status');
  status.textContent = live ? '● LIVE' : 'ENDED';
  status.classList.toggle('live', live);
  setText('session-detail-started', fmtDate(summary.startedAt));
  setText('session-detail-run-id', summary.runId);
  setText('session-stat-cpu', `${fmtPercent(summary.avgCpuUsagePercent)} / ${fmtPercent(summary.peakCpuUsagePercent)}`);
  setText('session-stat-cores', `${fmtCores(summary.avgCpuCoresUsed)} / ${fmtCores(summary.peakCpuCoresUsed)}`);
  setText('session-stat-ram', `${fmtPercent(summary.avgMemoryPercent)} / ${fmtPercent(summary.peakMemoryPercent)}`);
  setText('session-stat-population', `${fmtCount(summary.peakActivePlayers)} / ${fmtCount(summary.peakActiveHeadlessClients)}`);
  setText('session-stat-fps', `${fmtCount(summary.avgServerFps)} / ${fmtCount(summary.minServerFps)}`);

  const note = document.getElementById('session-detail-note');
  const noSamples = detail.samples.length === 0;
  const populationUnavailable = !noSamples && detail.samples.every(sample => sample.activePlayers == null && sample.activeHeadlessClients == null);
  note.classList.toggle('d-none', !populationUnavailable && !noSamples);
  note.querySelector('span').textContent = noSamples
    ? 'No telemetry samples were recorded for this run.'
    : populationUnavailable ? 'This session predates population sampling; CPU and RAM remain available.' : '';
  renderMetricSessionChart(detail.samples);
}

async function renderMetricSessionChart(samples) {
  const canvas = document.getElementById('chart-session-detail');
  const { default: Chart } = await import('chart.js/auto');
  state.sessionDetailChart?.destroy();
  const series = chartSeries(samples);
  state.sessionDetailChart = new Chart(canvas, {
    type: 'line',
    data: {
      labels: series.labels,
      datasets: [
        { label: 'CPU', data: series.cpu, borderColor: '#35c9e8', backgroundColor: 'rgba(53,201,232,.08)', fill: true, tension: .25, pointRadius: 0, borderWidth: 2, yAxisID: 'resources' },
        { label: 'RAM', data: series.memory, borderColor: '#2fbf71', backgroundColor: 'transparent', tension: .25, pointRadius: 0, borderWidth: 2, yAxisID: 'resources' },
        { label: 'Players', data: series.players, borderColor: '#f2a93b', backgroundColor: 'transparent', stepped: 'before', pointRadius: 0, borderWidth: 1.5, spanGaps: false, yAxisID: 'population' },
        { label: 'HC', data: series.headless, borderColor: '#9b7bff', backgroundColor: 'transparent', stepped: 'before', pointRadius: 0, borderWidth: 1.5, spanGaps: false, yAxisID: 'population' },
        { label: 'Server FPS', data: series.fps, borderColor: '#e86b9a', backgroundColor: 'transparent', tension: .25, pointRadius: 0, borderWidth: 1.5, spanGaps: false, yAxisID: 'population', hidden: series.fps.every(value => value === null) },
      ],
    },
    options: {
      animation: false,
      responsive: true,
      maintainAspectRatio: false,
      interaction: { mode: 'index', intersect: false },
      plugins: {
        legend: { labels: { color: '#a9acb6', usePointStyle: true, boxWidth: 7, font: { size: 11, family: 'ui-monospace' } } },
        tooltip: {
          callbacks: {
            title: items => items.length ? new Date(items[0].label).toLocaleString() : '',
            label: context => context.dataset.label === 'CPU'
              ? ` CPU: ${fmtPercent(context.parsed.y)} · ${fmtCores(cpuCores(context.parsed.y))} cores`
              : ` ${context.dataset.label}: ${context.dataset.yAxisID === 'resources' ? fmtPercent(context.parsed.y) : context.parsed.y}`,
          },
        },
      },
      scales: {
        x: { grid: { display: false }, ticks: { color: '#747783', maxTicksLimit: 8, callback: (_, index) => series.labels[index] ? new Date(series.labels[index]).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }) : '' } },
        resources: { beginAtZero: true, grace: '10%', grid: { color: '#2c2d33' }, ticks: { color: '#747783', callback: value => `${value}%` }, title: { display: true, text: 'CPU / RAM %', color: '#747783' } },
        population: { beginAtZero: true, position: 'right', grid: { drawOnChartArea: false }, ticks: { color: '#747783', precision: 0 }, title: { display: true, text: 'Players / HC / FPS', color: '#747783' } },
      },
    },
  });
}

function fmtCores(value) {
  const number = metricNumber(value);
  return number === null ? '—' : number.toFixed(number >= 10 ? 1 : 2);
}

function fmtCount(value) {
  const number = metricNumber(value);
  return number === null ? '—' : Math.round(number).toString();
}

function formatDuration(ms) {
  if (!Number.isFinite(ms) || ms < 0) return '—';
  const totalSeconds = Math.floor(ms / 1000);
  const hours = Math.floor(totalSeconds / 3600);
  const minutes = Math.floor((totalSeconds % 3600) / 60);
  const seconds = totalSeconds % 60;
  return hours > 0 ? `${hours}h ${minutes}m` : minutes > 0 ? `${minutes}m ${seconds}s` : `${seconds}s`;
}

async function downloadSessionCsv(runId) {
  try {
    const res = await fetch(apiUrl(`/api/metrics/sessions/${encodeURIComponent(runId)}/csv`), {
      credentials: API_BASE ? 'include' : 'same-origin',
    });
    if (!res.ok) throw new Error(`HTTP ${res.status}`);
    const blob = await res.blob();
    const url = URL.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = `session-${runId}.csv`;
    document.body.appendChild(link);
    link.click();
    link.remove();
    URL.revokeObjectURL(url);
  } catch (e) {
    toast(`Could not download session CSV: ${e.message}`, 'error');
  }
}

function getJoinAddress(status) {
  const port = status?.port || '2302';
  const host = status?.joinHost || window.location.hostname || 'localhost';
  return `${host}:${port}`;
}

function renderMetrics(d) {
  const usage = metricNumber(d.cpu?.usagePercent ?? d.cpu?.load);
  const cores = metricNumber(d.cpu?.coresUsed) ?? cpuCores(usage);
  setText('m-cpu', fmtPercent(usage));
  setText('m-cpu-detail', cores === null ? '—' : `${fmtCores(cores)} cores equivalent`);
  renderUsageMetric('m-mem', 'm-mem-detail', d.memory);
  const temperature = metricNumber(d.temperature);
  setText('m-temp', temperature === null ? '—' : temperature + '°C');
  renderServerFps(d.serverPerformance);
  const armaDisk = d.disk && d.disk.length
    ? (d.disk.find(dk => dk.mount === '/arma3') || d.disk.find(dk => dk.mount === '/') || d.disk[0])
    : null;
  if (d.trackedDiskUsage) {
    // Real bytes used by the server's own data (mods, missions, etc.), tracked by the file-index watchdog —
    // more meaningful than raw host-disk usage, which also counts unrelated data on the same volume.
    setText('m-disk', fmtBytes(d.trackedDiskUsage.bytes));
    setText('m-disk-detail', armaDisk ? `${fmtBytes(armaDisk.available)} free on host` : '—');
  } else if (armaDisk) {
    // Fall back to host-disk percentage until the watchdog completes its first scan.
    renderUsageMetric('m-disk', 'm-disk-detail', { ...armaDisk, total: armaDisk.size });
  }
}

function renderServerFps(perf) {
  const card = document.getElementById('m-fps-card');
  if (!card) return;
  const view = describeServerFps(perf);
  setText('m-fps', view.value);
  setText('m-fps-detail', view.detail);
  card.title = view.title;
  card.dataset.fpsLevel = view.level;
}

function updateMetricCards(d) {
  const usage = metricNumber(d.cpuUsagePercent ?? d.cpu);
  setText('m-cpu', fmtPercent(usage));
  setText('m-cpu-detail', usage === null ? '—' : `${fmtCores(cpuCores(usage))} cores equivalent`);
  setText('m-mem', fmtPercent(d.mem));
}

function pushHistory(cpu, mem) {
  state.cpuHistory.push(cpu);
  state.memHistory.push(mem);
  if (state.cpuHistory.length > MAX_HISTORY) { state.cpuHistory.shift(); state.memHistory.shift(); }
  if (state.chart) {
    state.chart.data.labels = state.cpuHistory.map((_, i) => i);
    state.chart.data.datasets[0].data = [...state.cpuHistory];
    state.chart.data.datasets[1].data = [...state.memHistory];
    state.chart.update('none');
  }
}

async function initChart() {
  const ctx = document.getElementById('chart-metrics');
  if (!ctx || state.chart) return;
  const { default: Chart } = await import('chart.js/auto');
  if (state.chart || !ctx.isConnected) return;
  state.chart = new Chart(ctx, {
    type: 'line',
    data: {
      labels: [],
      datasets: [
        {
          label: 'CPU · 100% / core',
          data: [],
          borderColor: '#388bfd',
          backgroundColor: 'rgba(56,139,253,.1)',
          tension: .4,
          fill: true,
          pointRadius: 0,
        },
        {
          label: 'RAM %',
          data: [],
          borderColor: '#3fb950',
          backgroundColor: 'rgba(63,185,80,.1)',
          tension: .4,
          fill: true,
          pointRadius: 0,
        },
      ],
    },
    options: {
      animation: false,
      responsive: true,
      plugins: {
        legend: { labels: { color: '#7d8590', font: { size: 11 } } },
      },
      scales: {
        x: { display: false },
        y: {
          beginAtZero: true,
          grace: '10%',
          grid: { color: '#21262d' },
          ticks: { color: '#7d8590', callback: v => v + '%' },
        },
      },
    },
  });
}

// ════════════════════════════════════════════════════════════════════════════════
// MODS
// ════════════════════════════════════════════════════════════════════════════════
async function loadMods() {
  const container = document.getElementById('mod-list-container');
  initSteamCmdControls();
  loadCreatorDlcs();
  loadModlists();
  loadPresetFiles();
  container.innerHTML = '<div class="text-muted text-center py-4"><i class="fa fa-spinner fa-spin me-2"></i>Loading…</div>';

  // Check Steam credential status and show warning if anonymous
  GET('/api/steam/status').then(s => {
    const warn = document.getElementById('steam-anon-warning');
    if (warn) warn.classList.toggle('d-none', !s.requiresLogin);
    updateSteamCredentialSummary(s);
    if (s.login) updateSteamCmdState(s.login);
  }).catch(() => {});
  await loadInstalledMods({ sync: true });
  refreshModJobs();

  // Single mod install
  document.getElementById('btn-install-mod').onclick = async () => {
    const id = document.getElementById('mod-id-input').value.trim();
    if (!id || !/^\d+$/.test(id)) { toast('Enter a valid Workshop ID', 'error'); return; }
    try {
      const result = await POST('/api/mods/install', { workshopId: id });
      toast(installQueuedMessage(result, `Mod ${id}`));
      document.getElementById('mod-id-input').value = '';
      refreshModJobs();
    } catch (e) { handleSteamLoginRequired(e); }
  };

  // HTML preset
  document.getElementById('btn-load-preset').onclick = async () => {
    const fileInput = document.getElementById('preset-file');
    if (!fileInput.files.length) { toast('Select an HTML preset file first', 'warning'); return; }
    const form = new FormData();
    form.append('preset', fileInput.files[0]);
    try {
      const res = await fetch(apiUrl('/api/mods/preset'), { method: 'POST', body: form, credentials: API_BASE ? 'include' : 'same-origin' });
      const data = await res.json();
      if (!res.ok) throw new Error(data.error);
      showPresetPreview(data.mods, data.savedPath);
      loadPresetFiles();
    } catch (e) { toast(e.message, 'error'); }
  };

  document.getElementById('btn-refresh-mods').onclick = () => loadMods();
}

// Installed mods. `sync` reconciles the list with the files on disk (fixes broken links, adds folders uploaded
// by hand, forgets mods whose folder is gone). A plain read never changes anything on the server.
async function loadInstalledMods({ sync = false } = {}) {
  const container = document.getElementById('mod-list-container');
  try {
    if (sync) {
      const result = await POST('/api/mods/sync');
      renderModList(result.mods);
      const fixed = (result.linksFixed || 0) + (result.repaired || 0);
      if (fixed) toast(`Repaired ${fixed} mod ${fixed === 1 ? 'entry' : 'entries'} that pointed to the wrong place`, 'warning');
    } else {
      renderModList(await GET('/api/mods'));
    }
  } catch (e) {
    container.innerHTML = `<div class="text-danger text-center py-4">${escHtml(e.message)}</div>`;
  }
}

function installQueuedMessage(result, subject = 'Mods') {
  const parts = [];
  if (result.queued) parts.push(`${result.queued} queued for download`);
  if (result.alreadyQueued) parts.push(`${result.alreadyQueued} already downloading`);
  if (result.alreadyInstalled) parts.push(`${result.alreadyInstalled} already installed`);
  if (!parts.length) return `${subject}: nothing to download`;
  return result.queued || result.alreadyQueued
    ? `${subject}: ${parts.join(', ')}. Progress is shown under Workshop downloads.`
    : `${subject}: ${parts.join(', ')}`;
}

// ─── Workshop download jobs ───────────────────────────────────────────────────
// Polls only while something is queued or downloading, then stops and announces the result once.
// A single polling chain: calls made while a request is in flight just ask for one more refresh afterwards,
// so overlapping triggers (page load, opening Mods, install clicks, status poll) never start parallel loops.
const modJobs = { timer: null, active: false, since: 0, inFlight: false, again: false };

async function refreshModJobs() {
  if (modJobs.inFlight) { modJobs.again = true; return; }
  modJobs.inFlight = true;
  clearTimeout(modJobs.timer);
  modJobs.timer = null;
  try {
    let snapshot;
    try {
      snapshot = await GET('/api/mods/jobs');
    } catch {
      modJobs.timer = setTimeout(refreshModJobs, 5000);
      return;
    }
    renderModJobs(snapshot);
    updateModsNavBadge(snapshot);

    if (snapshot.active) {
      if (!modJobs.active) { modJobs.active = true; modJobs.since = Date.now() - 1000; }
      modJobs.timer = setTimeout(refreshModJobs, 2000);
    } else if (modJobs.active) {
      modJobs.active = false;
      announceFinishedModJobs(snapshot.jobs);
      if (state.view === 'mods') { loadInstalledMods(); loadModlists(); }
    }
  } finally {
    modJobs.inFlight = false;
    if (modJobs.again) { modJobs.again = false; refreshModJobs(); }
  }
}

function announceFinishedModJobs(jobs) {
  const finished = jobs.filter(job => job.source === 'install' && job.finishedAt && Date.parse(job.finishedAt) >= modJobs.since);
  if (!finished.length) return;
  const done = finished.filter(job => job.state === 'done').length;
  const failed = finished.length - done;
  if (!failed) toast(`${done} ${done === 1 ? 'mod' : 'mods'} installed`);
  else toast(`${done} installed, ${failed} failed. See Workshop downloads on the Mods page.`, 'warning');
}

function updateModsNavBadge(snapshot) {
  const link = document.querySelector('.nav-link[data-view="mods"]');
  if (!link) return;
  let badge = link.querySelector('.nav-badge');
  const busy = snapshot.jobs.filter(job => ['queued', 'downloading', 'retrying'].includes(job.state)).length;
  if (!busy) { badge?.remove(); return; }
  if (!badge) {
    badge = document.createElement('span');
    badge.className = 'nav-badge';
    link.appendChild(badge);
  }
  badge.textContent = busy;
  badge.title = `${busy} Workshop ${busy === 1 ? 'download' : 'downloads'} in progress`;
}

const MOD_JOB_PRESENTATION = {
  queued:      { icon: 'fa-clock',               label: () => 'Waiting' },
  downloading: { icon: 'fa-spinner fa-spin',     label: () => 'Downloading' },
  retrying:    { icon: 'fa-rotate',              label: job => `Retrying (attempt ${job.attempt} of ${job.maxAttempts})` },
  done:        { icon: 'fa-circle-check',        label: job => job.source === 'startup-check' ? 'Up to date' : 'Installed' },
  failed:      { icon: 'fa-circle-xmark',        label: () => 'Failed' },
};

function renderModJobRow(job) {
  const view = MOD_JOB_PRESENTATION[job.state] || MOD_JOB_PRESENTATION.queued;
  return `
    <div class="mod-job-row is-${escAttr(job.state)}">
      <i class="fa ${view.icon} mod-job-icon" aria-hidden="true"></i>
      <div>
        <span class="mod-name">${escHtml(job.name)}</span>
        <a class="mod-id ms-2" href="https://steamcommunity.com/sharedfiles/filedetails/?id=${escAttr(job.workshopId)}" target="_blank" rel="noopener">${escHtml(job.workshopId)}</a>
      </div>
      <span class="mod-job-state">${escHtml(view.label(job))}</span>
      ${job.message ? `<div class="mod-job-message">${escHtml(job.message)}</div>` : ''}
    </div>`;
}

function renderModJobs(snapshot) {
  const panel = document.getElementById('mod-jobs-panel');
  const list = document.getElementById('mod-jobs-list');
  if (!panel || !list) return;
  const jobs = snapshot.jobs || [];
  panel.classList.toggle('d-none', jobs.length === 0);
  if (!jobs.length) { list.innerHTML = ''; return; }

  const count = state => jobs.filter(job => job.state === state).length;
  const summary = [
    [count('downloading') + count('retrying'), 'downloading'],
    [count('queued'), 'waiting'],
    [count('failed'), 'failed'],
    [count('done'), 'done'],
  ].filter(([n]) => n > 0).map(([n, label]) => `${n} ${label}`).join(' · ');
  document.getElementById('mod-jobs-summary').textContent = summary;
  document.getElementById('btn-clear-mod-jobs').classList.toggle('d-none', count('done') + count('failed') === 0);

  // Installs are listed one by one; the pre-start update check is one collapsible line so dozens of
  // "up to date" mods don't bury the downloads the admin actually asked for.
  const installs = jobs.filter(job => job.source !== 'startup-check');
  const checks = jobs.filter(job => job.source === 'startup-check');
  let html = installs.map(renderModJobRow).join('');
  if (checks.length) {
    const checkFailed = checks.filter(job => job.state === 'failed').length;
    const checkBusy = checks.filter(job => ['queued', 'downloading', 'retrying'].includes(job.state)).length;
    const upToDate = checks.filter(job => job.state === 'done').length;
    const parts = [
      checkBusy ? `${checkBusy} checking` : '',
      upToDate ? `${upToDate} up to date` : '',
      checkFailed ? `${checkFailed} couldn't be checked` : '',
    ].filter(Boolean).join(' · ');
    const open = checkFailed > 0 ? 'open' : '';
    html += `
      <details class="mod-job-group" ${open}>
        <summary>Update check before server start: ${escHtml(parts)}</summary>
        <div class="mod-job-list">${checks.map(renderModJobRow).join('')}</div>
      </details>`;
  }
  // Keep an expanded group expanded across refreshes.
  const wasOpen = list.querySelector('.mod-job-group')?.open;
  list.innerHTML = html;
  const group = list.querySelector('.mod-job-group');
  if (group && wasOpen) group.open = true;

  document.getElementById('btn-clear-mod-jobs').onclick = async () => {
    try {
      await DELETE('/api/mods/jobs');
      refreshModJobs();
    } catch (e) { toast(e.message, 'error'); }
  };
}

// Shared confirmation copy for anything that deletes mod files from disk.
function describeRemoval(bytes, usedBy) {
  const lines = [`Frees about ${fmtBytes(bytes)} of disk space.`];
  if (usedBy?.length) lines.push(`Used by modlist${usedBy.length === 1 ? '' : 's'}: ${usedBy.join(', ')}. ${usedBy.length === 1 ? 'It' : 'They'} will show it as missing.`);
  lines.push('This deletes the files from the server and can\'t be undone.');
  return lines.join('\n');
}

// Messages can contain mod names taken from uploaded presets, and toast() renders HTML, so escape them.
function modRemovalError(e) {
  if (e.code === 'server_running' || e.code === 'mod_busy') return toast(escHtml(e.message), 'warning');
  const details = Array.isArray(e.data?.details) ? e.data.details
    : Array.isArray(e.data?.failed) ? e.data.failed.flatMap(item => item.errors || []) : [];
  toast(escHtml(details[0] ? `${e.message} (${details[0]})` : e.message), 'error');
}

async function loadCreatorDlcs() {
  const container = document.getElementById('creator-dlc-container');
  if (!container) return;
  container.innerHTML = '<div class="text-muted py-2"><i class="fa fa-spinner fa-spin me-2"></i>Checking Creator DLCs...</div>';
  try {
    const dlcs = await GET('/api/creator-dlcs');
    renderCreatorDlcs(dlcs);
  } catch (e) {
    container.innerHTML = `<div class="text-danger py-2">${escHtml(e.message)}</div>`;
  }
  const refresh = document.getElementById('btn-refresh-cdlcs');
  if (refresh) refresh.onclick = loadCreatorDlcs;
}

function renderCreatorDlcs(dlcs) {
  const container = document.getElementById('creator-dlc-container');
  if (!dlcs.length) {
    container.innerHTML = '<div class="text-muted py-2">No Creator DLC definitions configured.</div>';
    return;
  }

  container.innerHTML = `
    <table class="mod-table">
      <thead><tr>
        <th>Name</th><th>Status</th><th class="text-center" style="width:90px">Active</th>
      </tr></thead>
      <tbody>
        ${dlcs.map(dlc => `
          <tr>
            <td>
              <div class="mod-name">${escHtml(dlc.name)}</div>
              <span class="mod-id">${escHtml(dlc.folder)}</span>
            </td>
            <td>
              <span class="badge ${dlc.available ? 'bg-success' : 'bg-secondary'}">
                ${dlc.available ? 'Available' : 'Not installed'}
              </span>
            </td>
            <td class="text-center">
              <div class="form-check form-switch d-flex justify-content-center mb-0">
                <input class="form-check-input" type="checkbox" data-cdlc-id="${escAttr(dlc.id)}" ${dlc.active ? 'checked' : ''} ${dlc.available ? '' : 'disabled'} title="Enable/Disable Creator DLC" />
              </div>
            </td>
          </tr>`).join('')}
      </tbody>
    </table>
    <div class="small text-muted mt-2">Only available DLC folders can be enabled. Enabled DLCs are added to the server startup -mod list.</div>`;

  container.querySelectorAll('[data-cdlc-id]').forEach(toggle => {
    toggle.onchange = async () => {
      try {
        await PUT(`/api/creator-dlcs/${encodeURIComponent(toggle.dataset.cdlcId)}`, { active: toggle.checked });
        toast(toggle.checked ? 'Creator DLC enabled' : 'Creator DLC disabled');
        loadStartupSettings();
      } catch (e) {
        toast(e.message, 'error');
        toggle.checked = !toggle.checked;
      }
    };
  });
}

async function loadPresetFiles() {
  const select = document.getElementById('saved-preset-select');
  if (!select) return;
  try {
    const files = await GET('/api/mods/preset-files');
    select.innerHTML = '<option value="">Saved presets on server</option>' + files.map(file =>
      `<option value="${escAttr(file.path)}">${escHtml(file.name)} (${fmtBytes(file.size)})</option>`).join('');

    const loadSaved = document.getElementById('btn-load-saved-preset');
    if (loadSaved) {
      loadSaved.onclick = async () => {
        if (!select.value) { toast('Select a saved preset first', 'warning'); return; }
        try {
          const data = await POST('/api/mods/preset-files/load', { path: select.value });
          showPresetPreview(data.mods, data.savedPath);
          toast('Server preset loaded');
        } catch (e) { toast(e.message, 'error'); }
      };
    }

    const deleteSaved = document.getElementById('btn-delete-saved-preset');
    if (deleteSaved) deleteSaved.onclick = async () => {
      if (!select.value) { toast('Select a saved preset first', 'warning'); return; }
      if (!confirm('Delete the selected HTML preset? Saved modlists stay available.')) return;
      try {
        await DELETE(`/api/mods/preset-files?path=${encodeURIComponent(select.value)}`);
        toast('Preset file deleted');
        loadPresetFiles();
      } catch (e) { toast(e.message, 'error'); }
    };
  } catch (e) {
    select.innerHTML = `<option value="">${escHtml(e.message)}</option>`;
  }
}

function routeFromHash() {
  const raw = location.hash.replace(/^#/, '');
  const separator = raw.indexOf('/');
  const view = separator < 0 ? raw : raw.slice(0, separator);
  const encodedPath = separator < 0 ? '' : raw.slice(separator + 1);
  let filePath = '';
  try { filePath = decodeURIComponent(encodedPath); } catch { filePath = ''; }
  return { view, filePath };
}

async function openSteamCmdModal(prefillUser) {
  initSteamCmdControls();
  const modalEl = document.getElementById('steamcmd-modal');
  state.steamCmdModal = state.steamCmdModal || new bootstrap.Modal(modalEl);
  state.steamCmdModal.show();
  try {
    const [steamStatus, loginState] = await Promise.all([
      GET('/api/steam/status'),
      GET('/api/steamcmd/login'),
    ]);
    const user = prefillUser || steamStatus.user;
    if (user && user !== 'anonymous') {
      document.getElementById('steamcmd-user').value = user;
    }
    updateSteamCredentialSummary(steamStatus);
    updateSteamCmdState(loginState);
    renderSteamCmdLogs(loginState.logs || []);
  } catch (e) { toast(e.message, 'error'); }
}

function handleSteamLoginRequired(e) {
  if (e.code !== 'steam_login_required') {
    toast(e.message, 'error');
    return;
  }
  toast('SteamCMD necesita iniciar sesion primero. Acepta Steam Guard y vuelve a intentar.', 'warning');
  openSteamCmdModal(e.data?.username);
}

function initSteamCmdControls() {
  const openBtn = document.getElementById('btn-open-steamcmd');
  if (!openBtn) return;

  openBtn.onclick = () => openSteamCmdModal();
  document.getElementById('btn-steamcmd-start').onclick = async () => {
    const username = document.getElementById('steamcmd-user').value.trim();
    const password = document.getElementById('steamcmd-pass').value;
    if (!username) { toast('Steam username required', 'warning'); return; }
    document.getElementById('steamcmd-log').textContent = '';
    try {
      const data = await POST('/api/steamcmd/login/start', { username, password });
      updateSteamCmdState(data);
      pollSteamCmdLogin();
    } catch (e) { toast(e.message, 'error'); }
  };

  document.getElementById('btn-steamcmd-send').onclick = async () => {
    const input = document.getElementById('steamcmd-code').value.trim();
    if (!input) return;
    try {
      await POST('/api/steamcmd/login/input', { input });
      document.getElementById('steamcmd-code').value = '';
      pollSteamCmdLogin();
    } catch (e) { toast(e.message, 'error'); }
  };

  document.getElementById('steamcmd-code').onkeydown = e => {
    if (e.key === 'Enter') document.getElementById('btn-steamcmd-send').click();
  };

  document.getElementById('btn-steamcmd-cancel').onclick = async () => {
    try { await POST('/api/steamcmd/login/cancel'); }
    catch (e) { toast(e.message, 'error'); }
  };
}

async function pollSteamCmdLogin() {
  for (let i = 0; i < 120; i++) {
    await new Promise(resolve => setTimeout(resolve, 1000));
    const data = await GET('/api/steamcmd/login').catch(() => null);
    if (!data) return;
    updateSteamCmdState(data);
    renderSteamCmdLogs(data.logs || []);
    if (!data.running) {
      if (data.exitCode === 0) {
        toast('SteamCMD session ready', 'success');
        GET('/api/steam/status').then(updateSteamCredentialSummary).catch(() => {});
      }
      return;
    }
  }
}

function updateSteamCredentialSummary(s) {
  const badge = document.getElementById('steamcmd-status-badge');
  const text = document.getElementById('steamcmd-status-text');
  if (!badge || !text) return;
  if (s.requiresLogin) {
    badge.textContent = 'Login required';
    badge.className = 'badge bg-warning text-dark me-2';
    text.textContent = s.user && s.user !== 'anonymous'
      ? `Login required for ${s.user} before installing.`
      : 'Login before installing or updating mods/server files.';
  } else if (s.hasCredentials) {
    badge.textContent = 'Configured';
    badge.className = 'badge bg-success me-2';
    text.textContent = `Using Steam account ${s.user}`;
  } else {
    badge.textContent = 'Required';
    badge.className = 'badge bg-warning text-dark me-2';
    text.textContent = 'Login before installing or updating mods/server files.';
  }
}

function updateSteamCmdState(d = {}) {
  const inputPanel = document.getElementById('steamcmd-input-panel');
  const modalState = document.getElementById('steamcmd-modal-state');
  const startBtn = document.getElementById('btn-steamcmd-start');
  const cancelBtn = document.getElementById('btn-steamcmd-cancel');
  const badge = document.getElementById('steamcmd-status-badge');
  const text = document.getElementById('steamcmd-status-text');

  if (inputPanel) inputPanel.classList.toggle('d-none', !d.awaitingInput);
  if (startBtn) startBtn.disabled = !!d.running;
  if (cancelBtn) cancelBtn.disabled = !d.running;

  if (modalState) {
    if (d.awaitingInput) modalState.textContent = 'Waiting for Steam Guard or SteamCMD input';
    else if (d.running) modalState.textContent = `Logging in${d.username ? ` as ${d.username}` : ''}...`;
    else if (d.exitCode === 0) modalState.textContent = 'SteamCMD session ready';
    else if (d.exitCode !== null && d.exitCode !== undefined) modalState.textContent = `SteamCMD exited with code ${d.exitCode}`;
    else modalState.textContent = 'Idle';
  }

  if (badge && text && (d.running || d.awaitingInput || d.exitCode !== null && d.exitCode !== undefined)) {
    if (d.awaitingInput) {
      badge.textContent = 'Steam Guard';
      badge.className = 'badge bg-warning text-dark me-2';
      text.textContent = 'SteamCMD is waiting for your code.';
    } else if (d.running) {
      badge.textContent = 'Running';
      badge.className = 'badge bg-info me-2';
      text.textContent = `SteamCMD login running${d.username ? ` for ${d.username}` : ''}.`;
    } else if (d.exitCode === 0) {
      badge.textContent = 'Ready';
      badge.className = 'badge bg-success me-2';
      text.textContent = 'SteamCMD authenticated successfully.';
    } else {
      badge.textContent = 'Failed';
      badge.className = 'badge bg-danger me-2';
      text.textContent = d.lastError || 'SteamCMD login did not complete.';
    }
  }
}

async function loadSettings() {
  try {
    const [account, auth] = await Promise.all([
      GET('/api/settings/account'),
      GET('/api/auth/check'),
    ]);
    const linked = auth.steamId ? `Linked Steam ID: ${auth.steamId}.` : 'No Steam account linked to this session.';
    const signIn = auth.steamSignIn
      ? 'Owner accounts can also sign in with Steam.'
      : 'Signing in with Steam is off (needs steam.owner_ids and web.base_url in the config).';
    setText('settings-steam-status', `${linked} ${signIn}`);
    const username = document.getElementById('settings-username');
    if (username) username.value = account.username || '';
  } catch (e) { toast(e.message, 'error'); }

  const steamLink = document.getElementById('btn-link-steam');
  if (steamLink) steamLink.href = apiUrl('/auth/steam');

  const saveBtn = document.getElementById('btn-save-account');
  if (saveBtn) saveBtn.onclick = async () => {
    const username = document.getElementById('settings-username').value.trim();
    const currentPassword = document.getElementById('settings-current-password').value;
    const newPassword = document.getElementById('settings-new-password').value;
    if (!currentPassword) { toast('Current password required', 'warning'); return; }
    try {
      const updated = await PUT('/api/settings/account', { username, currentPassword, newPassword });
      document.getElementById('settings-current-password').value = '';
      document.getElementById('settings-new-password').value = '';
      toast(`Account updated: ${updated.username}`, 'success');
    } catch (e) { toast(e.message, 'error'); }
  };

  setupFactoryReset();
  setupRestartApp();

}

function setupRestartApp() {
  const openBtn = document.getElementById('btn-open-restart-app');
  const modalEl = document.getElementById('restart-app-modal');
  const password = document.getElementById('restart-app-password');
  const confirmBtn = document.getElementById('btn-confirm-restart-app');
  if (!openBtn || !modalEl || !password || !confirmBtn) return;

  state.restartAppModal = state.restartAppModal || new bootstrap.Modal(modalEl, { backdrop: 'static', keyboard: false });
  openBtn.disabled = state.serverRunning;
  openBtn.title = state.serverRunning ? 'Stop the game server before restarting the panel' : '';
  openBtn.onclick = () => {
    password.value = '';
    document.getElementById('restart-app-form').classList.remove('d-none');
    document.getElementById('restart-app-progress').classList.add('d-none');
    modalEl.querySelectorAll('[data-bs-dismiss="modal"]').forEach(button => { button.disabled = false; });
    confirmBtn.disabled = false;
    state.restartAppModal.show();
    modalEl.addEventListener('shown.bs.modal', () => password.focus(), { once: true });
  };
  confirmBtn.onclick = async () => {
    if (confirmBtn.disabled) return;
    confirmBtn.disabled = true;
    modalEl.querySelectorAll('[data-bs-dismiss="modal"]').forEach(button => { button.disabled = true; });
    try {
      await POST('/api/system/restart', { currentPassword: password.value });
      document.getElementById('restart-app-form').classList.add('d-none');
      document.getElementById('restart-app-progress').classList.remove('d-none');
      waitForRestart();
    } catch (e) {
      toast(e.message, 'error');
      modalEl.querySelectorAll('[data-bs-dismiss="modal"]').forEach(button => { button.disabled = false; });
      confirmBtn.disabled = false;
    }
  };
}

async function waitForRestart() {
  let observedRestart = false;
  for (let attempt = 0; attempt < 60; attempt++) {
    await new Promise(resolve => setTimeout(resolve, 2000));
    try {
      const response = await fetch(apiUrl('/api/health'), { cache: 'no-store' });
      if (!response.ok) { observedRestart = true; continue; }
      if (observedRestart) { window.location.assign('/'); return; }
    } catch { observedRestart = true; }
  }
  toast('The panel is still restarting. Reload the page in a moment.', 'warning');
}

function setupFactoryReset() {
  const openBtn = document.getElementById('btn-open-factory-reset');
  const modalEl = document.getElementById('factory-reset-modal');
  const password = document.getElementById('factory-reset-password');
  const confirmation = document.getElementById('factory-reset-confirmation');
  const confirmBtn = document.getElementById('btn-confirm-factory-reset');
  if (!openBtn || !modalEl || !password || !confirmation || !confirmBtn) return;

  state.factoryResetModal = state.factoryResetModal || new bootstrap.Modal(modalEl, { backdrop: 'static', keyboard: false });
  const updateReady = () => {
    confirmBtn.disabled = !password.value || confirmation.value !== 'RESET ALL ARMA3 DATA';
  };
  password.oninput = updateReady;
  confirmation.oninput = updateReady;
  openBtn.disabled = state.serverRunning;
  openBtn.title = state.serverRunning ? 'Stop the game server before factory reset' : '';
  openBtn.onclick = () => {
    password.value = '';
    confirmation.value = '';
    document.getElementById('factory-reset-form').classList.remove('d-none');
    document.getElementById('factory-reset-progress').classList.add('d-none');
    modalEl.querySelectorAll('[data-bs-dismiss="modal"]').forEach(button => { button.disabled = false; });
    updateReady();
    state.factoryResetModal.show();
    modalEl.addEventListener('shown.bs.modal', () => password.focus(), { once: true });
  };
  confirmBtn.onclick = async () => {
    if (confirmBtn.disabled) return;
    confirmBtn.disabled = true;
    modalEl.querySelectorAll('[data-bs-dismiss="modal"]').forEach(button => { button.disabled = true; });
    try {
      await POST('/api/system/factory-reset', {
        currentPassword: password.value,
        confirmation: confirmation.value,
      });
      document.getElementById('factory-reset-form').classList.add('d-none');
      document.getElementById('factory-reset-progress').classList.remove('d-none');
      waitForFactoryReset();
    } catch (e) {
      toast(e.message, 'error');
      modalEl.querySelectorAll('[data-bs-dismiss="modal"]').forEach(button => { button.disabled = false; });
      updateReady();
    }
  };
}

async function waitForFactoryReset() {
  let observedRestart = false;
  for (let attempt = 0; attempt < 90; attempt++) {
    await new Promise(resolve => setTimeout(resolve, 2000));
    try {
      const response = await fetch(apiUrl('/api/health'), { cache: 'no-store' });
      if (!response.ok) { observedRestart = true; continue; }
      if (observedRestart) { window.location.assign('/'); return; }
    } catch { observedRestart = true; }
  }
  toast('The reset is still running. Reload the page after the API restarts.', 'warning');
}

async function resetSteamCmd(btn) {
  if (!confirm('Reset SteamCMD cache and run first-time setup?')) {
    toast('SteamCMD reset cancelled', 'warning');
    return;
  }

  const original = btn.innerHTML;
  btn.disabled = true;
  btn.innerHTML = '<i class="fa fa-spinner fa-spin me-1"></i>Resetting...';
  toast('Starting SteamCMD reset...', 'warning');

  try {
    const res = await POST('/api/steamcmd/factory-reset');
    toast(res.message || 'SteamCMD factory setup started. Check logs for progress.', 'success');
  } catch (e) {
    toast(e.message, 'error');
  } finally {
    btn.disabled = false;
    btn.innerHTML = original;
  }
}

function appendSteamCmdLog(entry) {
  const el = document.getElementById('steamcmd-log');
  if (!el) return;
  el.appendChild(createLogLine(entry, false));
  el.scrollTop = el.scrollHeight;
}

function renderSteamCmdLogs(logs) {
  const el = document.getElementById('steamcmd-log');
  if (!el) return;
  el.textContent = '';
  logs.forEach(appendSteamCmdLog);
}

async function loadModlists() {
  const container = document.getElementById('modlist-container');
  if (!container) return;
  container.innerHTML = '<div class="text-muted py-2">Loading...</div>';
  try {
    const state = await GET('/api/modlists');
    renderModlists(state);
  } catch (e) {
    container.innerHTML = `<div class="text-danger py-2">${e.message}</div>`;
  }
  const refresh = document.getElementById('btn-refresh-modlists');
  if (refresh) refresh.onclick = loadModlists;
}

function renderModlists(stateData) {
  const container = document.getElementById('modlist-container');
  const lists = stateData.lists || [];
  if (!lists.length) {
    container.innerHTML = '<div class="text-muted py-2">No saved modlists yet. Import an A3 Launcher HTML preset and save it.</div>';
    return;
  }
  container.innerHTML = lists.map(list => {
    const active = stateData.activeModlistId === list.id;
    return `
      <div class="modlist-item ${active ? 'active' : ''}">
        <div class="modlist-main">
          <div class="mod-name">${escHtml(list.name)} ${active ? '<span class="badge bg-success ms-2">Active</span>' : ''}</div>
          <div class="mod-id">${list.mods.length} mods</div>
        </div>
        <div class="modlist-actions">
          <button class="btn btn-sm ${active ? 'btn-outline-warning' : 'btn-outline-primary'}" ${active ? 'data-deactivate-modlist' : 'data-activate-modlist'}="${list.id}" title="${active ? 'Deactivate' : 'Activate'} when server is stopped"><i class="fa fa-toggle-${active ? 'off' : 'on'} me-1"></i>${active ? 'Deactivate' : 'Activate'}</button>
          <button class="btn btn-sm btn-outline-secondary" data-install-missing="${list.id}" title="Install missing mods"><i class="fa fa-download me-1"></i>Missing</button>
          <button class="btn btn-sm btn-outline-danger" data-delete-modlist="${list.id}" title="Delete saved modlist"><i class="fa fa-trash"></i></button>
          <button class="btn btn-sm btn-danger" data-delete-modlist-mods="${list.id}" title="Delete this modlist and its installed mods"><i class="fa fa-broom me-1"></i>Mods</button>
        </div>
      </div>`;
  }).join('');

  container.querySelectorAll('[data-activate-modlist]').forEach(btn => {
    btn.onclick = async () => {
      try {
        const result = await PUT(`/api/modlists/${btn.dataset.activateModlist}/activate`, {});
        const missing = result.missing || [];
        toast(missing.length ? `Modlist active. ${missing.length} mods missing.` : 'Modlist active');
        loadModlists();
        loadMods();
      } catch (e) { toast(e.message, 'error'); }
    };
  });

  container.querySelectorAll('[data-deactivate-modlist]').forEach(btn => {
    btn.onclick = async () => {
      try {
        await PUT(`/api/modlists/${btn.dataset.deactivateModlist}/deactivate`, {});
        toast('Modlist deactivated');
        loadModlists();
        loadMods();
      } catch (e) { toast(e.message, 'error'); }
    };
  });

  container.querySelectorAll('[data-install-missing]').forEach(btn => {
    btn.onclick = async () => {
      try {
        const result = await POST(`/api/modlists/${btn.dataset.installMissing}/install-missing`);
        toast(result.queued || result.alreadyQueued ? installQueuedMessage(result, 'Missing mods') : 'All mods in this modlist are already installed');
        refreshModJobs();
      } catch (e) { handleSteamLoginRequired(e); }
    };
  });

  container.querySelectorAll('[data-delete-modlist]').forEach(btn => {
    btn.onclick = async () => {
      if (!confirm('Delete this saved modlist? Installed mods stay on disk.')) return;
      try {
        await DELETE(`/api/modlists/${btn.dataset.deleteModlist}`);
        toast('Modlist deleted');
        loadModlists();
      } catch (e) { toast(e.message, 'error'); }
    };
  });

  container.querySelectorAll('[data-delete-modlist-mods]').forEach(btn => {
    btn.onclick = async () => {
      const id = btn.dataset.deleteModlistMods;
      btn.disabled = true;
      try {
        // Show exactly what will go before asking: sizes, and which mods stay because another modlist uses them.
        const preview = await GET(`/api/modlists/${id}/removal-preview`);
        const lines = [`Delete the modlist "${preview.name}" and its mods?`, ''];
        lines.push(preview.remove.length
          ? `${preview.remove.length} ${preview.remove.length === 1 ? 'mod' : 'mods'} will be deleted, freeing about ${fmtBytes(preview.totalBytes)}.`
          : 'No mods will be deleted: every installed mod in it is also used by another modlist.');
        if (preview.keptShared.length) {
          lines.push(`${preview.keptShared.length} shared ${preview.keptShared.length === 1 ? 'mod stays' : 'mods stay'} installed because other modlists use ${preview.keptShared.length === 1 ? 'it' : 'them'}:`);
          preview.keptShared.slice(0, 8).forEach(mod => lines.push(`  • ${mod.name} (${mod.usedBy.join(', ')})`));
          if (preview.keptShared.length > 8) lines.push(`  • …and ${preview.keptShared.length - 8} more`);
        }
        lines.push('', 'Deleted files can\'t be recovered. The game server must be stopped.');
        if (!confirm(lines.join('\n'))) return;

        const result = await DELETE(`/api/modlists/${id}?deleteMods=true`);
        toast(escHtml(`Modlist deleted. ${result.deletedMods} ${result.deletedMods === 1 ? 'mod' : 'mods'} removed, ${fmtBytes(result.freedBytes)} freed${result.keptShared?.length ? `, ${result.keptShared.length} shared kept` : ''}.`));
      } catch (e) {
        modRemovalError(e);
      } finally {
        btn.disabled = false;
        loadModlists();
        loadInstalledMods();
      }
    };
  });
}

function renderModList(mods) {
  const container = document.getElementById('mod-list-container');
  if (!mods.length) {
    container.innerHTML = '<div class="text-muted text-center py-4">No mods installed.</div>';
    return;
  }
  const rows = mods.map(m => `
    <tr>
      <td>
        <div class="mod-name">${escHtml(m.name)}</div>
        ${m.workshopId
          ? `<a class="mod-id" href="https://steamcommunity.com/sharedfiles/filedetails/?id=${m.workshopId}" target="_blank" rel="noopener">
               <i class="fa fa-steam me-1" style="font-size:.75rem"></i>${m.workshopId}
             </a>`
          : '<span class="mod-id text-muted">local</span>'}
      </td>
      <td class="text-center">
        <div class="form-check form-switch d-flex justify-content-center mb-0">
          <input class="form-check-input" type="checkbox" data-mod-id="${m.id}" ${m.active ? 'checked' : ''} title="Enable/Disable" />
        </div>
      </td>
      <td class="text-end">
        <button class="btn btn-sm btn-outline-danger" data-del-mod="${m.id}" title="Remove mod">
          <i class="fa fa-trash"></i>
        </button>
      </td>
    </tr>`).join('');

  container.innerHTML = `
    <table class="mod-table">
      <thead><tr>
        <th>Name</th><th class="text-center" style="width:80px">Active</th><th style="width:60px"></th>
      </tr></thead>
      <tbody>${rows}</tbody>
    </table>`;

  // Toggle active
  container.querySelectorAll('[data-mod-id]').forEach(toggle => {
    toggle.addEventListener('change', async () => {
      try {
        await PUT(`/api/mods/${toggle.dataset.modId}`, { active: toggle.checked });
        toast(toggle.checked ? 'Mod enabled' : 'Mod disabled');
      } catch (e) { toast(e.message, 'error'); toggle.checked = !toggle.checked; }
    });
  });

  // Delete: preview size and modlist usage first, then delete files and only then the list entry.
  container.querySelectorAll('[data-del-mod]').forEach(btn => {
    btn.addEventListener('click', async () => {
      btn.disabled = true;
      try {
        const preview = await GET(`/api/mods/${btn.dataset.delMod}/removal-preview`);
        if (!confirm(`Delete ${preview.name}?\n\n${describeRemoval(preview.bytes, preview.usedByModlists)}`)) return;
        const result = await DELETE(`/api/mods/${btn.dataset.delMod}`);
        toast(escHtml(`${preview.name} deleted. ${fmtBytes(result.freedBytes)} freed.`));
      } catch (e) {
        modRemovalError(e);
      } finally {
        btn.disabled = false;
        loadInstalledMods();
      }
    });
  });
}

function showPresetPreview(mods, savedPath = '') {
  state.presetMods = mods;
  const panel = document.getElementById('preset-preview');
  panel.classList.remove('d-none');
  const presetName = document.getElementById('preset-name');
  if (presetName) presetName.textContent = savedPath ? `(${savedPath.split('/').pop()})` : '';
  const nameInput = document.getElementById('preset-save-name');
  if (nameInput && !nameInput.value) nameInput.value = `Modlist ${new Date().toLocaleDateString()}`;
  const list = document.getElementById('preset-mod-list');
  list.innerHTML = mods.map((m, i) => `
    <div class="preset-item">
      <input type="checkbox" class="form-check-input" id="pm${i}" data-workshop-id="${m.workshopId}" data-name="${escHtml(m.name)}" checked />
      <label for="pm${i}" class="flex-1" style="cursor:pointer">
        <span class="fw-500">${escHtml(m.name)}</span>
        <span class="text-muted ms-2 small">${m.workshopId}</span>
        <span class="badge ${m.installed ? 'bg-success' : 'bg-secondary'} ms-2">${m.installed ? 'Installed' : 'Missing'}</span>
      </label>
    </div>`).join('');

  document.getElementById('btn-preset-select-all').onclick = () => {
    list.querySelectorAll('input[type=checkbox]').forEach(cb => cb.checked = true);
  };

  // Requires a modlist name before saving — installing a preset without
  // naming it is exactly how a modlist used to go unsaved, so both save
  // paths (the explicit button and installing) funnel through this.
  async function saveCurrentModlist(selected) {
    const nameInput = document.getElementById('preset-save-name');
    const name = nameInput.value.trim();
    if (!name) {
      nameInput.focus();
      toast('Enter a name for this modlist before continuing', 'warning');
      return null;
    }
    const saved = await POST('/api/modlists', { name, mods: selected });
    loadModlists();
    return saved;
  }

  // Disabled for the duration of the request so a double-click (or a mis-tap on touch) can't fire a
  // second save while the first is still in flight — the backend now upserts by name too, but this
  // avoids the redundant round-trip and gives immediate feedback that the click registered.
  document.getElementById('btn-save-modlist').onclick = async () => {
    const selected = [...list.querySelectorAll('input:checked')].map(cb => ({
      workshopId: cb.dataset.workshopId,
      name: cb.dataset.name,
    }));
    if (!selected.length) { toast('No mods selected', 'warning'); return; }
    const btn = document.getElementById('btn-save-modlist');
    btn.disabled = true;
    try {
      const saved = await saveCurrentModlist(selected);
      if (saved) toast(`Modlist saved: ${saved.name}`);
    } catch (e) { toast(e.message, 'error'); }
    finally { btn.disabled = false; }
  };

  document.getElementById('btn-install-preset').onclick = async () => {
    const selected = [...list.querySelectorAll('input:checked')].map(cb => ({
      workshopId: cb.dataset.workshopId,
      name: cb.dataset.name,
    }));
    if (!selected.length) { toast('No mods selected', 'warning'); return; }
    const btn = document.getElementById('btn-install-preset');
    btn.disabled = true;
    try {
      const saved = await saveCurrentModlist(selected);
      if (!saved) return; // no name entered — user was prompted, don't install without saving
      const result = await POST('/api/mods/install-batch', { mods: selected });
      toast(escHtml(`Modlist saved: ${saved.name}. ${result.queued || result.alreadyQueued ? installQueuedMessage(result, 'Mods') : 'All selected mods are already installed.'}`));
      panel.classList.add('d-none');
      refreshModJobs();
    } catch (e) { handleSteamLoginRequired(e); }
    finally { btn.disabled = false; }
  };
}

// ════════════════════════════════════════════════════════════════════════════════
// FILE MANAGER
// ════════════════════════════════════════════════════════════════════════════════
async function loadFiles(dir, pushHistory = false, refresh = false) {
  const container = document.getElementById('file-list');
  container.innerHTML = '<div class="text-muted"><i class="fa fa-spinner fa-spin me-2"></i>Loading…</div>';
  try {
    const params = new URLSearchParams();
    if (dir) params.set('path', dir);
    if (refresh) params.set('refresh', 'true');
    const query = params.toString();
    const data = await GET('/api/files' + (query ? `?${query}` : ''));
    state.currentFilePath = data.path || '';
    state.fileItems = data.items || [];
    renderBreadcrumb(data.path || '', data.rootName || 'Arma 3 Server');
    renderCurrentFileView();
    if (pushHistory) {
      const route = data.path ? `#files/${encodeURIComponent(data.path)}` : '#files';
      if (location.hash !== route) history.pushState({ view: 'files', filePath: data.path || '' }, '', route);
    }
  } catch (e) {
    container.innerHTML = `<div class="text-danger">${e.message}</div>`;
  }

  // File upload
  document.getElementById('file-upload-input').onchange = async function () {
    await uploadFiles(this.files);
    this.value = '';
  };
  document.getElementById('btn-refresh-files').onclick = () => loadFiles(state.currentFilePath, false, true);
  initFileDropZone();
  initFileSearch();
}

let fileSearchDebounce = null;

function initFileSearch() {
  const input = document.getElementById('file-search-input');
  const results = document.getElementById('file-search-results');
  if (!input || input.dataset.ready === 'true') return;
  input.dataset.ready = 'true';

  const hideResults = () => { results.classList.add('d-none'); results.innerHTML = ''; };

  input.addEventListener('input', () => {
    clearTimeout(fileSearchDebounce);
    const q = input.value.trim();
    if (!q) { hideResults(); return; }
    fileSearchDebounce = setTimeout(async () => {
      try {
        const { items } = await GET(`/api/files/search?q=${encodeURIComponent(q)}`);
        renderFileSearchResults(items, results);
      } catch (e) { toast(e.message, 'error'); }
    }, 250);
  });

  input.addEventListener('keydown', e => {
    if (e.key === 'Escape') { input.value = ''; hideResults(); input.blur(); }
  });

  document.addEventListener('click', e => {
    if (!e.target.closest('#file-search-input') && !e.target.closest('#file-search-results')) hideResults();
  });
}

function renderFileSearchResults(items, container) {
  if (!items.length) {
    container.innerHTML = '<div class="file-search-empty text-muted">No matches</div>';
    container.classList.remove('d-none');
    return;
  }
  container.innerHTML = items.map(item => `
    <div class="file-search-result" data-path="${escAttr(item.path)}" data-is-dir="${item.isDir}">
      <i class="fa fa-${item.isDir ? 'folder' : getFileIcon(item.name)} me-2"></i>
      <span class="fsr-name">${escHtml(item.name)}</span>
      <span class="fsr-path text-muted">${escHtml(item.path)}</span>
    </div>
  `).join('');
  container.classList.remove('d-none');

  container.querySelectorAll('.file-search-result').forEach(el => {
    el.addEventListener('click', () => {
      const path = el.dataset.path;
      const isDir = el.dataset.isDir === 'true';
      document.getElementById('file-search-input').value = '';
      container.classList.add('d-none');
      container.innerHTML = '';
      if (isDir) loadFiles(path, true);
      else openFileEditor(path);
    });
  });
}

function renderCurrentFileView() {
  renderFileTable(state.fileItems, state.currentFilePath);
}

async function uploadFiles(files) {
  const fileList = [...files].filter(file => file && file.name);
  if (!fileList.length) return;

  const form = new FormData();
  fileList.forEach(file => form.append('files', file));

  try {
    const res = await fetch(apiUrl(`/api/files/upload?dir=${encodeURIComponent(state.currentFilePath || '')}`), {
      method: 'POST',
      body: form,
      credentials: API_BASE ? 'include' : 'same-origin',
    });
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
    toast(fileList.length === 1 ? `Uploaded ${fileList[0].name}` : `Uploaded ${fileList.length} files`);
    loadFiles(state.currentFilePath);
  } catch (e) {
    toast(e.message, 'error');
  }
}

function initFileDropZone() {
  const zone = document.getElementById('file-drop-zone');
  if (!zone || zone.dataset.ready === 'true') return;
  zone.dataset.ready = 'true';

  ['dragenter', 'dragover'].forEach(eventName => {
    zone.addEventListener(eventName, e => {
      e.preventDefault();
      e.stopPropagation();
      zone.classList.add('drag-over');
    });
  });

  ['dragleave', 'dragend'].forEach(eventName => {
    zone.addEventListener(eventName, e => {
      e.preventDefault();
      e.stopPropagation();
      zone.classList.remove('drag-over');
    });
  });

  zone.addEventListener('drop', async e => {
    e.preventDefault();
    e.stopPropagation();
    zone.classList.remove('drag-over');
    await uploadFiles(e.dataTransfer?.files || []);
  });
}

function renderBreadcrumb(relPath, rootName = 'Arma 3 Server') {
  const parts = String(relPath || '').replace(/\\/g, '/').split('/').filter(Boolean);
  const list  = document.getElementById('breadcrumb-list');
  const root = parts.length
    ? `<li class="breadcrumb-item"><a href="#" data-nav-path="">${escHtml(rootName)}</a></li>`
    : `<li class="breadcrumb-item active">${escHtml(rootName)}</li>`;
  list.innerHTML = root + parts.map((p, i) => {
    const pPath = parts.slice(0, i + 1).join('/');
    return i < parts.length - 1
      ? `<li class="breadcrumb-item"><a href="#" data-nav-path="${escAttr(pPath)}">${escHtml(p)}</a></li>`
      : `<li class="breadcrumb-item active">${escHtml(p)}</li>`;
  }).join('');

  list.querySelectorAll('[data-nav-path]').forEach(a => {
    a.addEventListener('click', e => { e.preventDefault(); loadFiles(a.dataset.navPath, true); });
  });
}

function sortFileItems(items) {
  const dir = state.fileSortDir === 'desc' ? -1 : 1;
  const key = state.fileSortKey;
  return [...items].sort((a, b) => {
    if (a.isDir !== b.isDir) return a.isDir ? -1 : 1; // folders always first, regardless of sort column
    let av, bv;
    if (key === 'size') { av = a.size; bv = b.size; }
    else if (key === 'created') { av = a.created || ''; bv = b.created || ''; }
    else if (key === 'mtime') { av = a.modified || ''; bv = b.modified || ''; }
    else { av = a.name.toLowerCase(); bv = b.name.toLowerCase(); }
    if (av < bv) return -1 * dir;
    if (av > bv) return 1 * dir;
    return 0;
  });
}

function renderFileTable(items, currentPath) {
  const container = document.getElementById('file-list');
  if (!items.length) { container.innerHTML = '<div class="text-muted py-2">Empty directory</div>'; return; }

  const columns = [
    { key: 'name', label: 'Name' },
    { key: 'created', label: 'Created' },
    { key: 'mtime', label: 'Modified' },
    { key: 'size', label: 'Size' },
  ];
  const arrow = (key) => state.fileSortKey === key ? `<span class="sort-arrow">${state.fileSortDir === 'desc' ? '▼' : '▲'}</span>` : '';
  const head = columns.map(c => `<th data-sort="${c.key}">${c.label}${arrow(c.key)}</th>`).join('') + '<th></th>';

  const rows = sortFileItems(items).map(item => {
    const icon = item.isDir ? 'folder' : getFileIcon(item.name);
    return `
      <tr class="file-item ${item.isDir ? 'is-dir' : ''}" data-path="${escAttr(item.path)}" data-is-dir="${item.isDir}">
        <td><i class="fa fa-${icon} fi-icon me-2"></i>${escHtml(item.name)}</td>
        <td>${fmtDate(item.created)}</td>
        <td>${fmtDate(item.modified)}</td>
        <td>${fmtBytes(item.size)}</td>
        <td class="fi-actions">
          ${!item.isDir
            ? `<button class="btn btn-sm btn-outline-secondary btn-icon" data-edit="${escAttr(item.path)}" title="Edit"><i class="fa fa-pen-to-square"></i></button>`
            : `<span class="btn btn-sm btn-icon fi-action-placeholder" aria-hidden="true"><i class="fa fa-pen-to-square"></i></span>`}
          ${!item.isDir
            ? `<a class="btn btn-sm btn-outline-secondary btn-icon" href="${escAttr(apiUrl('/api/files/download?path=' + encodeURIComponent(item.path)))}" download="${escAttr(item.name)}" title="Download"><i class="fa fa-download"></i></a>`
            : `<span class="btn btn-sm btn-icon fi-action-placeholder" aria-hidden="true"><i class="fa fa-download"></i></span>`}
          <button class="btn btn-sm btn-outline-secondary btn-icon" data-rename="${escAttr(item.path)}" data-name="${escAttr(item.name)}" title="Rename"><i class="fa fa-pencil"></i></button>
          <button class="btn btn-sm btn-outline-danger btn-icon" data-del="${escAttr(item.path)}" title="Delete"><i class="fa fa-trash"></i></button>
        </td>
      </tr>`;
  }).join('');

  container.innerHTML = `
    <div class="file-table-wrap">
      <table class="mod-table file-table">
        <colgroup><col><col class="file-date-col"><col class="file-date-col"><col class="file-size-col"><col class="file-actions-col"></colgroup>
        <thead><tr>${head}</tr></thead>
        <tbody>${rows}</tbody>
      </table>
    </div>`;

  container.querySelectorAll('th[data-sort]').forEach(th => {
    th.addEventListener('click', () => {
      const key = th.dataset.sort;
      if (state.fileSortKey === key) state.fileSortDir = state.fileSortDir === 'asc' ? 'desc' : 'asc';
      else { state.fileSortKey = key; state.fileSortDir = 'asc'; }
      renderFileTable(items, currentPath);
    });
  });

  container.querySelectorAll('tr.file-item.is-dir').forEach(el => {
    el.addEventListener('click', e => {
      if (!e.target.closest('.fi-actions')) loadFiles(el.dataset.path, true);
    });
  });

  container.querySelectorAll('[data-edit]').forEach(btn => {
    btn.addEventListener('click', e => { e.stopPropagation(); openFileEditor(btn.dataset.edit); });
  });

  container.querySelectorAll('[data-rename]').forEach(btn => {
    btn.addEventListener('click', async e => {
      e.stopPropagation();
      const oldName = btn.dataset.name;
      const newName = window.prompt('Rename to:', oldName);
      if (!newName || newName === oldName) return;
      try {
        await PUT('/api/files/rename', { path: btn.dataset.rename, newName });
        toast('Renamed to ' + newName);
        loadFiles(currentPath);
      } catch (e2) { toast(e2.message, 'error'); }
    });
  });

  container.querySelectorAll('[data-del]').forEach(btn => {
    btn.addEventListener('click', async e => {
      e.stopPropagation();
      if (!confirm(`Delete "${btn.dataset.del.split('/').pop()}"?`)) return;
      try {
        await DELETE(`/api/files?path=${encodeURIComponent(btn.dataset.del)}`);
        toast('Deleted');
        loadFiles(currentPath);
      } catch (e2) { toast(e2.message, 'error'); }
    });
  });
}

let fileCodeEditor = null;
let configCodeEditor = null;
let syntaxEditorModule = null;

async function mountCodeEditor(hostId, value, filename) {
  syntaxEditorModule ??= await import('./syntax-editor.js');
  return syntaxEditorModule.mountSyntaxEditor(document.getElementById(hostId), value, filename);
}

function closeFileEditor() {
  document.getElementById('file-editor-panel').classList.add('d-none');
  fileCodeEditor?.destroy();
  fileCodeEditor = null;
}

async function openFileEditor(filePath) {
  const panel = document.getElementById('file-editor-panel');
  try {
    const { content } = await GET(`/api/files/content?path=${encodeURIComponent(filePath)}`);
    const filename = filePath.split('/').pop();
    document.getElementById('editor-filename').textContent = filename;
    panel.classList.remove('d-none');
    fileCodeEditor?.destroy();
    fileCodeEditor = await mountCodeEditor('file-editor', content, filename);
    fileCodeEditor.focus();

    const saveFile = () => PUT('/api/files/content', { path: filePath, content: fileCodeEditor.getValue() });

    document.getElementById('btn-save-file').onclick = async () => {
      try {
        await saveFile();
        toast('File saved');
      } catch (e) { toast(e.message, 'error'); }
    };
    document.getElementById('btn-save-close-file').onclick = async () => {
      try {
        await saveFile();
        toast('File saved');
        closeFileEditor();
      } catch (e) { toast(e.message, 'error'); }
    };
    document.getElementById('btn-close-file').onclick = () => closeFileEditor();
  } catch (e) { toast(e.message, 'error'); }
}

function getFileIcon(name) {
  const ext = name.split('.').pop().toLowerCase();
  const icons = { pbo: 'box-archive', cfg: 'gear', txt: 'file-lines', log: 'file-lines',
    json: 'file-code', sqf: 'file-code', hpp: 'file-code', cpp: 'file-code',
    zip: 'file-zipper', sh: 'scroll', html: 'file-code' };
  return icons[ext] || 'file';
}

// ════════════════════════════════════════════════════════════════════════════════
// CONFIG EDITOR
// ════════════════════════════════════════════════════════════════════════════════
async function loadConfig(file) {
  state.currentConfig = file;
  loadStartupSettings();
  try {
    const { content } = await GET(`/api/config?file=${encodeURIComponent(file)}`);
    configCodeEditor?.destroy();
    configCodeEditor = await mountCodeEditor('config-editor', content, file);
  } catch (e) { toast(e.message, 'error'); }

  // Tab switching
  document.querySelectorAll('[data-config]').forEach(tab => {
    tab.onclick = e => {
      e.preventDefault();
      document.querySelectorAll('[data-config]').forEach(t => t.classList.remove('active'));
      tab.classList.add('active');
      loadConfig(tab.dataset.config);
    };
  });

  document.getElementById('btn-save-config').onclick = async () => {
    try {
      await PUT('/api/config', { file: state.currentConfig, content: configCodeEditor.getValue() });
      toast('Config saved');
    } catch (e) { toast(e.message, 'error'); }
  };
}

// ════════════════════════════════════════════════════════════════════════════════
// LOGS
// ════════════════════════════════════════════════════════════════════════════════
async function loadStartupSettings() {
  const command = document.getElementById('startup-command');
  if (!command) return;
  try {
    const { settings, command: startupCommand, cpus } = await GET('/api/startup');
    fillStartupForm(settings, cpus);
    command.textContent = startupCommand;
    await refreshHeadlessClientStatus();
  } catch (e) {
    command.textContent = 'Error loading startup settings: ' + e.message;
  }

  document.getElementById('btn-save-startup').onclick = async () => {
    try {
      const { settings, command: startupCommand, cpus } = await PUT('/api/startup', readStartupForm());
      fillStartupForm(settings, cpus);
      document.getElementById('startup-command').textContent = startupCommand;
      await refreshHeadlessClientStatus();
      toast('Startup settings saved');
    } catch (e) { toast(e.message, 'error'); }
  };

  document.getElementById('btn-copy-startup-command').onclick = async () => {
    try {
      await copyText(document.getElementById('startup-command').textContent);
      toast('Startup command copied');
    } catch {
      toast('Could not copy command', 'warning');
    }
  };

  document.getElementById('btn-refresh-missions').onclick = loadMissions;
  document.getElementById('startup-headless').oninput = () => renderHeadlessClientStatus(latestHeadlessStatus);
  document.getElementById('btn-apply-mission').onclick = async () => {
    const select = document.getElementById('startup-mission');
    if (!select.value) return toast('Select a mission first', 'warning');
    try {
      await PUT('/api/startup/mission', { template: select.value });
      toast('Startup mission updated');
      if (state.currentConfig === 'server.cfg') await loadConfig('server.cfg');
    } catch (e) { toast(e.message, 'error'); }
  };
  await loadMissions();

}

let headlessStatusTimer = null;
let latestHeadlessStatus = { running: false, headlessClientPids: [] };

function startHeadlessStatusPolling() {
  if (headlessStatusTimer) return;
  headlessStatusTimer = window.setInterval(() => {
    if (state.view === 'config') refreshHeadlessClientStatus();
  }, 5_000);
}

async function refreshHeadlessClientStatus() {
  try {
    latestHeadlessStatus = await GET('/api/server/status');
  } catch {
    latestHeadlessStatus = { running: false, headlessClientPids: [] };
  }
  renderHeadlessClientStatus(latestHeadlessStatus);
}

function renderHeadlessClientStatus(status) {
  const input = document.getElementById('startup-headless');
  const warning = document.getElementById('startup-headless-warning');
  const output = document.getElementById('startup-headless-status');
  if (!input || !warning || !output) return;
  const summary = headlessClientSummary(input.value, status?.headlessClientPids);
  warning.classList.toggle('d-none', summary.desired === 0);
  output.textContent = summary.desired === 0
    ? 'HC disabled'
    : status?.running ? summary.text : `HC configured: ${summary.desired} · starts with server`;
  output.className = `hc-process-status ${summary.desired === 0 || !status?.running ? 'is-idle' : summary.active === summary.desired ? 'is-ready' : 'is-warning'}`;
}

async function loadMissions() {
  const select = document.getElementById('startup-mission');
  if (!select) return;
  try {
    const { selected, missions } = await GET('/api/missions');
    select.innerHTML = '<option value="">Select a mission from mpmissions</option>' + missions.map(mission =>
      `<option value="${escAttr(mission.template)}">${escHtml(mission.template)}${mission.packed ? ' (PBO)' : ''}</option>`).join('');
    select.value = selected || '';
  } catch (e) { toast(e.message, 'error'); }
}

async function downloadCreatorDlcs(btn) {
  if (btn.disabled) return;
  if (!confirm('Download Creator DLC server files with SteamCMD? The task will use the Steam account already linked in SteamCMD.')) return;
  btn.disabled = true;
  try {
    toast('Starting Creator DLC download...', 'warning');
    const res = await POST('/api/server/download-creator-dlcs');
    const extra = Array.isArray(res.configuredDlcAppIds) && res.configuredDlcAppIds.length
      ? ` Extra App IDs: ${res.configuredDlcAppIds.join(', ')}`
      : '';
    toast(`Creator DLC download started.${extra}`, 'success');
    loadView('logs');
    setTimeout(loadCreatorDlcs, 2000);
  } catch (e) {
    handleSteamLoginRequired(e);
  } finally {
    btn.disabled = false;
  }
}

function fillStartupForm(s, cpus) {
  setVal('startup-binary', s.serverBinary);
  setVal('startup-ip', s.ip);
  setVal('startup-port', s.port);
  setVal('startup-profiles', s.profilesDir);
  setVal('startup-max-players', s.maxPlayers ?? '');
  setVal('startup-password', s.serverPassword || '');
  setVal('startup-extra', s.extraParams || '');
  setVal('startup-server-mods', s.serverMods || '');
  setVal('startup-optional-mods', s.optionalClientMods || '');
  setVal('startup-extra-ports', (s.extraPorts || []).join(','));
  setVal('startup-headless', s.headlessClients || 0);
  setVal('startup-steam-flags', s.steamCmdFlags || '');
  setChecked('startup-auto-update', s.automaticUpdates);
  setChecked('startup-lowercase', s.lowerCaseMods);
  setChecked('startup-validate', s.validateServerFiles);
  setChecked('startup-disable-battleye', s.disableBattleEye);
  setVal('startup-idle-fps', s.idleFpsLimit ?? '');
  renderCpuPicker(cpus, s.cpuAffinity, s.cpuMainThreadAffinity);
}

// -cpuAffinity / -cpuMainThreadAffinity are hex masks; the form shows them as core checkboxes and a core list.
function renderCpuPicker(cpus, affinityMask, mainMask) {
  const container = document.getElementById('startup-cpu-cores');
  if (!container) return;
  const allowed = cpus?.allowedCores || [];
  const selected = coresFromMask(affinityMask);
  const cores = [...new Set([...allowed, ...selected])].sort((a, b) => a - b);
  container.replaceChildren(...cores.map(core => {
    const label = document.createElement('label');
    label.className = 'cpu-core';
    const input = document.createElement('input');
    input.type = 'checkbox';
    input.value = String(core);
    input.checked = selected.includes(core);
    const text = document.createElement('span');
    text.textContent = String(core);
    if (allowed.length && !allowed.includes(core)) {
      label.classList.add('unavailable');
      label.title = 'This server cannot run on this core; untick it';
    }
    label.append(input, text);
    return label;
  }));
  container.onchange = () => renderMainCoreOptions(container.dataset.mainMask || '');
  container.dataset.mainMask = mainMask || '';
  const help = document.getElementById('startup-cpu-help');
  if (help) {
    help.textContent = allowed.length
      ? `This server can use ${allowed.length} ${allowed.length === 1 ? 'core' : 'cores'} (${allowed[0]}–${allowed[allowed.length - 1]}). Leave every core unticked to let Arma use them all; ticking cores adds -cpuAffinity.`
      : 'Leave every core unticked to let Arma use them all. Ticking cores adds -cpuAffinity.';
  }
  renderMainCoreOptions(mainMask || '');
}

function selectedCpuCores() {
  return [...document.querySelectorAll('#startup-cpu-cores input:checked')].map(input => Number(input.value));
}

function renderMainCoreOptions(preferredMask) {
  const select = document.getElementById('startup-main-core');
  if (!select) return;
  const current = select.value || preferredMask;
  const picked = selectedCpuCores();
  const candidates = picked.length
    ? picked
    : [...document.querySelectorAll('#startup-cpu-cores input')].map(input => Number(input.value));
  const options = [['', 'Not pinned'], ...candidates.map(core => [maskFromCores([core]), `Core ${core}`])];
  // A several-core mask set outside the form stays selectable so saving does not silently drop it. A single
  // core that is no longer ticked above falls back to "Not pinned" instead.
  if (coresFromMask(current).length > 1 && !options.some(([value]) => value === current)) options.push([current, `Custom (${current})`]);
  select.replaceChildren(...options.map(([value, text]) => {
    const option = document.createElement('option');
    option.value = value;
    option.textContent = text;
    return option;
  }));
  select.value = options.some(([value]) => value === current) ? current : '';
  document.getElementById('startup-cpu-cores').dataset.mainMask = select.value;
}

function readStartupForm() {
  const toInt  = (id, fallback = 0) => { const n = parseInt(getVal(id), 10); return isNaN(n) ? fallback : n; };
  const toIntN = (id)               => { const n = parseInt(getVal(id), 10); return isNaN(n) ? null : n; };
  return {
    serverBinary       : getVal('startup-binary'),
    ip                 : getVal('startup-ip'),
    port               : toInt('startup-port', 2302),
    profilesDir        : getVal('startup-profiles'),
    serverCfg          : '',   // empty → backend fills from detected paths
    basicCfg           : '',
    maxPlayers         : toIntN('startup-max-players'),
    serverPassword     : getVal('startup-password'),
    extraParams        : getVal('startup-extra'),
    serverMods         : getVal('startup-server-mods'),
    optionalClientMods : getVal('startup-optional-mods'),
    extraPorts         : getVal('startup-extra-ports').split(',').map(s => parseInt(s.trim(), 10)).filter(n => !isNaN(n) && n > 0),
    headlessClients    : toInt('startup-headless', 0),
    steamCmdFlags      : getVal('startup-steam-flags'),
    automaticUpdates   : getChecked('startup-auto-update'),
    lowerCaseMods      : getChecked('startup-lowercase'),
    validateServerFiles: getChecked('startup-validate'),
    disableBattleEye   : getChecked('startup-disable-battleye'),
    idleFpsLimit       : toIntN('startup-idle-fps'),
    cpuAffinity        : maskFromCores(selectedCpuCores()),
    cpuMainThreadAffinity: getVal('startup-main-core'),
  };
}

function setVal(id, value) { const el = document.getElementById(id); if (el) el.value = value ?? ''; }
function getVal(id) { return document.getElementById(id)?.value ?? ''; }
function setChecked(id, value) { const el = document.getElementById(id); if (el) el.checked = !!value; }
function getChecked(id) { return !!document.getElementById(id)?.checked; }

// ─── Server Logs workspace ───────────────────────────────────────────────────
let logWorkspaceInitialized = false;
let activeLogPanel = 'live';
let logSessions = [];
let logSessionsCursor = null;
let playerConnectionsCursor = null;
let selectedLogSession = null;
let pendingLogSession = null;
let playerActivityTimer = null;
let playerHistoryAbort = null;
let sessionHistoryAbort = null;
let playerDetailModal = null;
let playerSearchTimer = null;
let playerTrackingAvailableFields = new Set();

function initLogWorkspace() {
  if (logWorkspaceInitialized) return;
  logWorkspaceInitialized = true;
  const tabs = [...document.querySelectorAll('[data-log-panel]')];
  tabs.forEach(button => {
    button.addEventListener('click', () => selectLogPanel(button.dataset.logPanel));
    button.addEventListener('keydown', event => {
      const current = tabs.indexOf(button);
      const target = event.key === 'Home' ? 0
        : event.key === 'End' ? tabs.length - 1
        : event.key === 'ArrowRight' ? (current + 1) % tabs.length
        : event.key === 'ArrowLeft' ? (current - 1 + tabs.length) % tabs.length
        : -1;
      if (target < 0) return;
      event.preventDefault();
      tabs[target].focus();
      selectLogPanel(tabs[target].dataset.logPanel);
    });
  });
  document.getElementById('btn-refresh-player-activity').onclick = () => loadPlayerActivity(false);
  document.getElementById('btn-refresh-log-sessions').onclick = () => loadLogSessions(false);
  document.getElementById('btn-load-more-sessions').onclick = () => loadLogSessions(true);
  document.getElementById('btn-load-more-players').onclick = () => loadPlayerActivity(true);
  document.getElementById('player-session-select').onchange = event => {
    selectedLogSession = event.target.value || null;
    loadPlayerActivity(false);
  };
  document.getElementById('player-outcome-filter').onchange = () => loadPlayerActivity(false);
  document.getElementById('player-reason-filter').onchange = () => loadPlayerActivity(false);
  document.getElementById('player-search').oninput = () => {
    window.clearTimeout(playerSearchTimer);
    playerSearchTimer = window.setTimeout(() => loadPlayerActivity(false), 300);
  };
  playerDetailModal = new bootstrap.Modal(document.getElementById('player-detail-modal'));
}

function selectLogPanel(panel) {
  activeLogPanel = ['live', 'players', 'sessions'].includes(panel) ? panel : 'live';
  document.querySelectorAll('[data-log-panel]').forEach(button => {
    const active = button.dataset.logPanel === activeLogPanel;
    button.classList.toggle('active', active);
    button.setAttribute('aria-selected', String(active));
    button.tabIndex = active ? 0 : -1;
  });
  document.querySelectorAll('[data-log-panel-content]').forEach(content => {
    const active = content.dataset.logPanelContent === activeLogPanel;
    content.classList.toggle('d-none', !active);
    content.hidden = !active;
  });
  if (state.view !== 'logs') return;
  if (activeLogPanel === 'players') {
    stopLogStream('Paused', 'secondary');
    if (!logSessions.length) loadLogSessions(false, true);
    else loadPlayerActivity(false);
    startPlayerActivityPolling();
  } else {
    stopPlayerActivityPolling();
    if (activeLogPanel === 'sessions') {
      stopLogStream('Paused', 'secondary');
      loadLogSessions(false);
    } else {
      scheduleLogRender(document.getElementById('log-output'), true);
      activateLiveConsole();
    }
  }
}

function startPlayerActivityPolling() {
  stopPlayerActivityPolling();
  playerActivityTimer = window.setInterval(() => {
    if (state.view === 'logs' && activeLogPanel === 'players') loadPlayerActivity(false, true);
  }, 5_000);
}

function stopPlayerActivityPolling() {
  if (playerActivityTimer) window.clearInterval(playerActivityTimer);
  playerActivityTimer = null;
}

function cancelPlayerHistoryRequests() {
  playerHistoryAbort?.abort();
  sessionHistoryAbort?.abort();
  playerHistoryAbort = null;
  sessionHistoryAbort = null;
}

async function getJsonWithSignal(url, signal) {
  const response = await fetch(apiUrl(url), { credentials: API_BASE ? 'include' : 'same-origin', signal });
  const data = await response.json().catch(() => ({}));
  if (!response.ok) throw new Error(data.error || `HTTP ${response.status}`);
  return data;
}

async function refreshPlayerTrackingStatus() {
  const chip = document.getElementById('player-tracking-status');
  try {
    const status = await GET('/api/server/status');
    const tracking = status.playerTracking || {};
    playerTrackingAvailableFields = new Set(tracking.availableFields || []);
    const full = tracking.mode === 'full';
    const enriched = tracking.profile === 'battleye_enriched';
    chip.className = `tracking-chip ${full ? 'tracking-full' : 'tracking-partial'}`;
    chip.replaceChildren();
    const icon = document.createElement('i');
    icon.className = `fa ${full ? 'fa-shield-check' : 'fa-triangle-exclamation'}`;
    const label = full ? (enriched ? ' Enriched tracking' : ' Identity tracking') : ' Partial tracking';
    chip.append(icon, document.createTextNode(label));
    chip.title = tracking.lastError || `Sources: ${(tracking.sources || []).join(', ')}`;
  } catch {
    chip.className = 'tracking-chip tracking-partial';
    chip.textContent = 'Tracking unavailable';
  }
}

async function loadLogSessions(append = false, thenPlayers = false) {
  if (!append) {
    sessionHistoryAbort?.abort();
    sessionHistoryAbort = new AbortController();
    logSessionsCursor = null;
  }
  const signal = sessionHistoryAbort?.signal;
  const query = new URLSearchParams({ limit: '25' });
  if (append && logSessionsCursor) query.set('cursor', logSessionsCursor);
  const body = document.getElementById('log-sessions-body');
  if (!append) body.replaceChildren(tableMessage(8, 'Loading sessions…'));
  try {
    const page = await getJsonWithSignal(`/api/sessions?${query}`, signal);
    if (signal?.aborted) return;
    logSessions = append ? [...logSessions, ...page.items] : page.items;
    logSessionsCursor = page.nextCursor;
    renderLogSessions();
    updatePlayerSessionSelect();
    document.getElementById('btn-load-more-sessions').classList.toggle('d-none', !logSessionsCursor);
    if (thenPlayers || activeLogPanel === 'players') loadPlayerActivity(false);
  } catch (error) {
    if (error.name !== 'AbortError') body.replaceChildren(tableMessage(8, `Could not load sessions: ${error.message}`, 'text-danger'));
  }
}

function updatePlayerSessionSelect() {
  const select = document.getElementById('player-session-select');
  const requested = pendingLogSession;
  pendingLogSession = null;
  if (requested && logSessions.some(session => session.runId === requested)) selectedLogSession = requested;
  if (!selectedLogSession || !logSessions.some(session => session.runId === selectedLogSession))
    selectedLogSession = logSessions.find(session => !session.endedAt)?.runId || logSessions[0]?.runId || null;
  select.replaceChildren();
  logSessions.forEach(session => {
    const option = document.createElement('option');
    option.value = session.runId;
    option.textContent = `${session.endedAt ? '' : '● LIVE · '}${fmtDate(session.startedAt)} · ${session.runId.slice(0, 8)}`;
    option.selected = session.runId === selectedLogSession;
    select.appendChild(option);
  });
  if (!logSessions.length) {
    const option = document.createElement('option');
    option.textContent = 'No sessions recorded';
    select.appendChild(option);
  }
}

function renderLogSessions() {
  const body = document.getElementById('log-sessions-body');
  body.replaceChildren();
  if (!logSessions.length) {
    body.appendChild(tableMessage(8, 'No sessions recorded yet.'));
    return;
  }
  logSessions.forEach(session => {
    const row = document.createElement('tr');
    const end = session.endedAt ? new Date(session.endedAt).getTime() : Date.now();
    appendCell(row, fmtDate(session.startedAt));
    appendCell(row, formatDuration(end - new Date(session.startedAt).getTime()));
    const status = document.createElement('td');
    status.appendChild(outcomeBadge(session.endedAt ? session.endReason : 'live', session.endedAt ? 'pending' : 'successful'));
    row.appendChild(status);
    appendCell(row, session.uniquePlayers);
    appendCell(row, session.successful);
    appendCell(row, session.rejected, session.rejected ? 'text-danger' : '');
    appendCell(row, session.removed, session.removed ? 'text-warning' : '');
    const action = document.createElement('td');
    action.className = 'text-end';
    const button = document.createElement('button');
    button.className = 'btn btn-sm btn-outline-primary';
    button.title = 'Inspect player activity';
    button.innerHTML = '<i class="fa fa-arrow-right"></i>';
    button.onclick = () => { selectedLogSession = session.runId; updatePlayerSessionSelect(); selectLogPanel('players'); };
    action.appendChild(button);
    row.appendChild(action);
    body.appendChild(row);
  });
}

async function loadPlayerActivity(append = false, quiet = false) {
  if (!selectedLogSession) return;
  if (!append) {
    playerHistoryAbort?.abort();
    playerHistoryAbort = new AbortController();
    playerConnectionsCursor = null;
  }
  const signal = playerHistoryAbort?.signal;
  const outcome = document.getElementById('player-outcome-filter').value;
  const reason = document.getElementById('player-reason-filter').value;
  const search = document.getElementById('player-search').value.trim();
  const query = buildPlayerQuery({ runId: selectedLogSession, outcome, reasonCode: reason, search, cursor: append ? playerConnectionsCursor : null });
  const body = document.getElementById('player-activity-body');
  if (!append && !quiet) body.replaceChildren(tableMessage(6, 'Loading player activity…'));
  try {
    const [page, session] = await Promise.all([
      getJsonWithSignal(`/api/player-connections?${query}`, signal),
      getJsonWithSignal(`/api/sessions/${encodeURIComponent(selectedLogSession)}`, signal),
    ]);
    if (signal?.aborted) return;
    playerConnectionsCursor = page.nextCursor;
    renderPlayerConnections(page.items, append);
    document.getElementById('btn-load-more-players').classList.toggle('d-none', !playerConnectionsCursor);
    const index = logSessions.findIndex(item => item.runId === session.runId);
    if (index >= 0) logSessions[index] = session;
    renderSessionStats(session);
    refreshPlayerTrackingStatus();
  } catch (error) {
    if (error.name !== 'AbortError' && !quiet) body.replaceChildren(tableMessage(6, `Could not load activity: ${error.message}`, 'text-danger'));
  }
}

function renderSessionStats(session) {
  setText('player-stat-success', session?.successful ?? 0);
  setText('player-stat-rejected', session?.rejected ?? 0);
  setText('player-stat-removed', session?.removed ?? 0);
  setText('player-stat-unique', session?.uniquePlayers ?? 0);
}

function renderPlayerConnections(items, append) {
  const body = document.getElementById('player-activity-body');
  if (!append) body.replaceChildren();
  if (!items.length && !append) {
    body.appendChild(tableMessage(6, 'No matching player activity for this session.'));
    return;
  }
  items.forEach(connection => {
    const row = document.createElement('tr');
    row.className = `outcome-${connection.outcome}`;
    appendCell(row, new Date(connection.firstSeenAt).toLocaleTimeString());
    const player = document.createElement('td');
    const name = document.createElement('span');
    name.className = 'activity-player-name';
    name.textContent = connection.name || 'Unidentified player';
    const meta = document.createElement('span');
    meta.className = 'activity-player-meta';
    meta.textContent = connection.ip || 'IP unavailable';
    player.append(name, meta);
    row.appendChild(player);
    const identity = document.createElement('td');
    identity.className = 'activity-identity';
    identity.textContent = connectionIdentity(connection);
    row.appendChild(identity);
    const outcome = document.createElement('td');
    outcome.appendChild(outcomeBadge(connection.outcome));
    row.appendChild(outcome);
    const reason = document.createElement('td');
    const code = document.createElement('span');
    code.className = 'reason-code';
    code.textContent = friendlyReason(connection.reasonCode);
    const detail = document.createElement('span');
    detail.className = 'reason-text';
    detail.textContent = connection.reasonText || 'No additional reason supplied';
    reason.append(code, detail);
    row.appendChild(reason);
    const action = document.createElement('td');
    action.className = 'text-end';
    const button = document.createElement('button');
    button.className = 'btn btn-sm btn-outline-secondary';
    button.innerHTML = '<i class="fa fa-magnifying-glass-plus"></i>';
    button.title = 'View evidence';
    button.onclick = () => openPlayerDetail(connection);
    action.appendChild(button);
    row.appendChild(action);
    body.appendChild(row);
  });
}

async function openPlayerDetail(connection) {
  const body = document.getElementById('player-detail-body');
  document.getElementById('player-detail-title').textContent = connection.name || 'Unidentified player';
  body.replaceChildren();
  const grid = document.createElement('div');
  grid.className = 'player-detail-grid';
  [['Outcome', 'outcome', connection.outcome], ['IP address', 'ip', connection.ip], ['BattlEye GUID', 'battlEyeGuid', connection.battlEyeGuid], ['Steam UID', 'steamUid', connection.steamUid], ['Network ID', 'networkId', connection.networkId], ['Confidence', 'confidence', connection.confidence]].forEach(([label, key, value]) => {
    const field = document.createElement('div');
    field.className = 'player-detail-field';
    const caption = document.createElement('span'); caption.textContent = label;
    const strong = document.createElement('strong'); strong.textContent = trackingFieldValue(key, value, playerTrackingAvailableFields);
    field.append(caption, strong); grid.appendChild(field);
  });
  body.appendChild(grid);
  const loading = document.createElement('p'); loading.className = 'text-muted'; loading.textContent = 'Loading evidence…'; body.appendChild(loading);
  playerDetailModal.show();
  try {
    const events = await GET(`/api/player-connections/${connection.id}/events`);
    loading.remove();
    if (!events.length) { const empty = document.createElement('p'); empty.className = 'text-muted'; empty.textContent = 'No evidence events recorded.'; body.appendChild(empty); }
    events.forEach(event => body.appendChild(renderPlayerEvent(event)));
  } catch (error) { loading.textContent = `Could not load evidence: ${error.message}`; loading.className = 'text-danger'; }
}

function renderPlayerEvent(event) {
  const wrapper = document.createElement('div'); wrapper.className = 'player-event';
  const head = document.createElement('div'); head.className = 'player-event-head';
  const kind = document.createElement('span'); kind.className = 'player-event-kind'; kind.textContent = `${event.kind} · ${event.source}`;
  const time = document.createElement('span'); time.className = 'player-event-time'; time.textContent = fmtDate(event.occurredAt);
  head.append(kind, time); wrapper.appendChild(head);
  if (event.reasonText || event.reasonCode) { const reason = document.createElement('div'); reason.className = 'small mt-1'; reason.textContent = `${friendlyReason(event.reasonCode)}${event.reasonText ? ` — ${event.reasonText}` : ''}`; wrapper.appendChild(reason); }
  const evidence = document.createElement('pre'); evidence.textContent = event.rawText; wrapper.appendChild(evidence);
  return wrapper;
}

function outcomeBadge(label, style = label) {
  const badge = document.createElement('span');
  badge.className = `outcome-badge outcome-${style}`;
  badge.textContent = label;
  return badge;
}

function appendCell(row, value, className = '') {
  const cell = document.createElement('td');
  cell.className = className;
  cell.textContent = value ?? '—';
  row.appendChild(cell);
}

function tableMessage(colspan, message, className = 'text-muted') {
  const row = document.createElement('tr');
  const cell = document.createElement('td');
  cell.colSpan = colspan;
  cell.className = className;
  cell.textContent = message;
  row.appendChild(cell);
  return row;
}

// ─── log SSE state ────────────────────────────────────────────────────────────
const logConnections = new LogConnectionGate();
const logBuffer = new CircularLogBuffer(LOG_BUFFER_LIMIT);
const LOG_STALE_AFTER_MS = 40_000;
const LOG_RENDER_INTERVAL_MS = 50;
let logCursor = 0;
let logLastActivity = 0;
let logWatchdog = null;
let logRenderFrame = null;
let logRenderTimer = null;
let logLastRenderAt = 0;
let logUnseenCount = 0;
let logGapRecovery = false;
let logAuthCheckPending = false;
let logConsoleInitialized = false;
let logHistoryLoaded = false;
let logStickToBottom = false;
let logMaxLineChars = 100;

function setLogStreamStatus(label, style) {
  const status = document.getElementById('log-stream-status');
  if (!status) return;
  status.textContent = label;
  status.className = `badge text-bg-${style}`;
}

function clearLogWatchdog() {
  if (logWatchdog) window.clearInterval(logWatchdog);
  logWatchdog = null;
}

function cancelPendingLogRender() {
  if (logRenderTimer) window.clearTimeout(logRenderTimer);
  if (logRenderFrame) window.cancelAnimationFrame(logRenderFrame);
  logRenderTimer = null;
  logRenderFrame = null;
}

function stopLogStream(label = 'Paused', style = 'secondary') {
  logConnections.stop();
  clearLogWatchdog();
  cancelPendingLogRender();
  setLogStreamStatus(label, style);
}

async function loadLogs() {
  initLogWorkspace();
  initVirtualLogConsole();
  refreshPlayerTrackingStatus();
  loadLogSessions(false, activeLogPanel === 'players');
  selectLogPanel(pendingLogSession ? 'players' : activeLogPanel);
}

function initVirtualLogConsole() {
  if (logConsoleInitialized) return;
  logConsoleInitialized = true;
  const out = document.getElementById('log-output');
  document.getElementById('btn-clear-logs').onclick = () => {
    logBuffer.clear({ preserveCursor: true });
    logMaxLineChars = 100;
    logUnseenCount = 0;
    updateNewLogCount();
    scheduleLogRender(out, true);
  };
  document.getElementById('log-new-lines').onclick = () => scrollLogsToLive(out);
  out.onscroll = () => {
    if (isNearLogBottom(out)) {
      logUnseenCount = 0;
      updateNewLogCount();
    }
    scheduleLogRender(out, true);
  };
  scheduleLogRender(out, true);
}

async function activateLiveConsole() {
  if (!shouldStreamLogs(state.view, activeLogPanel, document.hidden)) {
    if (state.view === 'logs' && activeLogPanel === 'live' && document.hidden) stopLogStream('Paused', 'secondary');
    return;
  }
  const out = document.getElementById('log-output');
  if (logConnections.hasSource) return;

  const generation = logConnections.begin();
  clearLogWatchdog();
  setLogStreamStatus('Connecting', 'secondary');
  if (!logHistoryLoaded) {
    hideLogNotice();
    try {
      const entries = await GET('/api/logs?limit=500');
      if (!logConnections.isCurrent(generation) || !shouldStreamLogs(state.view, activeLogPanel, document.hidden)) return;
      logBuffer.clear();
      logCursor = 0;
      ingestLogEntries(out, entries, true);
    } catch (error) {
      if (logConnections.isCurrent(generation)) showLogNotice('Could not load log history: ' + error.message, 'danger');
    } finally {
      if (logConnections.isCurrent(generation)) logHistoryLoaded = true;
    }
  }
  if (logConnections.isCurrent(generation) && shouldStreamLogs(state.view, activeLogPanel, document.hidden))
    startLogStream(out, generation);
}

function startLogStream(out, generation) {
  setLogStreamStatus('Connecting', 'secondary');
  const url = apiUrl(`/api/logs/stream?since=${logCursor}&batch=1`);
  const source = new EventSource(url, { withCredentials: true });
  if (!logConnections.attach(generation, source)) return;
  logLastActivity = Date.now();

  source.onopen = () => {
    if (!logConnections.owns(generation, source)) return;
    touchLogStream();
    setLogStreamStatus('Live', 'success');
  };

  source.onmessage = e => {
    if (!logConnections.owns(generation, source)) return;
    touchLogStream();
    try {
      ingestLogEntries(out, [JSON.parse(e.data)]);
    } catch { showLogNotice('A malformed log event was ignored.', 'warning'); }
  };

  source.addEventListener('logs', e => {
    if (!logConnections.owns(generation, source)) return;
    touchLogStream();
    try {
      const payload = JSON.parse(e.data);
      if (!Array.isArray(payload?.entries)) throw new Error('entries missing');
      ingestLogEntries(out, payload.entries);
    } catch { showLogNotice('A malformed log batch was ignored.', 'warning'); }
  });

  source.addEventListener('status', e => {
    if (!logConnections.owns(generation, source)) return;
    touchLogStream();
    try {
      updateServerStatus(JSON.parse(e.data));
    } catch { /* ignore */ }
  });

  source.addEventListener('heartbeat', () => {
    if (!logConnections.owns(generation, source)) return;
    touchLogStream();
    setLogStreamStatus('Live', 'success');
  });

  source.addEventListener('gap', e => {
    if (!logConnections.owns(generation, source)) return;
    touchLogStream();
    try { recoverFromLogGap(out, JSON.parse(e.data), generation, source); }
    catch { showLogNotice('The server reported an unreadable log gap.', 'warning'); }
  });

  source.onerror = () => {
    if (!logConnections.owns(generation, source)) return;
    setLogStreamStatus(navigator.onLine ? 'Reconnecting' : 'Offline', navigator.onLine ? 'warning' : 'danger');
    checkLogStreamAuthentication(generation, source);
  };

  clearLogWatchdog();
  logWatchdog = window.setInterval(() => {
    if (!logConnections.owns(generation, source)) return;
    if (Date.now() - logLastActivity <= LOG_STALE_AFTER_MS) return;
    showLogNotice('No heartbeat received; the live stream was restarted.', 'warning');
    restartLogStream(out);
  }, 5_000);
}

function restartLogStream(out) {
  if (!out || !shouldStreamLogs(state.view, activeLogPanel, document.hidden)) return;
  const generation = logConnections.begin();
  clearLogWatchdog();
  startLogStream(out, generation);
}

function touchLogStream() {
  logLastActivity = Date.now();
}

async function checkLogStreamAuthentication(generation, source) {
  if (logAuthCheckPending || !navigator.onLine) return;
  logAuthCheckPending = true;
  try {
    const session = await GET('/api/auth/check');
    if (logConnections.owns(generation, source) && !session.authenticated) {
      stopLogStream('Session expired', 'danger');
      showLogNotice('Your session expired. Sign in again to resume server logs.', 'danger');
    }
  } catch { /* A network failure is already represented by the stream status. */ }
  finally { logAuthCheckPending = false; }
}

async function recoverFromLogGap(out, gap, generation, source) {
  if (logGapRecovery || !logConnections.owns(generation, source)) return;
  logGapRecovery = true;
  const missing = countMissingLogEntries(gap);
  setLogStreamStatus('Gap detected', 'warning');
  showLogNotice(
    missing > 0
      ? `${missing.toLocaleString()} log lines expired before they could be recovered. Showing the newest history.`
      : 'The previous log cursor is no longer available. Showing the newest history.',
    'warning');

  const recoveryGeneration = logConnections.begin();
  clearLogWatchdog();
  cancelPendingLogRender();
  try {
    const entries = await GET('/api/logs?limit=1000');
    if (!logConnections.isCurrent(recoveryGeneration)) return;
    logBuffer.clear();
    logCursor = 0;
    logMaxLineChars = 100;
    scheduleLogRender(out, true);
    ingestLogEntries(out, entries, true);
    startLogStream(out, recoveryGeneration);
  } catch (error) {
    if (logConnections.isCurrent(recoveryGeneration)) {
      setLogStreamStatus('Reconnecting', 'warning');
      showLogNotice('Could not recover the latest log history: ' + error.message, 'danger');
      startLogStream(out, recoveryGeneration);
    }
  } finally {
    logGapRecovery = false;
  }
}

function ingestLogEntries(out, entries, forceStick = false) {
  if (!out || !entries?.length) return;
  const stickToBottom = forceStick || (document.getElementById('log-autoscroll')?.checked && isNearLogBottom(out));
  const accepted = [];
  for (const entry of entries) {
    const entryId = Number(entry?.id) || 0;
    if (entryId && entryId <= logCursor) continue;
    logCursor = advanceLogCursor(logCursor, entryId);
    accepted.push(entry);
    logMaxLineChars = Math.max(logMaxLineChars, Math.min(4096, stripAnsi(entry?.data).length + 32));
  }
  const result = logBuffer.appendMany(accepted);
  if (!result.added) return;
  if (!stickToBottom && result.expired) out.scrollTop = Math.max(0, out.scrollTop - result.expired * LOG_ROW_HEIGHT);
  if (stickToBottom) {
    logStickToBottom = true;
    logUnseenCount = 0;
  } else logUnseenCount += result.added;
  updateNewLogCount();
  scheduleLogRender(out);
}

function scheduleLogRender(out, immediate = false) {
  if (!out || logRenderTimer || logRenderFrame) return;
  const elapsed = performance.now() - logLastRenderAt;
  const delay = immediate ? 0 : Math.max(0, LOG_RENDER_INTERVAL_MS - elapsed);
  logRenderTimer = window.setTimeout(() => {
    logRenderTimer = null;
    logRenderFrame = window.requestAnimationFrame(() => renderVirtualLogs(out));
  }, delay);
}

function renderVirtualLogs(out) {
  logRenderFrame = null;
  logLastRenderAt = performance.now();
  const spacer = document.getElementById('log-virtual-spacer');
  const rows = document.getElementById('log-virtual-rows');
  if (!spacer || !rows) return;

  const totalHeight = logBuffer.length * LOG_ROW_HEIGHT;
  spacer.style.height = `${totalHeight}px`;
  spacer.style.minWidth = `${logMaxLineChars}ch`;
  if (logStickToBottom) {
    out.scrollTop = Math.max(0, totalHeight - out.clientHeight);
    logStickToBottom = false;
  }
  const range = virtualLogRange({
    total: logBuffer.length,
    scrollTop: out.scrollTop,
    clientHeight: out.clientHeight,
  });
  const fragment = document.createDocumentFragment();
  logBuffer.slice(range.start, range.end).forEach(entry => fragment.appendChild(createLogLine(entry)));
  rows.replaceChildren(fragment);
  rows.style.transform = `translateY(${range.offset}px)`;
  updateLogBufferStatus();
}

function scrollLogsToLive(out) {
  logStickToBottom = true;
  logUnseenCount = 0;
  updateNewLogCount();
  scheduleLogRender(out, true);
}

function updateNewLogCount() {
  const button = document.getElementById('log-new-lines');
  const count = document.getElementById('log-new-lines-count');
  if (!button || !count) return;
  count.textContent = logUnseenCount.toLocaleString();
  button.classList.toggle('d-none', logUnseenCount === 0);
}

function updateLogBufferStatus() {
  const status = document.getElementById('log-buffer-status');
  if (!status) return;
  status.textContent = logBuffer.expiredCount
    ? `${logBuffer.length.toLocaleString()} retained · ${logBuffer.expiredCount.toLocaleString()} expired`
    : `${logBuffer.length.toLocaleString()} / ${LOG_BUFFER_LIMIT.toLocaleString()} retained`;
}

function showLogNotice(message, style = 'warning') {
  const notice = document.getElementById('log-stream-notice');
  if (!notice) return;
  notice.textContent = message;
  notice.className = `log-stream-notice log-stream-notice-${style}`;
}

function hideLogNotice() {
  const notice = document.getElementById('log-stream-notice');
  if (!notice) return;
  notice.textContent = '';
  notice.className = 'log-stream-notice d-none';
}

function appendLog(entry) {
  if (state.view !== 'logs' || activeLogPanel !== 'live') return;
  const out = document.getElementById('log-output');
  ingestLogEntries(out, [entry]);
}

function createLogLine(entry, includeTime = true) {
  const severity = logSeverity(entry);
  const labels = { error: 'ERR', warning: 'WARN', success: 'OK', system: 'SYS', output: 'OUT', rpt: 'RPT' };
  const line = document.createElement('div');
  line.className = 'log-line';
  line.dataset.source = entry.source || 'manager';
  if (entry.runId) line.dataset.runId = entry.runId;
  line.title = `Source: ${entry.source || 'manager'}`;
  if (includeTime) {
    const time = document.createElement('span');
    time.className = 'log-time';
    time.textContent = `${new Date(entry.ts).toLocaleTimeString()} `;
    line.appendChild(time);
  }
  const hcLabel = headlessClientLabel(entry.source);
  if (hcLabel) {
    const source = document.createElement('span');
    source.className = 'log-source-hc';
    source.textContent = `[${hcLabel}]`;
    line.append(source, document.createTextNode(' '));
  }
  const level = document.createElement('span');
  level.className = `log-level log-${severity}`;
  level.textContent = `[${labels[severity]}]`;
  line.append(level, document.createTextNode(` ${stripAnsi(entry.data)}`));
  return line;
}

function stripAnsi(value) {
  return String(value || '').replace(/[\u001b\u009b][[\]()#;?]*(?:(?:(?:[a-zA-Z\d]*(?:;[-a-zA-Z\d\/#&.:=?%@~_]+)*)?\u0007)|(?:(?:\d{1,4}(?:[;:]\d{0,4})*)?[\dA-PR-TZcf-nq-uy=><~]))/g, '');
}

function logSeverity(entry) {
  const text = stripAnsi(entry?.data).toLowerCase();
  if (/\b(error|failed|failure|fatal|critical|cannot|exception)\b/.test(text)) return 'error';
  if (/steamcmd\.sh\[\d+\]:\s+(starting|restarting steamcmd by request)/.test(text)) return 'system';
  if (/\b(warn|warning|advert|busy|retry|no connection|timeout|deprecated)\b/.test(text)) return 'warning';
  if (entry?.type === 'stderr') return 'warning';
  if (/\b(success|successful|downloaded|ready|started|connected|complete|completed|ok)\b/.test(text)) return 'success';
  if (entry?.type === 'rpt') return 'rpt';
  if (entry?.type === 'system') return 'system';
  return 'output';
}

// ─── XSS helpers ─────────────────────────────────────────────────────────────
function escHtml(str) {
  return String(str).replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
}
function escAttr(str) { return escHtml(str); }
