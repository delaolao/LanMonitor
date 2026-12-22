'use strict';

const $ = (sel) => document.querySelector(sel);

const state = {
  user: null,
  currentAgent: null,
  currentTab: 'files',
  agents: [],
  adminCustom: false,
  requests: [],
  deployEntries: [],
  deployPackageAvailable: false,
  deployCaCertBase64: '',
};

// ---------- 主题：浅色 / 深色 / 系统 ----------

const THEME_KEY = 'lm_theme';
const THEME_MODES = ['light', 'dark', 'system'];
const themeMedia = typeof window.matchMedia === 'function'
  ? window.matchMedia('(prefers-color-scheme: dark)')
  : null;

function getThemeMode() {
  try {
    const mode = localStorage.getItem(THEME_KEY);
    return THEME_MODES.includes(mode) ? mode : 'dark';
  } catch {
    return 'dark';
  }
}

function applyTheme(mode = getThemeMode()) {
  const resolved = mode === 'system'
    ? (themeMedia && themeMedia.matches ? 'dark' : 'light')
    : mode;
  document.documentElement.dataset.theme = resolved;
  document.documentElement.dataset.themeMode = mode;
  const meta = document.querySelector('meta[name="theme-color"]');
  if (meta) {
    meta.setAttribute('content', resolved === 'dark' ? '#0c1a11' : '#eef3e6');
  }
  document.querySelectorAll('.theme-switch button').forEach((b) => {
    const active = b.dataset.themeSet === mode;
    b.classList.toggle('active', active);
    b.setAttribute('aria-pressed', String(active));
  });
}

function setTheme(mode) {
  if (!THEME_MODES.includes(mode)) return;
  try {
    localStorage.setItem(THEME_KEY, mode);
  } catch {
    // ignore
  }
  applyTheme(mode);
}

document.querySelectorAll('.theme-switch button').forEach((b) =>
  b.addEventListener('click', () => setTheme(b.dataset.themeSet)));

if (themeMedia) {
  const onSystemThemeChange = () => {
    if (getThemeMode() === 'system') applyTheme('system');
  };
  if (themeMedia.addEventListener) {
    themeMedia.addEventListener('change', onSystemThemeChange);
  } else if (themeMedia.addListener) {
    themeMedia.addListener(onSystemThemeChange);
  }
}

window.addEventListener('storage', (ev) => {
  if (ev.key === THEME_KEY) applyTheme();
});

applyTheme();

function esc(value) {
  return String(value ?? '').replace(/[&<>"']/g, (c) => ({
    '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;',
  }[c]));
}

function fmtTime(ts) {
  if (!ts) return '';
  const d = new Date(ts);
  if (Number.isNaN(d.getTime())) return String(ts);
  return d.toLocaleString('zh-CN', { hour12: false });
}

function fmtInt(value) {
  const n = Number(value);
  return Number.isFinite(n) ? n.toLocaleString('zh-CN') : String(value ?? '');
}

function showToast(msg) {
  const el = $('#toast');
  el.textContent = msg;
  el.classList.remove('hidden');
  clearTimeout(showToast._t);
  showToast._t = setTimeout(() => el.classList.add('hidden'), 4000);
}

async function api(path, options = {}) {
  const headers = { ...(options.headers || {}) };
  if (options.body !== undefined) headers['Content-Type'] = 'application/json';
  const resp = await fetch(path, { credentials: 'same-origin', ...options, headers });
  if (resp.status === 401) {
    showLogin();
    throw new Error('unauthorized');
  }
  if (!resp.ok) {
    let msg = 'HTTP ' + resp.status;
    try {
      const j = await resp.json();
      if (j && j.error) msg = j.error;
    } catch { /* ignore */ }
    throw new Error(msg);
  }
  return resp.json();
}

function showLogin() {
  state.user = null;
  $('#login-view').classList.remove('hidden');
  $('#app-view').classList.add('hidden');
  if ($('#account-form')) {
    $('#account-form').reset();
  }
  if ($('#account-msg')) {
    $('#account-msg').textContent = '';
  }
}

function showApp() {
  $('#login-view').classList.add('hidden');
  $('#app-view').classList.remove('hidden');
  $('#who').textContent = state.user || '';
  switchView('monitor');
}

// ---------- 登录 ----------

$('#login-form').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  const errEl = $('#login-error');
  errEl.textContent = '';
  $('#login-info').textContent = '';
  try {
    const resp = await fetch('/api/admin/login', {
      method: 'POST',
      credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        username: $('#login-user').value.trim(),
        password: $('#login-pass').value,
      }),
    });
    if (!resp.ok) {
      let msg = '登录失败';
      try {
        const j = await resp.json();
        if (j.error) msg = j.error;
      } catch { /* ignore */ }
      errEl.textContent = msg === 'invalid_credentials' ? '账号或密码不正确' : msg;
      return;
    }
    const j = await resp.json();
    state.user = j.user;
    state.adminCustom = !!j.customized;
    $('#login-pass').value = '';
    showApp();
    await refreshAll();
    await loadDeployInfo();
  } catch (e) {
    errEl.textContent = e.message;
  }
});

$('#btn-logout').addEventListener('click', async () => {
  try { await api('/api/admin/logout', { method: 'POST', body: '{}' }); } catch { /* ignore */ }
  showLogin();
});

// ---------- 概览与终端 ----------

