import http from 'node:http';
import https from 'node:https';
import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { randomBytes, randomUUID, scryptSync, timingSafeEqual } from 'node:crypto';
import { loadConfig, resolveConfigPath } from './config.js';
import { Store, isoNow } from './store.js';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const PUBLIC_DIR = path.join(__dirname, 'public');
const COOKIE_NAME = 'lm_session';
const JSON_BODY_LIMIT = 1024 * 1024;

const MIME = {
  '.html': 'text/html; charset=utf-8',
  '.js': 'text/javascript; charset=utf-8',
  '.css': 'text/css; charset=utf-8',
  '.json': 'application/json; charset=utf-8',
  '.png': 'image/png',
  '.svg': 'image/svg+xml',
  '.ico': 'image/x-icon',
};

// ---------- 启动与配置 ----------

const configPath = resolveConfigPath();
if (!fs.existsSync(configPath)) {
  console.error(`Config file not found: ${configPath}. Set LANMONITOR_SERVER_CONFIG or create server.json.`);
  process.exit(2);
}

let cfg;
try {
  cfg = loadConfig(configPath);
} catch (err) {
  console.error('Failed to load config: ' + err.message);
  process.exit(2);
}

if (!cfg.adminPassword) {
  console.error('Server:AdminPassword is not configured.');
  process.exit(2);
}

if (!cfg.sharedAgentToken && Object.keys(cfg.agentTokens).length === 0) {
  console.error('No agent token configured (SharedAgentToken / AgentTokens).');
  process.exit(2);
}

let listenUrl;
try {
  listenUrl = new URL(cfg.listenUrl);
} catch {
  console.error(`Invalid Server:ListenUrl: ${cfg.listenUrl}`);
  process.exit(2);
}

if (listenUrl.protocol !== 'http:' && listenUrl.protocol !== 'https:') {
  console.error(`Server:ListenUrl must use http:// or https://, got ${listenUrl.protocol}`);
  process.exit(2);
}
if (Boolean(cfg.tlsCert) !== Boolean(cfg.tlsKey)) {
  console.error('TlsCert and TlsKey must be configured together.');
  process.exit(2);
}
const tlsConfigured = Boolean(cfg.tlsCert && cfg.tlsKey);
if (listenUrl.protocol === 'https:' && !tlsConfigured) {
  console.error('Server:ListenUrl is https:// but TlsCert/TlsKey are not configured.');
  process.exit(2);
}
if (listenUrl.protocol === 'http:' && tlsConfigured) {
  console.error('Server:ListenUrl is http:// but TlsCert/TlsKey are configured; use https:// or remove TLS settings.');
  process.exit(2);
}
if (!tlsConfigured && cfg.tlsCaCert) {
  console.error('TlsCaCert is configured but TLS is not enabled.');
  process.exit(2);
}

let httpsOptions = null;
let caCertBase64 = '';
if (tlsConfigured) {
  try {
    httpsOptions = {
      cert: fs.readFileSync(cfg.tlsCert),
      key: fs.readFileSync(cfg.tlsKey),
      minVersion: 'TLSv1.2',
    };
  } catch (err) {
    console.error('Failed to load TLS certificate/key: ' + err.message);
    process.exit(2);
  }
}
if (cfg.tlsCaCert) {
  try {
    caCertBase64 = fs.readFileSync(cfg.tlsCaCert).toString('base64');
  } catch (err) {
    console.error('Failed to load TLS CA certificate for deployment bootstrap: ' + err.message);
  }
}

const useTls = Boolean(httpsOptions);
const listenPort = Number(listenUrl.port || (useTls ? 443 : 80));
const listenHost = listenUrl.hostname;

const store = new Store(cfg.databasePath);
const sessions = new Map();

const ADMIN_CREDENTIAL_KEY = 'admin_credential';

function getAdminCredential() {
  try {
    const raw = store.getMeta(ADMIN_CREDENTIAL_KEY);
    if (raw) {
      const parsed = JSON.parse(raw);
      if (
        parsed &&
        typeof parsed.username === 'string' &&
        typeof parsed.salt === 'string' &&
        typeof parsed.hash === 'string'
      ) {
        return {
          username: parsed.username,
          salt: Buffer.from(parsed.salt, 'base64'),
          hash: Buffer.from(parsed.hash, 'base64'),
          stored: true,
        };
      }
    }
  } catch {
    // 回退到 server.json 中的默认账号
  }

  return {
    username: cfg.adminUser,
    password: cfg.adminPassword,
    stored: false,
  };
}