function statCard(label, value, { className = '', meta = '' } = {}) {
  return `<div class="card stat ${className}">
    <div class="num">${esc(fmtInt(value))}</div>
    <div class="label">${esc(label)}</div>
    ${meta ? `<div class="stat-meta">${esc(meta)}</div>` : ''}
  </div>`;
}

async function refreshOverview() {
  const o = await api('/api/admin/overview');
  const activeAgents = Number(o.activeAgents) || 0;
  const wechatChats = Number(o.wechatChats) || 0;
  const wechatAgents = Number(o.wechatAgents) || 0;
  const wechatMeta = wechatChats > 0
    ? `${fmtInt(wechatChats)} 个会话 · ${fmtInt(wechatAgents)} 台终端`
    : '尚未采集到微信消息';
  const opsCards = [
    statCard('终端数', o.agents, { meta: `${fmtInt(activeAgents)} 台活跃` }),
    statCard('上报批次', o.reports),
    statCard('待处理请求', o.pendingRequests, {
      className: Number(o.pendingRequests) > 0 ? 'stat-warn' : '',
    }),
  ].join('');
  const dataCards = [
    statCard('文件记录', o.fileEvents),
    statCard('网页记录', o.webEvents),
    statCard('应用记录', o.appUsage),
    statCard('微信聊天', o.wechatMessages, { className: 'stat-wechat', meta: wechatMeta }),
  ].join('');

  $('#overview').innerHTML = `
    <section class="overview-block" aria-label="运行概况">
      <div class="overview-head"><h2>运行概况</h2><span class="muted small">终端接入与上报</span></div>
      <div class="cards cards-ops">${opsCards}</div>
    </section>
    <section class="overview-block" aria-label="采集记录">
      <div class="overview-head"><h2>采集记录</h2><span class="muted small">按数据类型汇总</span></div>
      <div class="cards cards-data">${dataCards}</div>
    </section>`;
}

async function refreshAgents() {
  const activeOnlyEl = $('#agents-active-only');
  const activeOnly = !!(activeOnlyEl && activeOnlyEl.checked);
  const r = await api('/api/admin/agents' + (activeOnly ? '?active_minutes=10' : ''));
  state.agents = r.agents || [];
  const rows = state.agents.map((a) => {
    const lastSeenMs = Date.parse(a.lastSeen || '');
    const active = Number.isFinite(lastSeenMs) && Date.now() - lastSeenMs <= 10 * 60 * 1000;
    return `<tr>
    <td>
      <b>${esc(a.agentId)}</b>
      <div class="agent-alias">
        ${a.alias ? `<span class="alias-text">${esc(a.alias)}</span>` : ''}
        <button type="button" class="btn-alias" data-agent="${esc(a.agentId)}" data-alias="${esc(a.alias || '')}">${a.alias ? '编辑备注' : '添加备注'}</button>
      </div>
    </td>
    <td><span class="badge ${active ? 'badge-online' : 'badge-offline'}">${active ? '活跃' : '离线'}</span></td>
    <td>${esc(a.lastReportAt ? fmtTime(a.lastReportAt) : '从未上报')}</td>
    <td title="${esc(a.lastIp || '')}">${esc(fmtTime(a.lastSeen))}</td>
    <td class="num-cell">${esc(fmtInt(a.files))}</td>
    <td class="num-cell">${esc(fmtInt(a.web))}</td>
    <td class="num-cell">${esc(fmtInt(a.apps))}</td>
    <td class="num-cell">${esc(fmtInt(a.wechat))}${Number(a.wechatChats) > 0 ? `<div class="cell-sub">${esc(fmtInt(a.wechatChats))} 个会话</div>` : ''}</td>
    <td class="num-cell">${esc(fmtInt(a.pendingRequests))}</td>
    <td class="row-actions">
      <button class="btn-open" data-agent="${esc(a.agentId)}">查看</button>
      <button class="btn-delete-agent" data-agent="${esc(a.agentId)}">删除</button>
    </td>
  </tr>`;
  }).join('');
  $('#agents-body').innerHTML = rows || '<tr><td colspan="10" class="muted">暂无终端</td></tr>';
  document.querySelectorAll('.btn-open').forEach((b) =>
    b.addEventListener('click', () => openHost(b.dataset.agent)));
  document.querySelectorAll('.btn-alias').forEach((b) =>
    b.addEventListener('click', async () => {
      const agentId = b.dataset.agent;
      const next = prompt('终端备注（仅用于显示，不会修改 AgentId）', b.dataset.alias || '');
      if (next === null) return;
      try {
        await api('/api/admin/agents/' + encodeURIComponent(agentId) + '/alias', {
          method: 'PUT',
          body: JSON.stringify({ alias: next }),
        });
        showToast(next.trim() ? '已保存备注' : '已清除备注');
        await refreshAll();
        if (state.currentAgent === agentId) {
          $('#host-title').textContent = agentDisplayTitle(agentId);
        }
      } catch (e) {
        showToast(e.message);
      }
    }));
  document.querySelectorAll('.btn-delete-agent').forEach((b) =>
    b.addEventListener('click', async () => {
      const agentId = b.dataset.agent;
      if (!confirm(`确认删除终端「${agentId}」及其所有历史数据？\n若该终端仍在线，下次上报/轮询时会重新登记。`)) return;
      try {
        await api('/api/admin/agents/' + encodeURIComponent(agentId), { method: 'DELETE' });
        showToast('已删除终端记录');
        if (state.currentAgent === agentId) {
          state.currentAgent = null;
          $('#host-panel').classList.add('hidden');
        }
        await refreshAll();
      } catch (e) {
        showToast(e.message);
      }
    }));
}

async function refreshAll() {
  await Promise.all([refreshOverview(), refreshAgents()]);
}

if ($('#agents-active-only')) {
  if (localStorage.getItem('lm_agents_active_only') === '1') {
    $('#agents-active-only').checked = true;
  }
  $('#agents-active-only').addEventListener('change', () => {
    localStorage.setItem('lm_agents_active_only', $('#agents-active-only').checked ? '1' : '0');
    refreshAgents().catch((e) => showToast(e.message));
  });
}

// ---------- 主机详情 ----------

function agentDisplayTitle(agentId) {
  const agent = (state.agents || []).find((a) => a.agentId === agentId);
  return agent && agent.alias ? `终端：${agentId}（${agent.alias}）` : '终端：' + agentId;
}

function openHost(agentId) {
  state.currentAgent = agentId;
  $('#host-title').textContent = agentDisplayTitle(agentId);
  $('#host-panel').classList.remove('hidden');
  switchTab('files');
}

$('#tabs').addEventListener('click', (ev) => {
  const btn = ev.target.closest('button[data-tab]');
  if (!btn) return;
  switchTab(btn.dataset.tab);
});

$('#btn-sync-agent').addEventListener('click', async () => {
  if (!state.currentAgent) return;
  try {
    await api('/api/admin/agents/' + encodeURIComponent(state.currentAgent) + '/sync', {
      method: 'POST',
    });
    showToast('已下发采集指令，终端轮询后立即采集并上报（约 10 秒）');
    setTimeout(() => {
      refreshAll().catch(() => {});
      if (state.currentAgent && ['files', 'web', 'apps', 'wechat', 'requests'].includes(state.currentTab)) {
        loadHostData().catch(() => {});
      }
    }, 12000);
  } catch (e) {
    showToast(e.message);
  }
});

function switchTab(tab) {
  state.currentTab = tab;
  document.querySelectorAll('#tabs .tab').forEach((b) =>
    b.classList.toggle('active', b.dataset.tab === tab));
  const isEventTab = tab === 'files' || tab === 'web' || tab === 'apps' || tab === 'wechat';
  $('#tab-toolbar').classList.toggle('hidden', !isEventTab);
  $('#wechat-chat-select').classList.toggle('hidden', tab !== 'wechat');
  if (isEventTab) $('#search-input').value = '';
  loadHostData().catch((e) => showToast(e.message));
}

$('#btn-search').addEventListener('click', () => {
  loadHostData().catch((e) => showToast(e.message));
});

$('#search-input').addEventListener('keydown', (ev) => {
  if (ev.key === 'Enter') {
    ev.preventDefault();
    loadHostData().catch((e) => showToast(e.message));
  }
});

$('#wechat-chat-select').addEventListener('change', () => {
  loadHostData().catch((e) => showToast(e.message));
});

async function loadHostData() {
  if (!state.currentAgent) return;
  const tab = state.currentTab;

  if (tab === 'requests') {
    await loadRequests();
    return;
  }
  if (tab === 'settings') {
    await loadAgentSettings();
    return;
  }
  if (tab === 'wechat') {
    await loadWechatMessages();
    return;
  }

  const q = ($('#search-input').value || '').trim();
  const params = new URLSearchParams({
    agent_id: state.currentAgent,
    type: tab,
    limit: '100',
    offset: '0',
  });
  if (q) params.set('q', q);
  const page = await api('/api/admin/events?' + params.toString());
  renderEvents(page.total, page.items);
}

async function loadWechatMessages() {
  if (!state.currentAgent) return;
  await loadWechatChats();
  const q = ($('#search-input').value || '').trim();
  const params = new URLSearchParams({
    agent_id: state.currentAgent,
    limit: '100',
    offset: '0',
  });
  const chatId = $('#wechat-chat-select').value;
  if (chatId) params.set('chat_id', chatId);
  if (q) params.set('q', q);
  const page = await api('/api/admin/wechat/messages?' + params.toString());
  renderWechat(page.total, page.items);
}

async function loadWechatChats() {
  const select = $('#wechat-chat-select');
  const current = select.value;
  const res = await api('/api/admin/wechat/chats?agent_id=' + encodeURIComponent(state.currentAgent));
  const chats = res.chats || [];
  select.innerHTML = '<option value="">全部会话</option>' +
    chats.map((c) => `<option value="${esc(c.chatId)}">${esc(c.chatName || c.chatId)}（${esc(c.messages)}）</option>`).join('');
  select.value = chats.some((c) => c.chatId === current) ? current : '';
}

function renderWechat(total, items) {
  const rows = (items || []).map((it) => `<tr>
    <td>${esc(fmtTime(it.sentAt))}</td>
    <td class="wrap">${esc(it.chatName || it.chatId)}<div class="muted small">${esc(it.chatId)}</div></td>
    <td>${it.direction === 'out' ? '我' : '对方'}${it.senderName ? `<div class="muted small">${esc(it.senderName)}</div>` : ''}</td>
    <td class="wrap wechat-content">${esc(it.content)}</td>
  </tr>`).join('');

  $('#event-total').textContent = `共 ${total} 条，显示最新 ${(items || []).length} 条`;
  $('#tab-content').innerHTML = `<div class="table-wrap"><table>
    <thead><tr><th>时间</th><th>会话</th><th>发送者</th><th>消息内容</th></tr></thead>
    <tbody>${rows || '<tr><td colspan="4" class="muted">暂无微信消息</td></tr>'}</tbody>
  </table></div>`;
}