function verifyAdminPassword(cred, password) {
  if (cred.stored) {
    try {
      const derived = scryptSync(String(password ?? ''), cred.salt, cred.hash.length);
      return derived.length === cred.hash.length && timingSafeEqual(derived, cred.hash);
    } catch {
      return false;
    }
  }

  return fixedEqual(password ?? '', cred.password);
}

function createStoredAdminCredential(username, password) {
  const salt = randomBytes(16);
  const hash = scryptSync(password, salt, 64);
  return {
    username,
    salt: salt.toString('base64'),
    hash: hash.toString('base64'),
    updatedAt: new Date().toISOString(),
  };
}

// ---------- 通用工具 ----------

function fixedEqual(a, b) {
  const ba = Buffer.from(String(a ?? ''), 'utf8');
  const bb = Buffer.from(String(b ?? ''), 'utf8');
  if (ba.length !== bb.length) {
    return false;
  }

  return timingSafeEqual(ba, bb);
}

function decodeParam(value) {
  try {
    return decodeURIComponent(value);
  } catch {
    return value;
  }
}

function clipText(value, maxLength) {
  if (value === null || value === undefined) {
    return '';
  }

  return String(value).slice(0, maxLength);
}

function getCookie(req, name) {
  const header = req.headers.cookie;
  if (!header) {
    return null;
  }

  for (const part of header.split(';')) {
    const idx = part.indexOf('=');
    if (idx < 0) {
      continue;
    }

    const key = part.slice(0, idx).trim();
    if (key === name) {
      return decodeParam(part.slice(idx + 1).trim());
    }
  }

  return null;
}

function remoteIp(req) {
  return req.socket.remoteAddress || null;
}

function cookieSecure(req) {
  return req.socket && req.socket.encrypted ? '; Secure' : '';
}

function sendJson(res, status, obj, headers = {}) {
  const body = Buffer.from(JSON.stringify(obj), 'utf8');
  res.writeHead(status, {
    'Content-Type': 'application/json; charset=utf-8',
    'Content-Length': body.length,
    ...headers,
  });
  res.end(body);
}

function httpError(statusCode, message) {
  return Object.assign(new Error(message), { statusCode });
}

function readBody(req, limit) {
  return new Promise((resolve, reject) => {
    const declared = Number(req.headers['content-length'] || 0);
    if (declared > limit) {
      req.resume();
      reject(httpError(413, 'payload_too_large'));
      return;
    }

    let size = 0;
    const chunks = [];
    let done = false;

    const onData = (chunk) => {
      if (done) {
        return;
      }

      size += chunk.length;
      if (size > limit) {
        done = true;
        req.removeListener('data', onData);
        req.removeListener('end', onEnd);
        reject(httpError(413, 'payload_too_large'));
        req.resume();
        return;
      }

      chunks.push(chunk);
    };

    const onEnd = () => {
      if (!done) {
        done = true;
        resolve(Buffer.concat(chunks));
      }
    };

    req.on('data', onData);
    req.on('end', onEnd);
    req.on('error', (err) => {
      if (!done) {
        done = true;
        reject(err);
      }
    });
  });
}

async function readJson(req, limit) {
  const body = await readBody(req, limit);
  const text = body.toString('utf8');
  if (!text.trim()) {
    throw httpError(400, 'invalid_json');
  }

  try {
    return JSON.parse(text);
  } catch {
    throw httpError(400, 'invalid_json');
  }
}

function parseIntStrict(value) {
  if (typeof value !== 'string' || !/^-?\d+$/.test(value)) {
    return null;
  }

  const n = Number(value);
  return Number.isSafeInteger(n) ? n : null;
}

// ---------- 公开接口（无需登录） ----------

function resolveAgentPackage() {
  for (const candidate of cfg.agentPackageCandidates || []) {
    try {
      const stat = fs.statSync(candidate);
      if (stat.isFile()) {
        return { path: candidate, size: stat.size };
      }
    } catch {
      // 尝试下一个候选路径
    }
  }

  return null;
}

function handlePublicApi(req, res, url, method) {
  if (url.pathname === '/api/public/agent-package' && method === 'GET') {
    const pkg = resolveAgentPackage();
    sendJson(
      res,
      200,
      pkg
        ? { available: true, filename: 'LanMonitor-Agent.zip', size: pkg.size }
        : { available: false, filename: null, size: null },
    );
    return;
  }

  if (
    url.pathname === '/api/public/agent-download' &&
    (method === 'GET' || method === 'HEAD')
  ) {
    const pkg = resolveAgentPackage();
    if (!pkg) {
      sendJson(res, 404, { error: 'agent_package_not_configured' });
      return;
    }

    res.writeHead(200, {
      'Content-Type': 'application/zip',
      'Content-Length': pkg.size,
      'Content-Disposition': 'attachment; filename="LanMonitor-Agent.zip"',
      'Cache-Control': 'no-store',
    });
    if (method === 'HEAD') {
      res.end();
      return;
    }

    const stream = fs.createReadStream(pkg.path);
    stream.on('error', () => {
      try {
        res.destroy();
      } catch {
        // ignore
      }
    });
    stream.pipe(res);
    return;
  }

  sendJson(res, 404, { error: 'not_found' });
}

// ---------- 认证 ----------

function authenticateAgent(req, url) {
  const header = req.headers.authorization || '';
  const match = /^Bearer\s+(.+)$/i.exec(header);
  if (!match) {
    return null;
  }

  const token = match[1].trim();
  if (!token) {
    return null;
  }

  let agentId = req.headers['x-agent-id'];
  if (Array.isArray(agentId)) {
    agentId = agentId[0];
  }

  if (!agentId) {
    agentId = url.searchParams.get('agent_id') || '';
  }

  agentId = String(agentId || '').trim();
  if (!agentId) {
    return null;
  }

  if (cfg.sharedAgentToken && fixedEqual(token, cfg.sharedAgentToken)) {
    return agentId;
  }

  const expected = cfg.agentTokens[agentId];
  if (expected && fixedEqual(token, expected)) {
    return agentId;
  }

  return null;
}

function requireAgent(req, res, url) {
  const agentId = authenticateAgent(req, url);
  if (!agentId) {
    sendJson(res, 401, { error: 'unauthorized' });
    return null;
  }

  return agentId;
}

function getSession(req) {
  const sid = getCookie(req, COOKIE_NAME);
  if (!sid) {
    return null;
  }

  const session = sessions.get(sid);
  if (!session) {
    return null;
  }

  if (session.expiresAt <= Date.now()) {
    sessions.delete(sid);
    return null;
  }

  return { sid, user: session.user };
}

// ---------- Agent API ----------