function renderEvents(total, items) {
  const tab = state.currentTab;
  const head = {
    files: ['时间', '文件路径', '动作', '来源', '应用'],
    web: ['时间', 'URL', '标题', '浏览器', 'Profile'],
    apps: ['时间', '进程', '窗口标题', '活跃秒数'],
  }[tab];

  const rows = (items || []).map((it) => {
    if (tab === 'files') {
      return `<tr>
        <td>${esc(fmtTime(it.ts))}</td>
        <td class="wrap">${esc(it.path)}</td>
        <td>${esc(it.action)}</td>
        <td>${esc(it.source)}</td>
        <td>${esc(it.app)}</td>
      </tr>`;
    }
    if (tab === 'web') {
      return `<tr>
        <td>${esc(fmtTime(it.ts))}</td>
        <td class="wrap">${esc(it.url)}</td>
        <td class="wrap">${esc(it.title)}</td>
        <td>${esc(it.browser)}</td>
        <td>${esc(it.profile)}</td>
      </tr>`;
    }
    return `<tr>
      <td>${esc(fmtTime(it.ts))}</td>
      <td>${esc(it.process)}</td>
      <td class="wrap">${esc(it.title)}</td>
      <td>${esc(it.active_seconds)}</td>
    </tr>`;
  }).join('');

  $('#event-total').textContent = `共 ${total} 条，显示最新 ${(items || []).length} 条`;
  $('#tab-content').innerHTML = `<div class="table-wrap"><table>
    <thead><tr>${head.map((h) => `<th>${esc(h)}</th>`).join('')}</tr></thead>
    <tbody>${rows || `<tr><td colspan="${head.length}" class="muted">暂无记录</td></tr>`}</tbody>
  </table></div>`;
}

// ---------- 文件请求 ----------

async function loadRequests() {
  const r = await api('/api/admin/requests?agent_id=' + encodeURIComponent(state.currentAgent) + '&limit=100');
  state.requests = r.requests || [];
  ensureRequestsView();
  renderRequests();
}

function ensureRequestsView() {
  if ($('#requests-list')) return;
  $('#tab-content').innerHTML = `<div class="requests-view">
    <div class="requests-actions">
      <button id="btn-toggle-new-request" type="button" class="primary">新建请求</button>
    </div>
    <div id="new-request-wrap" class="hidden"></div>
    <div id="requests-list"></div>
  </div>`;

  $('#btn-toggle-new-request').addEventListener('click', () => {
    const wrap = $('#new-request-wrap');
    const btn = $('#btn-toggle-new-request');
    if (wrap.classList.contains('hidden')) {
      wrap.classList.remove('hidden');
      renderNewRequest();
      btn.textContent = '收起新建表单';
    } else {
      wrap.classList.add('hidden');
      wrap.innerHTML = '';
      btn.textContent = '新建请求';
    }
  });
}

function renderRequests() {
  const rows = state.requests.map((q) => {
    const statusClass = q.status === 'done' ? 'status-done' : q.status === 'failed' ? 'status-failed' : 'status-pending';
    let detail = '';
    if (q.error) {
      detail = esc(q.error);
    } else if (q.contentSize != null) {
      detail = `${esc(q.contentSize)} 字节${q.truncated ? '（已截断）' : ''}`;
    } else if (q.status === 'done' && q.mode === 'meta' && q.size != null) {
      detail = `元数据：${esc(q.size)} 字节（无内容）`;
    }
    const actions = [];
    if (q.status === 'done' && q.contentSize != null) {
      const name = String(q.path || '').split(/[\\/]/).pop() || 'file';
      actions.push(`<button class="btn-preview" data-id="${esc(q.id)}">预览</button>`);
      actions.push(`<a href="/api/admin/requests/${encodeURIComponent(q.id)}/content?download=1" download="${esc(name)}"><button>下载</button></a>`);
    }
    actions.push(`<button class="btn-delete" data-id="${esc(q.id)}">删除</button>`);
    return `<tr>
      <td>${esc(fmtTime(q.createdAt))}</td>
      <td>${esc(q.mode)}</td>
      <td class="${statusClass}">${esc(q.status)}</td>
      <td class="wrap">${esc(q.path)}</td>
      <td>${detail}</td>
      <td>${actions.join(' ')}</td>
    </tr>`;
  }).join('');

  $('#requests-list').innerHTML = `<div class="table-wrap"><table>
    <thead><tr>
      <th>创建时间</th><th>模式</th><th>状态</th><th>路径</th><th>结果</th><th>操作</th>
    </tr></thead>
    <tbody>${rows || '<tr><td colspan="6" class="muted">暂无请求</td></tr>'}</tbody>
  </table></div>`;

  document.querySelectorAll('.btn-preview').forEach((b) =>
    b.addEventListener('click', () => previewContent(b.dataset.id).catch((e) => showToast(e.message))));
  document.querySelectorAll('.btn-delete').forEach((b) =>
    b.addEventListener('click', async () => {
      if (!confirm('确认删除该文件请求记录及其已保存的内容？')) return;
      try {
        await api('/api/admin/requests/' + encodeURIComponent(b.dataset.id), { method: 'DELETE' });
        showToast('已删除请求记录');
        await loadRequests();
        refreshAll().catch(() => {});
      } catch (e) {
        showToast(e.message);
      }
    }));
}