async function handleAgentApi(req, res, url, method) {
  const pathname = url.pathname;

  if (method === 'POST' && pathname === '/api/v1/report') {
    const agentId = requireAgent(req, res, url);
    if (!agentId) {
      return;
    }

    const report = await readJson(req, cfg.maxReportBytes);
    if (!report || typeof report !== 'object' || Array.isArray(report)) {
      sendJson(res, 400, { error: 'empty_body' });
      return;
    }

    if (report.agent_id && String(report.agent_id) !== agentId) {
      sendJson(res, 403, { error: 'agent_id_mismatch' });
      return;
    }

    const now = new Date();
    store.touchAgent(agentId, remoteIp(req), true, now);
    const inserted = store.insertReport(agentId, report, now);
    sendJson(res, 200, { ok: true, duplicate: !inserted });
    return;
  }

  if (method === 'POST' && pathname === '/api/v1/wechat/messages') {
    const agentId = requireAgent(req, res, url);
    if (!agentId) {
      return;
    }

    const body = await readJson(req, cfg.maxReportBytes);
    if (!body || typeof body !== 'object' || !Array.isArray(body.messages)) {
      sendJson(res, 400, { error: 'invalid_messages' });
      return;
    }

    if (body.messages.length > 500) {
      sendJson(res, 400, { error: 'too_many_messages' });
      return;
    }

    const now = new Date();
    const rows = [];
    for (const m of body.messages) {
      if (!m || typeof m !== 'object') {
        continue;
      }

      const chatId = clipText(m.chatId, 200);
      const content = typeof m.content === 'string' ? m.content : '';
      const msgUid = clipText(m.msgUid, 200);
      const sentAtRaw = typeof m.sentAt === 'string' ? m.sentAt.trim() : '';
      const sentDate = new Date(sentAtRaw);
      if (!chatId || !content || !msgUid || Number.isNaN(sentDate.getTime())) {
        continue;
      }

      rows.push({
        accountWxid: clipText(m.accountWxid, 100),
        chatId,
        chatName: clipText(m.chatName, 200),
        senderWxid: clipText(m.senderWxid, 100),
        senderName: clipText(m.senderName, 200),
        direction: m.direction === 'out' ? 'out' : m.direction === 'in' ? 'in' : '',
        msgType: Number.isInteger(m.msgType) ? m.msgType : 1,
        content: content.slice(0, 20000),
        sentAt: isoNow(sentDate),
        msgUid,
      });
    }

    if (rows.length === 0) {
      sendJson(res, 400, { error: 'no_valid_messages' });
      return;
    }

    store.touchAgent(agentId, remoteIp(req), false, now);
    const inserted = store.insertWechatMessages(agentId, rows, now);
    sendJson(res, 200, { ok: true, received: rows.length, inserted });
    return;
  }

  if (method === 'GET' && pathname === '/api/v1/requests') {
    const agentId = requireAgent(req, res, url);
    if (!agentId) {
      return;
    }

    const cfgVersion = parseIntStrict(url.searchParams.get('cfgv'));
    store.touchAgent(agentId, remoteIp(req), false, new Date());
    if (cfgVersion !== null && cfgVersion >= 0) {
      store.updateAgentConfigAck(agentId, cfgVersion);
    }
    const rows = store.getPendingRequests(agentId);
    const settings = store.getAgentSettingsForPoll(agentId);
    sendJson(res, 200, {
      requests: rows.map((r) => ({ id: r.id, path: r.path, mode: r.mode })),
      settings,
      commands: store.takePendingCommands(agentId),
    });
    return;
  }

  if (method === 'POST' && pathname === '/api/v1/file-chunk') {
    const agentId = requireAgent(req, res, url);
    if (!agentId) {
      return;
    }

    const requestId = url.searchParams.get('request_id') || '';
    const seq = parseIntStrict(url.searchParams.get('seq'));
    const total = parseIntStrict(url.searchParams.get('total'));
    if (
      seq === null ||
      total === null ||
      total <= 0 ||
      total > 100000 ||
      seq < 0 ||
      seq >= total
    ) {
      sendJson(res, 400, { error: 'bad_chunk_params' });
      return;
    }

    const partial =
      (url.searchParams.get('partial') || '').toLowerCase() === 'true';
    const request = store.getRequest(requestId);
    if (!request) {
      sendJson(res, 404, { error: 'request_not_found' });
      return;
    }

    if (request.agentId !== agentId) {
      sendJson(res, 403, { error: 'request_agent_mismatch' });
      return;
    }

    if (request.status !== 'pending') {
      sendJson(res, 200, { ok: true, ignored: true });
      return;
    }

    const data = await readBody(req, cfg.maxChunkBytes);
    store.saveChunk(requestId, seq, total, partial, data, new Date());
    sendJson(res, 200, { ok: true });
    return;
  }

  const resultMatch = /^\/api\/v1\/requests\/([^/]+)\/result$/.exec(pathname);
  if (method === 'POST' && resultMatch) {
    const agentId = requireAgent(req, res, url);
    if (!agentId) {
      return;
    }

    const requestId = decodeParam(resultMatch[1]);
    const request = store.getRequest(requestId);
    if (!request) {
      sendJson(res, 404, { error: 'request_not_found' });
      return;
    }

    if (request.agentId !== agentId) {
      sendJson(res, 403, { error: 'request_agent_mismatch' });
      return;
    }

    const result = await readJson(req, JSON_BODY_LIMIT);
    if (!result || typeof result !== 'object' || typeof result.status !== 'string' || !result.status.trim()) {
      sendJson(res, 400, { error: 'missing_status' });
      return;
    }

    const rawSize = result.size;
    const size =
      rawSize === undefined || rawSize === null || rawSize === ''
        ? null
        : Number.isFinite(Number(rawSize))
          ? Math.trunc(Number(rawSize))
          : null;
    const sha =
      typeof result.sha256 === 'string' && result.sha256.trim()
        ? result.sha256.trim()
        : null;
    const error = typeof result.error === 'string' && result.error ? result.error : null;

    store.finalizeRequest(requestId, result.status, error, size, sha, new Date(), cfg.maxFileSizeBytes);
    const updated = store.getRequest(requestId);
    sendJson(res, 200, {
      ok: true,
      status: updated ? updated.status : null,
      error: updated ? updated.error : null,
    });
    return;
  }

  if (method === 'POST' && pathname === '/api/v1/agent/state') {
    const agentId = requireAgent(req, res, url);
    if (!agentId) {
      return;
    }

    const body = await readJson(req, JSON_BODY_LIMIT);
    if (!body || typeof body !== 'object' || !Array.isArray(body.allowedRoots)) {
      sendJson(res, 400, { error: 'allowed_roots_required' });
      return;
    }

    const roots = [];
    for (const item of body.allowedRoots) {
      if (typeof item === 'string' && item.trim()) {
        roots.push(item.trim());
      }
    }

    const lookback = Number(body.historyLookbackDays);
    const state = {
      allowedRoots: roots,
      requirePathInHistory:
        body.requirePathInHistory === undefined ? true : !!body.requirePathInHistory,
      historyLookbackDays:
        Number.isFinite(lookback) && lookback >= 1 ? Math.min(Math.floor(lookback), 365) : 7,
    };
    const now = new Date();
    store.touchAgent(agentId, remoteIp(req), false, now);
    store.saveAgentState(agentId, state, now);
    sendJson(res, 200, { ok: true });
    return;
  }

  sendJson(res, 404, { error: 'not_found' });
}