async function previewContent(id) {
  const resp = await fetch(`/api/admin/requests/${encodeURIComponent(id)}/content`, {
    credentials: 'same-origin',
  });
  if (resp.status === 401) {
    showLogin();
    return;
  }
  if (!resp.ok) {
    let msg = 'HTTP ' + resp.status;
    try {
      const j = await resp.json();
      if (j.error) msg = j.error;
    } catch { /* ignore */ }
    throw new Error(msg);
  }
  const truncated = resp.headers.get('X-Truncated') === '1';
  const buf = await resp.arrayBuffer();
  const limit = Math.min(buf.byteLength, 262144);
  let text = new TextDecoder('utf-8', { fatal: false }).decode(new Uint8Array(buf, 0, limit));
  if (truncated) text = '【文件内容已截断，仅显示前 64KB】\n\n' + text;
  if (buf.byteLength > limit) text += '\n\n【预览仅显示前 256KB】';
  $('#modal-title').textContent = '文件预览';
  $('#modal-body').textContent = text;
  $('#modal').classList.remove('hidden');
}

$('#modal-close').addEventListener('click', () => $('#modal').classList.add('hidden'));
$('#modal').addEventListener('click', (ev) => {
  if (ev.target === $('#modal')) $('#modal').classList.add('hidden');
});

async function loadAgentSettings() {
  const info = await api('/api/admin/agents/' + encodeURIComponent(state.currentAgent) + '/settings');
  renderAgentSettings(info);
}

function renderAgentSettings(info) {
  const settings = info.settings;
  const current = info.current || null;
  const version = info.version || 0;
  const applied = info.appliedVersion || 0;
  let statusText;
  if (settings) {
    statusText = `远程设置 v${version}（${esc(info.updatedBy || '')} 更新于 ${esc(fmtTime(info.updatedAt))}）；终端已应用 v${applied}${applied >= version ? '（已生效）' : '（等待终端轮询下发）'}`;
  } else if (current) {
    statusText = `尚未下发远程设置，表单已载入 Agent 当前生效配置（${esc(fmtTime(current.reportedAt))} 上报）。保存后将覆盖终端本地对应配置。`;
  } else {
    statusText = '尚未下发远程设置，且尚未收到 Agent 上报的当前配置；请填写完整白名单后保存。';
  }

  $('#tab-content').innerHTML = `<div class="settings-form">
    <p class="muted">保存后通过 Agent 文件请求轮询通道下发（通常 5~10 秒内生效），并持久化到终端；未设置时终端沿用本地安装配置。保存会整体覆盖终端的 AllowedRoots，请把需要保留的目录一并写上（例如 C:\Users 与 D:\Docs）。</p>
    <div id="settings-status" class="muted small">${statusText}</div>
    <div id="settings-current" class="muted small"></div>
    <label>允许读取的根目录（每行一个，绝对路径）
      <textarea id="settings-roots" rows="5" placeholder="C:\\Users&#10;D:\\Docs"></textarea>
    </label>
    <label class="check-row"><input id="settings-require-history" type="checkbox"> 要求请求路径出现在文件访问历史中（RequirePathInHistory）</label>
    <label>历史回溯天数
      <input id="settings-lookback" type="number" min="1" max="365" value="7" style="width:120px">
    </label>
    <div>
      <button id="btn-save-settings" type="button" class="primary">保存并下发</button>
      <button id="btn-reload-settings" type="button">刷新状态</button>
      <span id="settings-msg" class="muted"></span>
    </div>
  </div>`;

  const rootsEl = $('#settings-roots');
  const historyEl = $('#settings-require-history');
  const lookbackEl = $('#settings-lookback');
  const source = settings || current;
  if (source) {
    rootsEl.value = (source.allowedRoots || []).join('\n');
    historyEl.checked = source.requirePathInHistory !== false;
    lookbackEl.value = source.historyLookbackDays || 7;
  } else {
    historyEl.checked = true;
  }

  $('#settings-current').textContent = current
    ? `Agent 当前生效：AllowedRoots = [${(current.allowedRoots || []).join('; ') || '（空）'}]，` +
      `RequirePathInHistory = ${current.requirePathInHistory ? 'true' : 'false'}，` +
      `HistoryLookbackDays = ${current.historyLookbackDays}（${fmtTime(current.reportedAt)} 上报）`
    : 'Agent 尚未上报当前生效配置（旧版 Agent 需更新）。';

  $('#btn-save-settings').addEventListener('click', async () => {
    const msg = $('#settings-msg');
    const roots = rootsEl.value
      .split(/\r?\n/)
      .map((s) => s.trim())
      .filter(Boolean);
    if (roots.length === 0) {
      msg.textContent = '请至少填写一个根目录';
      return;
    }

    const days = Number(lookbackEl.value);
    msg.textContent = '保存中...';
    try {
      const saved = await api(
        '/api/admin/agents/' + encodeURIComponent(state.currentAgent) + '/settings',
        {
          method: 'PUT',
          body: JSON.stringify({
            allowedRoots: roots,
            requirePathInHistory: historyEl.checked,
            historyLookbackDays: Number.isFinite(days) && days >= 1 ? days : 7,
          }),
        },
      );
      renderAgentSettings(saved);
      $('#settings-msg').textContent = `已保存远程设置 v${saved.version}，等待终端下一次轮询后生效`;
    } catch (e) {
      msg.textContent = '保存失败：' + e.message;
    }
  });

  $('#btn-reload-settings').addEventListener('click', () => {
    loadAgentSettings().catch((e) => showToast(e.message));
  });
}

function renderNewRequest() {
  const wrap = $('#new-request-wrap');
  wrap.innerHTML = `<form id="new-request-form" class="new-request">
    <label>目标文件路径（绝对路径）
      <input id="req-path" placeholder="D:\\docs\\a.docx" required>
    </label>
    <label>模式
      <select id="req-mode">
        <option value="meta">meta（仅元数据，无内容）</option>
        <option value="preview">preview（前 64KB，可在线预览）</option>
        <option value="download" selected>download（整文件，可下载）</option>
      </select>
    </label>
    <div>
      <button type="submit" class="primary">提交请求</button>
      <span id="new-request-msg" class="muted"></span>
    </div>
  </form>`;

  $('#new-request-form').addEventListener('submit', async (ev) => {
    ev.preventDefault();
    const msg = $('#new-request-msg');
    msg.textContent = '提交中...';
    try {
      const r = await api('/api/admin/requests', {
        method: 'POST',
        body: JSON.stringify({
          agentId: state.currentAgent,
          path: $('#req-path').value.trim(),
          mode: $('#req-mode').value,
        }),
      });
      showToast(`已创建请求 ${r.id}，等待终端处理`);
      const wrapEl = $('#new-request-wrap');
      if (wrapEl) {
        wrapEl.classList.add('hidden');
        wrapEl.innerHTML = '';
      }
      const btn = $('#btn-toggle-new-request');
      if (btn) btn.textContent = '新建请求';
      await loadRequests();
      refreshAll().catch(() => {});
    } catch (e) {
      msg.textContent = '失败：' + e.message;
    }
  });
}

// ---------- 启动与轮询 ----------

async function refreshAgentDownload() {
  try {
    const resp = await fetch('/api/public/agent-package', { credentials: 'same-origin' });
    if (!resp.ok) return;
    const info = await resp.json();
    const show = !!info.available;
    const sizeText = show && info.size ? `（${(info.size / 1048576).toFixed(1)} MB）` : '';

    const loginLink = $('#agent-download-login');
    if (loginLink) {
      loginLink.classList.toggle('hidden', !show);
      if (show) loginLink.textContent = '下载 Agent（Windows）' + sizeText;
    }
  } catch { /* ignore */ }
}

// ---------- 部署 Agent 面板 ----------