// ---------- 管理端 API ----------

async function handleAdminApi(req, res, url, method) {
  const pathname = url.pathname;

  if (method === 'POST' && pathname === '/api/admin/login') {
    const body = await readJson(req, JSON_BODY_LIMIT);
    if (!body || typeof body !== 'object') {
      sendJson(res, 400, { error: 'invalid_json' });
      return;
    }

    const cred = getAdminCredential();
    const userOk = fixedEqual(body.username ?? '', cred.username);
    const passOk = verifyAdminPassword(cred, body.password ?? '');
    if (!userOk || !passOk) {
      sendJson(res, 401, { error: 'invalid_credentials' });
      return;
    }

    const ttlMs = Math.max(1, cfg.sessionHours) * 3600 * 1000;
    const sid = randomBytes(32).toString('base64url');
    sessions.set(sid, { user: cred.username, expiresAt: Date.now() + ttlMs });
    res.setHeader(
      'Set-Cookie',
      `${COOKIE_NAME}=${sid}; HttpOnly; SameSite=Lax; Path=/; Max-Age=${Math.floor(ttlMs / 1000)}${cookieSecure(req)}`,
    );
    sendJson(res, 200, { ok: true, user: cred.username, customized: cred.stored });
    return;
  }

  if (method === 'POST' && pathname === '/api/admin/logout') {
    const sid = getCookie(req, COOKIE_NAME);
    if (sid) {
      sessions.delete(sid);
    }

    res.setHeader(
      'Set-Cookie',
      `${COOKIE_NAME}=; HttpOnly; SameSite=Lax; Path=/; Max-Age=0${cookieSecure(req)}`,
    );
    sendJson(res, 200, { ok: true });
    return;
  }

  const session = getSession(req);
  if (!session) {
    sendJson(res, 401, { error: 'unauthorized' });
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/me') {
    sendJson(res, 200, {
      user: session.user,
      customized: !!store.getMeta(ADMIN_CREDENTIAL_KEY),
    });
    return;
  }

  if (method === 'PUT' && pathname === '/api/admin/credentials') {
    const body = await readJson(req, JSON_BODY_LIMIT);
    if (!body || typeof body !== 'object') {
      sendJson(res, 400, { error: 'invalid_json' });
      return;
    }

    const cred = getAdminCredential();
    const currentPassword = typeof body.currentPassword === 'string' ? body.currentPassword : '';
    if (!verifyAdminPassword(cred, currentPassword)) {
      sendJson(res, 400, { error: 'current_password_incorrect' });
      return;
    }

    const usernameInput = typeof body.username === 'string' ? body.username.trim() : '';
    const username = usernameInput || cred.username;
    if (
      username.length < 1 ||
      username.length > 64 ||
      /[\u0000-\u001f\u007f]/.test(username)
    ) {
      sendJson(res, 400, { error: 'invalid_username' });
      return;
    }

    const newPassword = typeof body.newPassword === 'string' ? body.newPassword : '';
    if (newPassword && (newPassword.length < 8 || newPassword.length > 128)) {
      sendJson(res, 400, { error: 'invalid_password_length' });
      return;
    }

    if (newPassword) {
      const confirmPassword = typeof body.confirmPassword === 'string' ? body.confirmPassword : '';
      if (newPassword !== confirmPassword) {
        sendJson(res, 400, { error: 'password_mismatch' });
        return;
      }
    }

    const passwordChanged = newPassword.length > 0;
    const usernameChanged = username !== cred.username;
    if (!passwordChanged && !usernameChanged) {
      sendJson(res, 400, { error: 'no_changes' });
      return;
    }

    const nextPassword = passwordChanged ? newPassword : currentPassword;
    store.setMeta(
      ADMIN_CREDENTIAL_KEY,
      JSON.stringify(createStoredAdminCredential(username, nextPassword)),
    );

    // 账号信息变更后清除所有登录会话，要求使用新账号密码重新登录
    sessions.clear();
    res.setHeader(
      'Set-Cookie',
      `${COOKIE_NAME}=; HttpOnly; SameSite=Lax; Path=/; Max-Age=0${cookieSecure(req)}`,
    );
    sendJson(res, 200, { ok: true, user: username, relogin: true });
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/deploy-info') {
    const pkg = resolveAgentPackage();
    const forwardedProto = String(req.headers['x-forwarded-proto'] || '')
      .split(',')[0]
      .trim();
    const proto = forwardedProto || (req.socket && req.socket.encrypted ? 'https' : 'http');
    const host = String(req.headers['x-forwarded-host'] || req.headers.host || '127.0.0.1');
    sendJson(
      res,
      200,
      {
        serverUrl: `${proto}://${host}`,
        sharedAgentToken: cfg.sharedAgentToken || '',
        caCertBase64,
        agentTokens: cfg.agentTokens || {},
        package: pkg
          ? { available: true, filename: 'LanMonitor-Agent.zip', size: pkg.size }
          : { available: false, filename: null, size: null },
      },
      { 'Cache-Control': 'no-store' },
    );
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/overview') {
    sendJson(res, 200, store.getOverview());
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/wechat/chats') {
    const agentId = String(url.searchParams.get('agent_id') || '').trim();
    if (!agentId) {
      sendJson(res, 400, { error: 'agent_id_required' });
      return;
    }

    sendJson(res, 200, { chats: store.getWechatChats(agentId) });
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/wechat/messages') {
    const agentId = String(url.searchParams.get('agent_id') || '').trim();
    if (!agentId) {
      sendJson(res, 400, { error: 'agent_id_required' });
      return;
    }

    const chatId = String(url.searchParams.get('chat_id') || '').trim() || null;
    const q = String(url.searchParams.get('q') || '').trim() || null;
    const limitRaw = parseIntStrict(url.searchParams.get('limit'));
    const offsetRaw = parseIntStrict(url.searchParams.get('offset'));
    const limit = Math.min(200, Math.max(1, limitRaw ?? 100));
    const offset = Math.max(0, offsetRaw ?? 0);
    sendJson(
      res,
      200,
      store.getWechatMessages({ agentId, chatId, q, limit, offset }),
    );
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/agents') {
    const activeMinutes = parseIntStrict(url.searchParams.get('active_minutes'));
    sendJson(res, 200, { agents: store.getAgents(activeMinutes) });
    return;
  }

  const agentDeleteMatch = /^\/api\/admin\/agents\/([^/]+)$/.exec(pathname);
  if (agentDeleteMatch && method === 'DELETE') {
    const agentId = decodeParam(agentDeleteMatch[1]);
    if (!store.deleteAgent(agentId)) {
      sendJson(res, 404, { error: 'unknown_agent' });
      return;
    }

    sendJson(res, 200, { ok: true });
    return;
  }

  const agentAliasMatch = /^\/api\/admin\/agents\/([^/]+)\/alias$/.exec(pathname);
  if (agentAliasMatch && method === 'PUT') {
    const agentId = decodeParam(agentAliasMatch[1]);
    if (!store.agentExists(agentId)) {
      sendJson(res, 404, { error: 'unknown_agent' });
      return;
    }

    const body = await readJson(req, JSON_BODY_LIMIT);
    if (!body || typeof body !== 'object' || typeof body.alias !== 'string') {
      sendJson(res, 400, { error: 'alias_required' });
      return;
    }

    const alias = body.alias.trim().slice(0, 100);
    store.setAgentAlias(agentId, alias);
    sendJson(res, 200, { ok: true, agentId, alias: alias || null });
    return;
  }

  const agentSettingsMatch = /^\/api\/admin\/agents\/([^/]+)\/settings$/.exec(pathname);
  if (agentSettingsMatch && method === 'GET') {
    const agentId = decodeParam(agentSettingsMatch[1]);
    if (!store.agentExists(agentId)) {
      sendJson(res, 404, { error: 'unknown_agent' });
      return;
    }

    sendJson(res, 200, store.getAgentSettings(agentId));
    return;
  }

  if (agentSettingsMatch && method === 'PUT') {
    const agentId = decodeParam(agentSettingsMatch[1]);
    if (!store.agentExists(agentId)) {
      sendJson(res, 404, { error: 'unknown_agent' });
      return;
    }

    const body = await readJson(req, JSON_BODY_LIMIT);
    if (!body || typeof body !== 'object' || !Array.isArray(body.allowedRoots)) {
      sendJson(res, 400, { error: 'allowed_roots_required' });
      return;
    }

    const roots = [];
    for (const item of body.allowedRoots) {
      if (typeof item !== 'string') {
        continue;
      }

      const trimmed = item.trim();
      if (trimmed && trimmed.length <= 1000 && !/[\r\n\0]/.test(trimmed)) {
        roots.push(trimmed);
      }
    }

    if (roots.length === 0) {
      sendJson(res, 400, { error: 'allowed_roots_required' });
      return;
    }

    const lookback = Number(body.historyLookbackDays);
    const settings = {
      allowedRoots: roots,
      requirePathInHistory: body.requirePathInHistory === undefined ? true : !!body.requirePathInHistory,
      historyLookbackDays:
        Number.isFinite(lookback) && lookback >= 1 ? Math.min(Math.floor(lookback), 365) : 7,
    };
    const saved = store.saveAgentSettings(agentId, settings, session.user, new Date());
    sendJson(res, 200, saved);
    return;
  }

  const agentSyncMatch = /^\/api\/admin\/agents\/([^/]+)\/sync$/.exec(pathname);
  if (agentSyncMatch && method === 'POST') {
    const agentId = decodeParam(agentSyncMatch[1]);
    if (!store.agentExists(agentId)) {
      sendJson(res, 404, { error: 'unknown_agent' });
      return;
    }

    const cmdId = store.createCommand(agentId, 'collect_now', session.user, new Date());
    sendJson(res, 200, { ok: true, id: cmdId });
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/events') {
    const agentId = url.searchParams.get('agent_id') || '';
    const type = url.searchParams.get('type') || '';
    if (!agentId) {
      sendJson(res, 400, { error: 'agent_id_required' });
      return;
    }

    if (type !== 'files' && type !== 'web' && type !== 'apps') {
      sendJson(res, 400, { error: 'bad_type' });
      return;
    }

    const page = store.getEvents(agentId, type, {
      since: url.searchParams.get('since') || '',
      until: url.searchParams.get('until') || '',
      q: url.searchParams.get('q') || '',
      limit: parseIntStrict(url.searchParams.get('limit')) ?? 0,
      offset: parseIntStrict(url.searchParams.get('offset')) ?? 0,
    });
    sendJson(res, 200, { total: page.total, items: page.items });
    return;
  }

  if (method === 'POST' && pathname === '/api/admin/requests') {
    const body = await readJson(req, JSON_BODY_LIMIT);
    if (!body || typeof body !== 'object' || !body.agentId || !body.path) {
      sendJson(res, 400, { error: 'agent_id_and_path_required' });
      return;
    }

    const mode = (body.mode ? String(body.mode).trim().toLowerCase() : 'meta') || 'meta';
    if (mode !== 'meta' && mode !== 'preview' && mode !== 'download') {
      sendJson(res, 400, { error: 'bad_mode' });
      return;
    }

    const agentId = String(body.agentId);
    if (!store.agentExists(agentId)) {
      sendJson(res, 400, { error: 'unknown_agent' });
      return;
    }

    const id = randomUUID().replace(/-/g, '');
    store.createRequest(id, agentId, String(body.path).trim(), mode, session.user, new Date());
    sendJson(res, 200, { id, status: 'pending' });
    return;
  }

  if (method === 'GET' && pathname === '/api/admin/requests') {
    const agentId = url.searchParams.get('agent_id') || '';
    const status = url.searchParams.get('status') || '';
    const limit = parseIntStrict(url.searchParams.get('limit')) ?? 100;
    const rows = store.getRequests(agentId || null, status || null, limit);
    sendJson(res, 200, { requests: rows });
    return;
  }

  const contentMatch = /^\/api\/admin\/requests\/([^/]+)\/content$/.exec(pathname);
  if (method === 'GET' && contentMatch) {
    const id = decodeParam(contentMatch[1]);
    const request = store.getRequest(id);
    if (!request) {
      sendJson(res, 404, { error: 'request_not_found' });
      return;
    }

    const content = store.getContent(id);
    if (!content) {
      sendJson(res, 404, { error: 'content_not_found' });
      return;
    }

    const download = (url.searchParams.get('download') || '') === '1';
    const headers = {
      'Content-Type': 'application/octet-stream',
      'Content-Length': content.data.length,
      'X-Truncated': content.truncated ? '1' : '0',
    };
    if (download) {
      const originalName = path.win32.basename(String(request.path || '')) || `file-${id}`;
      const asciiFallback =
        originalName.replace(/[^\x20-\x7E]/g, '_').replace(/["\\;]/g, '_') || `file-${id}`;
      headers['Content-Disposition'] =
        `attachment; filename="${asciiFallback}"; filename*=UTF-8''${encodeURIComponent(originalName)}`;
    }

    res.writeHead(200, headers);
    res.end(content.data);
    return;
  }

  const requestMatch = /^\/api\/admin\/requests\/([^/]+)$/.exec(pathname);
  if (method === 'DELETE' && requestMatch) {
    const id = decodeParam(requestMatch[1]);
    if (!store.deleteRequest(id)) {
      sendJson(res, 404, { error: 'request_not_found' });
      return;
    }

    sendJson(res, 200, { ok: true });
    return;
  }

  if (method === 'GET' && requestMatch) {
    const id = decodeParam(requestMatch[1]);
    const row = store.getRequest(id);
    if (!row) {
      sendJson(res, 404, { error: 'request_not_found' });
      return;
    }

    sendJson(res, 200, row);
    return;
  }

  sendJson(res, 404, { error: 'not_found' });
}

// ---------- 静态看板 ----------

async function serveStatic(req, res, pathname) {
  let relPath;
  try {
    relPath = pathname === '/' ? '/index.html' : decodeParam(pathname);
  } catch {
    res.writeHead(400);
    res.end();
    return;
  }

  const filePath = path.normalize(path.join(PUBLIC_DIR, relPath));
  if (filePath !== PUBLIC_DIR && !filePath.startsWith(PUBLIC_DIR + path.sep)) {
    res.writeHead(404);
    res.end();
    return;
  }

  try {
    const stat = await fs.promises.stat(filePath);
    if (!stat.isFile()) {
      res.writeHead(404);
      res.end();
      return;
    }

    const data = await fs.promises.readFile(filePath);
    const type = MIME[path.extname(filePath).toLowerCase()] || 'application/octet-stream';
    res.writeHead(200, {
      'Content-Type': type,
      'Content-Length': data.length,
      'Cache-Control': 'no-cache',
    });
    res.end(req.method === 'HEAD' ? undefined : data);
  } catch {
    res.writeHead(404, { 'Content-Type': 'text/plain; charset=utf-8' });
    res.end('not found');
  }
}

// ---------- HTTP 入口 ----------

async function handleRequest(req, res) {
  res.setHeader('X-Content-Type-Options', 'nosniff');
  res.setHeader('X-Frame-Options', 'DENY');
  res.setHeader('Referrer-Policy', 'no-referrer');
  res.setHeader('Permissions-Policy', 'geolocation=(), microphone=(), camera=()');
  res.setHeader(
    'Content-Security-Policy',
    "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; base-uri 'self'; frame-ancestors 'none'",
  );
  if (req.socket && req.socket.encrypted) {
    res.setHeader('Strict-Transport-Security', 'max-age=31536000');
  }

  const url = new URL(req.url || '/', 'http://localhost');
  const pathname = url.pathname;
  const method = req.method || 'GET';

  if (pathname.startsWith('/api/public/')) {
    handlePublicApi(req, res, url, method);
    return;
  }

  if (pathname.startsWith('/api/v1/')) {
    await handleAgentApi(req, res, url, method);
    return;
  }

  if (pathname.startsWith('/api/admin')) {
    await handleAdminApi(req, res, url, method);
    return;
  }

  if (method === 'GET' || method === 'HEAD') {
    await serveStatic(req, res, pathname);
    return;
  }

  res.writeHead(405);
  res.end();
}

const requestListener = (req, res) => {
  handleRequest(req, res).catch((err) => {
    if (!res.headersSent) {
      if (err && err.statusCode) {
        sendJson(res, err.statusCode, { error: err.message });
      } else {
        console.error(err);
        sendJson(res, 500, { error: 'internal_error' });
      }
    } else {
      try {
        res.end();
      } catch {
        // ignore
      }
    }
  });
};

const server = useTls
  ? https.createServer(httpsOptions, requestListener)
  : http.createServer(requestListener);

server.listen(listenPort, listenHost, () => {
  console.log(
    `[server] listening on ${useTls ? 'https' : 'http'}://${listenHost}:${listenPort} (config: ${configPath}, db: ${cfg.databasePath})`,
  );
});

function shutdown(signal) {
  console.log(`[server] ${signal} received, shutting down`);
  server.close(() => {
    try {
      store.close();
    } catch {
      // ignore
    }

    process.exit(0);
  });
  setTimeout(() => process.exit(1), 5000).unref();
}

process.on('SIGINT', () => shutdown('SIGINT'));
process.on('SIGTERM', () => shutdown('SIGTERM'));