function psQuote(value) {
  return "'" + String(value ?? '').replace(/'/g, "''") + "'";
}

function getDeployValues() {
  const serverUrl = ($('#deploy-server-url').value || '').trim().replace(/\/+$/, '');
  const agentId = ($('#deploy-agent-id').value || '').trim();
  const token = ($('#deploy-token').value || '').trim();
  const roots = ($('#deploy-allowed-roots').value || '')
    .split(',')
    .map((s) => s.trim())
    .filter(Boolean);
  const serviceName = ($('#deploy-service-name').value || '').trim();
  const displayName = ($('#deploy-display-name').value || '').trim();
  const serviceDescription = ($('#deploy-service-description').value || '').trim();
  const exeFileName = ($('#deploy-exe-file-name').value || '').trim();
  const installDir = ($('#deploy-install-dir').value || '').trim();
  const dataDir = ($('#deploy-data-dir').value || '').trim();
  return {
    serverUrl, agentId, token, roots,
    serviceName, displayName, serviceDescription, exeFileName, installDir, dataDir,
  };
}

function updateDeployCommand() {
  const v = getDeployValues();
  const parts = [];
  if (v.serverUrl) parts.push('-ServerUrl ' + psQuote(v.serverUrl));
  if (v.token) parts.push('-Token ' + psQuote(v.token));
  if (v.agentId) parts.push('-AgentId ' + psQuote(v.agentId));
  if (v.roots.length) parts.push('-AllowedRoots ' + v.roots.map(psQuote).join(','));
  if (v.serviceName) parts.push('-ServiceName ' + psQuote(v.serviceName));
  if (v.displayName) parts.push('-DisplayName ' + psQuote(v.displayName));
  if (v.serviceDescription) parts.push('-ServiceDescription ' + psQuote(v.serviceDescription));
  if (v.exeFileName) parts.push('-ExeFileName ' + psQuote(v.exeFileName));
  if (v.installDir) parts.push('-InstallDir ' + psQuote(v.installDir));
  if (v.dataDir) parts.push('-DataDir ' + psQuote(v.dataDir));
  $('#deploy-command').textContent = parts.length
    ? 'Set-ExecutionPolicy -Scope Process -ExecutionPolicy Bypass\r\n.\\install.ps1 ' + parts.join(' ')
    : '';
}

function buildDeployScript(v) {
  const lines = [
    '#Requires -RunAsAdministrator',
    "$ErrorActionPreference = 'Stop'",
    `$serverUrl = ${psQuote(v.serverUrl)}`,
    `$token = ${psQuote(v.token)}`,
    `$agentId = ${psQuote(v.agentId)}`,
    `$allowedRoots = @(${v.roots.map(psQuote).join(', ')})`,
    "$zipUrl = $serverUrl.TrimEnd('/') + '/api/public/agent-download'",
    "$work = Join-Path $env:TEMP ('wpscloudkit-' + [guid]::NewGuid().ToString('N'))",
    'New-Item -ItemType Directory -Force -Path $work | Out-Null',
    'try {',
    "    $zip = Join-Path $work 'agent.zip'",
    '    Invoke-WebRequest -Uri $zipUrl -OutFile $zip -UseBasicParsing',
    '    Expand-Archive -Path $zip -DestinationPath $work -Force',
    '    $agentParams = @{ ServerUrl = $serverUrl; Token = $token }',
    '    if ($allowedRoots.Count -gt 0) { $agentParams.AllowedRoots = $allowedRoots }',
    '    if ($agentId) { $agentParams.AgentId = $agentId }',
  ];
  if (v.serviceName) lines.push(`    $agentParams.ServiceName = ${psQuote(v.serviceName)}`);
  if (v.displayName) lines.push(`    $agentParams.DisplayName = ${psQuote(v.displayName)}`);
  if (v.serviceDescription) lines.push(`    $agentParams.ServiceDescription = ${psQuote(v.serviceDescription)}`);
  if (v.exeFileName) lines.push(`    $agentParams.ExeFileName = ${psQuote(v.exeFileName)}`);
  if (v.installDir) lines.push(`    $agentParams.InstallDir = ${psQuote(v.installDir)}`);
  if (v.dataDir) lines.push(`    $agentParams.DataDir = ${psQuote(v.dataDir)}`);
  lines.push(
    "    & (Join-Path $work 'install.ps1') @agentParams",
    '} finally {',
    '    Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue',
    '}',
  );
  let usesHttps = false;
  try {
    usesHttps = new URL(v.serverUrl).protocol === 'https:';
  } catch { /* invalid URL handled by caller */ }
  if (state.deployCaCertBase64 && usesHttps) {
    const insertAt = lines.indexOf('try {') + 1;
    lines.splice(
      insertAt,
      0,
      "    $caCert = Join-Path $work 'lanmonitor-ca.crt'",
      `    [IO.File]::WriteAllBytes($caCert, [Convert]::FromBase64String('${state.deployCaCertBase64}'))`,
      '    & certutil.exe -addstore -f Root $caCert | Out-Null',
      "    if ($LASTEXITCODE -ne 0) { throw '导入监控端 CA 证书失败' }",
    );
  }
  return lines.join('\r\n') + '\r\n';
}

async function copyText(text) {
  try {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch { /* fall through */ }
  try {
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    const ok = document.execCommand('copy');
    document.body.removeChild(ta);
    return ok;
  } catch {
    return false;
  }
}

function applyDeployEntry(index, clearSharedAgentId = false) {
  const entry = (state.deployEntries || [])[index];
  if (!entry) return;
  $('#deploy-token').value = entry.token;
  if (entry.agentId) {
    $('#deploy-agent-id').value = entry.agentId;
  } else if (clearSharedAgentId) {
    $('#deploy-agent-id').value = '';
  }
  updateDeployCommand();
}

async function loadDeployInfo() {
  try {
    const info = await api('/api/admin/deploy-info');
    state.deployCaCertBase64 = info.caCertBase64 || '';

    const entries = [];
    if (info.sharedAgentToken) {
      entries.push({ label: '共享令牌（任意 AgentId）', agentId: '', token: info.sharedAgentToken });
    }
    for (const [id, token] of Object.entries(info.agentTokens || {})) {
      entries.push({ label: '按终端：' + id, agentId: id, token });
    }
    state.deployEntries = entries;

    const picker = $('#deploy-token-picker');
    picker.innerHTML = entries
      .map((e, i) => `<option value="${i}">${esc(e.label)}</option>`)
      .join('');
    $('#deploy-token-picker-wrap').classList.toggle('hidden', entries.length <= 1);
    const selectedEntry = entries[Number(picker.value || 0)] || entries[0];
    $('#deploy-agent-id').value = selectedEntry ? selectedEntry.agentId || '' : '';

    const serverUrl = (info.serverUrl || window.location.origin || '').replace(/\/+$/, '');
    if (serverUrl) {
      $('#deploy-server-url').value = serverUrl;
    }
    if (entries.length > 0) {
      applyDeployEntry(0, true);
    } else {
      $('#deploy-token').value = '';
    }

    const pkg = info.package || {};
    state.deployPackageAvailable = !!pkg.available;
    const link = $('#deploy-package-link');
    link.classList.toggle('hidden', !pkg.available);
    $('#deploy-package-info').textContent = pkg.available
      ? `（${(pkg.size / 1048576).toFixed(1)} MB，含安装脚本）`
      : '未配置 Agent 安装包';

    updateDeployCommand();
  } catch (e) {
    $('#deploy-msg').textContent = '加载部署信息失败：' + e.message;
  }
}

const VIEW_META = {
  monitor: { title: '终端监控', subtitle: '实时查看局域网内各终端的使用情况' },
  deploy: { title: '部署 Agent', subtitle: '下载安装包、复制安装命令或生成一键部署脚本' },
  account: { title: '账户设置', subtitle: '修改管理员登录账号与密码' },
};

function renderAccountView() {
  const current = $('#account-current');
  if (!current) return;
  const source = state.adminCustom ? '自定义' : '来自 server.json 默认配置';
  current.textContent = `当前登录账号：${state.user || ''}（${source}）`;
  const input = $('#account-new-username');
  if (input) {
    input.placeholder = state.user || 'admin';
  }
}

function switchView(view) {
  const target = VIEW_META[view] ? view : 'monitor';
  document.querySelectorAll('.nav-item').forEach((b) =>
    b.classList.toggle('active', b.dataset.view === target));
  $('#view-monitor').classList.toggle('hidden', target !== 'monitor');
  $('#view-deploy').classList.toggle('hidden', target !== 'deploy');
  $('#view-account').classList.toggle('hidden', target !== 'account');
  if (target === 'account') {
    renderAccountView();
  }
  $('#page-title').textContent = VIEW_META[target].title;
  $('#page-subtitle').textContent = VIEW_META[target].subtitle;
}

document.querySelectorAll('.nav-item').forEach((b) =>
  b.addEventListener('click', () => switchView(b.dataset.view)));

const CREDENTIAL_ERRORS = {
  current_password_incorrect: '当前密码不正确',
  invalid_username: '账号长度需为 1~64 个字符，且不能包含控制字符',
  invalid_password_length: '新密码长度需为 8~128 个字符',
  password_mismatch: '两次输入的新密码不一致',
  no_changes: '账号和密码都没有变化',
  invalid_json: '请求格式错误',
};

$('#account-form').addEventListener('submit', async (ev) => {
  ev.preventDefault();
  const msg = $('#account-msg');
  msg.textContent = '';

  const currentPassword = $('#account-current-password').value;
  const username = $('#account-new-username').value.trim();
  const newPassword = $('#account-new-password').value;
  const confirmPassword = $('#account-confirm-password').value;

  if (!currentPassword) {
    msg.textContent = '请输入当前密码';
    return;
  }
  if (newPassword && newPassword.length < 8) {
    msg.textContent = '新密码至少 8 位';
    return;
  }
  if (newPassword !== confirmPassword) {
    msg.textContent = '两次输入的新密码不一致';
    return;
  }
  if (!username && !newPassword) {
    msg.textContent = '请填写新账号或新密码';
    return;
  }

  msg.textContent = '保存中...';
  try {
    const r = await api('/api/admin/credentials', {
      method: 'PUT',
      body: JSON.stringify({ currentPassword, username, newPassword, confirmPassword }),
    });
    showLogin();
    $('#login-user').value = r.user || '';
    $('#login-pass').value = '';
    $('#login-info').textContent = '账号信息已更新，请使用新账号和新密码重新登录。';
    $('#login-error').textContent = '';
  } catch (e) {
    msg.textContent = CREDENTIAL_ERRORS[e.message] || ('保存失败：' + e.message);
  }
});

$('#btn-account-reset').addEventListener('click', () => {
  $('#account-form').reset();
  $('#account-msg').textContent = '';
  renderAccountView();
});

$('#btn-toggle-token').addEventListener('click', () => {
  const input = $('#deploy-token');
  const show = input.type === 'password';
  input.type = show ? 'text' : 'password';
  $('#btn-toggle-token').textContent = show ? '隐藏' : '显示';
});

for (const id of [
  '#deploy-server-url', '#deploy-agent-id', '#deploy-token', '#deploy-allowed-roots',
  '#deploy-service-name', '#deploy-display-name', '#deploy-service-description',
  '#deploy-exe-file-name', '#deploy-install-dir', '#deploy-data-dir',
]) {
  $(id).addEventListener('input', updateDeployCommand);
}
$('#deploy-agent-id').addEventListener('input', (ev) => {
  // 防止浏览器自动填充/误粘贴把 URL 等非 ID 内容写进终端标识
  if (/^https?:\/\//i.test(ev.target.value.trim())) {
    ev.target.value = '';
    updateDeployCommand();
  }
});

$('#deploy-token-picker').addEventListener('change', (ev) => {
  applyDeployEntry(Number(ev.target.value));
});

$('#btn-deploy-copy').addEventListener('click', async () => {
  const v = getDeployValues();
  if (!v.serverUrl || !v.token) {
    $('#deploy-msg').textContent = '请先填写监控端地址和令牌';
    return;
  }
  const ok = await copyText($('#deploy-command').textContent);
  $('#deploy-msg').textContent = ok ? '已复制到剪贴板' : '复制失败，请手动选择命令文本复制';
});

$('#btn-deploy-script').addEventListener('click', () => {
  const v = getDeployValues();
  if (!v.serverUrl || !v.token) {
    $('#deploy-msg').textContent = '请先填写监控端地址和令牌';
    return;
  }
  if (!state.deployPackageAvailable) {
    $('#deploy-msg').textContent = '服务端尚未配置 Agent 安装包，无法使用一键脚本';
    return;
  }
  const script = buildDeployScript(v);
  const safeName = (v.agentId || 'agent').replace(/[^A-Za-z0-9._-]/g, '_');
  const blob = new Blob(['\ufeff' + script], { type: 'text/plain;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `deploy-${safeName}.ps1`;
  document.body.appendChild(a);
  a.click();
  document.body.removeChild(a);
  URL.revokeObjectURL(url);
  $('#deploy-msg').textContent =
    `已下载 deploy-${safeName}.ps1，请在终端以管理员身份运行：powershell -ExecutionPolicy Bypass -File deploy-${safeName}.ps1`;
});

async function init() {
  refreshAgentDownload();
  try {
    const me = await api('/api/admin/me');
    state.user = me.user;
    state.adminCustom = !!me.customized;
    showApp();
    await refreshAll();
    await loadDeployInfo();
  } catch {
    showLogin();
  }
}

setInterval(async () => {
  if (!state.user) return;
  try {
    await refreshAll();
    if (state.currentAgent && ['files', 'web', 'apps', 'wechat', 'requests'].includes(state.currentTab)) {
      if (document.activeElement !== $('#search-input')) {
        await loadHostData();
      }
    }
  } catch { /* 轮询失败保持静默，401 时会自动回到登录页 */ }
}, 15000);

init();
