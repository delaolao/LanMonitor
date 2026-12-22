import fs from 'node:fs';
import path from 'node:path';
import { createHash, randomUUID } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';

const SCHEMA = `
CREATE TABLE IF NOT EXISTS agents (
    agent_id TEXT PRIMARY KEY,
    first_seen TEXT NOT NULL,
    last_seen TEXT NOT NULL,
    last_report_at TEXT,
    last_ip TEXT,
    last_config_version INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS reports (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id TEXT NOT NULL,
    batch_id TEXT NOT NULL UNIQUE,
    window_start TEXT NOT NULL,
    window_end TEXT NOT NULL,
    received_at TEXT NOT NULL,
    file_count INTEGER NOT NULL DEFAULT 0,
    web_count INTEGER NOT NULL DEFAULT 0,
    app_count INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS ix_reports_agent_received ON reports(agent_id, received_at DESC);

CREATE TABLE IF NOT EXISTS file_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id TEXT NOT NULL,
    ts TEXT NOT NULL,
    path TEXT NOT NULL,
    action TEXT NOT NULL,
    app TEXT NOT NULL DEFAULT '',
    source TEXT NOT NULL DEFAULT '',
    report_id INTEGER NOT NULL,
    UNIQUE(agent_id, ts, path, action, source)
);
CREATE INDEX IF NOT EXISTS ix_file_events_agent_ts ON file_events(agent_id, ts DESC);

CREATE TABLE IF NOT EXISTS web_events (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id TEXT NOT NULL,
    ts TEXT NOT NULL,
    url TEXT NOT NULL,
    title TEXT NOT NULL DEFAULT '',
    browser TEXT NOT NULL DEFAULT '',
    profile TEXT NOT NULL DEFAULT '',
    report_id INTEGER NOT NULL,
    UNIQUE(agent_id, ts, url, browser, profile)
);
CREATE INDEX IF NOT EXISTS ix_web_events_agent_ts ON web_events(agent_id, ts DESC);

CREATE TABLE IF NOT EXISTS app_usage (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id TEXT NOT NULL,
    ts TEXT NOT NULL,
    process_name TEXT NOT NULL,
    window_title TEXT NOT NULL DEFAULT '',
    active_seconds INTEGER NOT NULL DEFAULT 0,
    report_id INTEGER NOT NULL,
    UNIQUE(agent_id, ts, process_name, window_title)
);
CREATE INDEX IF NOT EXISTS ix_app_usage_agent_ts ON app_usage(agent_id, ts DESC);

CREATE TABLE IF NOT EXISTS file_requests (
    id TEXT PRIMARY KEY,
    agent_id TEXT NOT NULL,
    path TEXT NOT NULL,
    mode TEXT NOT NULL,
    status TEXT NOT NULL DEFAULT 'pending',
    requested_by TEXT NOT NULL DEFAULT '',
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL,
    size INTEGER,
    sha256 TEXT,
    error TEXT
);
CREATE INDEX IF NOT EXISTS ix_file_requests_agent_status ON file_requests(agent_id, status);

CREATE TABLE IF NOT EXISTS file_chunks (
    request_id TEXT NOT NULL,
    seq INTEGER NOT NULL,
    total INTEGER NOT NULL,
    partial INTEGER NOT NULL DEFAULT 0,
    data BLOB NOT NULL,
    received_at TEXT NOT NULL,
    PRIMARY KEY(request_id, seq)
);

CREATE TABLE IF NOT EXISTS file_contents (
    request_id TEXT PRIMARY KEY,
    data BLOB NOT NULL,
    size INTEGER NOT NULL,
    sha256 TEXT,
    truncated INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS agent_settings (
    agent_id TEXT PRIMARY KEY,
    settings TEXT NOT NULL,
    version INTEGER NOT NULL,
    updated_at TEXT NOT NULL,
    updated_by TEXT NOT NULL DEFAULT ''
);

CREATE TABLE IF NOT EXISTS agent_commands (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id TEXT NOT NULL,
    command TEXT NOT NULL,
    created_at TEXT NOT NULL,
    created_by TEXT NOT NULL DEFAULT '',
    delivered_at TEXT
);
CREATE INDEX IF NOT EXISTS ix_agent_commands_pending ON agent_commands(agent_id, delivered_at);

CREATE TABLE IF NOT EXISTS agent_state (
    agent_id TEXT PRIMARY KEY,
    allowed_roots TEXT NOT NULL,
    require_path_in_history INTEGER NOT NULL DEFAULT 1,
    history_lookback_days INTEGER NOT NULL DEFAULT 7,
    reported_at TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS server_meta (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS wechat_messages (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    agent_id TEXT NOT NULL,
    account_wxid TEXT NOT NULL DEFAULT '',
    chat_id TEXT NOT NULL,
    chat_name TEXT NOT NULL DEFAULT '',
    sender_wxid TEXT NOT NULL DEFAULT '',
    sender_name TEXT NOT NULL DEFAULT '',
    direction TEXT NOT NULL DEFAULT '',
    msg_type INTEGER NOT NULL DEFAULT 1,
    content TEXT NOT NULL,
    sent_at TEXT NOT NULL,
    msg_uid TEXT NOT NULL,
    created_at TEXT NOT NULL,
    UNIQUE(agent_id, msg_uid)
);
CREATE INDEX IF NOT EXISTS ix_wechat_agent_time
    ON wechat_messages(agent_id, sent_at);
CREATE INDEX IF NOT EXISTS ix_wechat_agent_chat
    ON wechat_messages(agent_id, chat_id, sent_at);
`;

const REQUEST_SELECT = `
  SELECT r.id, r.agent_id AS agentId, r.path, r.mode, r.status,
         r.requested_by AS requestedBy, r.created_at AS createdAt, r.updated_at AS updatedAt,
         r.size, r.sha256, r.error, c.size AS contentSize, COALESCE(c.truncated, 0) AS truncated
  FROM file_requests r
  LEFT JOIN file_contents c ON c.request_id = r.id
`;

export function isoNow(date = new Date()) {
  return date.toISOString().replace(/\.(\d{3})Z$/, '.$10000Z');
}

function escapeLike(value) {
  return String(value ?? '').replace(/[\\%_]/g, (c) => '\\' + c);
}

function mapRequest(row) {
  if (!row) {
    return null;
  }

  return { ...row, truncated: row.truncated !== 0 };
}

export class Store {
  constructor(dbPath) {
    fs.mkdirSync(path.dirname(dbPath), { recursive: true });
    this.db = new DatabaseSync(dbPath);
    this.db.exec('PRAGMA journal_mode=WAL; PRAGMA busy_timeout=15000;');
    this.db.exec(SCHEMA);
    this.ensureColumn('agents', 'last_config_version', 'INTEGER NOT NULL DEFAULT 0');
    this.ensureColumn('agents', 'alias', 'TEXT');
  }

  ensureColumn(table, column, definition) {
    const columns = this.db.prepare(`PRAGMA table_info(${table})`).all();
    if (!columns.some((c) => c.name === column)) {
      this.db.exec(`ALTER TABLE ${table} ADD COLUMN ${column} ${definition}`);
    }
  }

  close() {
    this.db.close();
  }

  getMeta(key) {
    const row = this.db.prepare('SELECT value FROM server_meta WHERE key = ?').get(key);
    return row ? row.value : null;
  }

  setMeta(key, value) {
    this.db
      .prepare(
        `INSERT INTO server_meta (key, value) VALUES (?, ?)
         ON CONFLICT(key) DO UPDATE SET value = excluded.value`,
      )
      .run(key, value);
  }

  deleteMeta(key) {
    this.db.prepare('DELETE FROM server_meta WHERE key = ?').run(key);
  }

  // ---------- 终端与上报 ----------

  touchAgent(agentId, ip, report, now = new Date()) {
    const ts = isoNow(now);
    this.db
      .prepare(
        `INSERT INTO agents (agent_id, first_seen, last_seen, last_report_at, last_ip)
         VALUES (?, ?, ?, ?, ?)
         ON CONFLICT(agent_id) DO UPDATE SET
           last_seen = excluded.last_seen,
           last_report_at = COALESCE(excluded.last_report_at, agents.last_report_at),
           last_ip = COALESCE(excluded.last_ip, agents.last_ip)`,
      )
      .run(agentId, ts, ts, report ? ts : null, ip ?? null);
  }

  insertReport(agentId, report, now = new Date()) {
    const batchId =
      typeof report.batch_id === 'string' && report.batch_id.trim()
        ? report.batch_id
        : randomUUID().replace(/-/g, '');
    const files = Array.isArray(report.files) ? report.files : [];
    const web = Array.isArray(report.web) ? report.web : [];
    const apps = Array.isArray(report.apps) ? report.apps : [];
    const db = this.db;

    db.exec('BEGIN IMMEDIATE');
    try {
      const exists = db.prepare('SELECT 1 FROM reports WHERE batch_id = ? LIMIT 1').get(batchId);
      if (exists) {
        db.exec('COMMIT');
        return false;
      }

      const info = db
        .prepare(
          `INSERT INTO reports (agent_id, batch_id, window_start, window_end, received_at, file_count, web_count, app_count)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?)`,
        )
        .run(
          agentId,
          batchId,
          typeof report.window_start === 'string' ? report.window_start : '',
          typeof report.window_end === 'string' ? report.window_end : '',
          isoNow(now),
          files.length,
          web.length,
          apps.length,
        );
      const reportId = Number(info.lastInsertRowid);

      const insFile = db.prepare(
        `INSERT OR IGNORE INTO file_events (agent_id, ts, path, action, app, source, report_id)
         VALUES (?, ?, ?, ?, ?, ?, ?)`,
      );
      for (const f of files) {
        if (!f || !f.path) {
          continue;
        }

        insFile.run(
          agentId,
          String(f.ts ?? ''),
          String(f.path),
          String(f.action ?? 'open'),
          String(f.app ?? ''),
          String(f.source ?? ''),
          reportId,
        );
      }

      const insWeb = db.prepare(
        `INSERT OR IGNORE INTO web_events (agent_id, ts, url, title, browser, profile, report_id)
         VALUES (?, ?, ?, ?, ?, ?, ?)`,
      );
      for (const w of web) {
        if (!w || !w.url) {
          continue;
        }

        insWeb.run(
          agentId,
          String(w.ts ?? ''),
          String(w.url),
          String(w.title ?? ''),
          String(w.browser ?? ''),
          String(w.profile ?? ''),
          reportId,
        );
      }

      const insApp = db.prepare(
        `INSERT INTO app_usage (agent_id, ts, process_name, window_title, active_seconds, report_id)
         VALUES (?, ?, ?, ?, ?, ?)
         ON CONFLICT(agent_id, ts, process_name, window_title) DO UPDATE SET
           active_seconds = MAX(active_seconds, excluded.active_seconds)`,
      );
      for (const a of apps) {
        if (!a || !a.process) {
          continue;
        }

        const seconds = Number(a.active_seconds);
        insApp.run(
          agentId,
          String(a.ts ?? ''),
          String(a.process),
          String(a.title ?? ''),
          Number.isFinite(seconds) ? Math.trunc(seconds) : 0,
          reportId,
        );
      }

      db.exec('COMMIT');
      return true;
    } catch (err) {
      try {
        db.exec('ROLLBACK');
      } catch {
        // ignore
      }

      throw err;
    }
  }

  // ---------- 查询 ----------

  getOverview() {
    const db = this.db;
    const count = (sql, ...params) => db.prepare(sql).get(...params).c;
    const activeSince = isoNow(new Date(Date.now() - 10 * 60 * 1000));
    const recentReports = db
      .prepare(
        `SELECT id, agent_id AS agentId, batch_id AS batchId, window_start AS windowStart,
                window_end AS windowEnd, received_at AS receivedAt,
                file_count AS fileCount, web_count AS webCount, app_count AS appCount
         FROM reports
         ORDER BY received_at DESC, id DESC
         LIMIT 10`,
      )
      .all();

    return {
      agents: count('SELECT COUNT(*) AS c FROM agents'),
      activeAgents: count('SELECT COUNT(*) AS c FROM agents WHERE last_seen >= ?', activeSince),
      reports: count('SELECT COUNT(*) AS c FROM reports'),
      fileEvents: count('SELECT COUNT(*) AS c FROM file_events'),
      webEvents: count('SELECT COUNT(*) AS c FROM web_events'),
      appUsage: count('SELECT COUNT(*) AS c FROM app_usage'),
      wechatMessages: count('SELECT COUNT(*) AS c FROM wechat_messages'),
      wechatChats: count(
        'SELECT COUNT(*) AS c FROM (SELECT 1 FROM wechat_messages GROUP BY agent_id, chat_id)',
      ),
      wechatAgents: count('SELECT COUNT(DISTINCT agent_id) AS c FROM wechat_messages'),
      pendingRequests: count("SELECT COUNT(*) AS c FROM file_requests WHERE status = 'pending'"),
      recentReports,
    };
  }

  getAgents(activeMinutes = null) {
    const minutes = Number(activeMinutes);
    const params = [];
    let where = '';
    if (Number.isFinite(minutes) && minutes > 0) {
      where = 'WHERE a.last_seen >= ?';
      params.push(isoNow(new Date(Date.now() - minutes * 60 * 1000)));
    }

    return this.db
      .prepare(
        `SELECT a.agent_id AS agentId, a.alias AS alias, a.first_seen AS firstSeen, a.last_seen AS lastSeen,
                a.last_report_at AS lastReportAt, a.last_ip AS lastIp,
                (SELECT COUNT(*) FROM file_events f WHERE f.agent_id = a.agent_id) AS files,
                (SELECT COUNT(*) FROM web_events w WHERE w.agent_id = a.agent_id) AS web,
                (SELECT COUNT(*) FROM app_usage u WHERE u.agent_id = a.agent_id) AS apps,
                (SELECT COUNT(*) FROM wechat_messages m WHERE m.agent_id = a.agent_id) AS wechat,
                (SELECT COUNT(DISTINCT m.chat_id) FROM wechat_messages m WHERE m.agent_id = a.agent_id) AS wechatChats,
                (SELECT COUNT(*) FROM file_requests r WHERE r.agent_id = a.agent_id AND r.status = 'pending') AS pendingRequests
         FROM agents a
         ${where}
         ORDER BY a.last_seen DESC`,
      )
      .all(...params);
  }

  setAgentAlias(agentId, alias) {
    const value = typeof alias === 'string' && alias.trim() ? alias.trim().slice(0, 100) : null;
    const res = this.db.prepare('UPDATE agents SET alias = ? WHERE agent_id = ?').run(value, agentId);
    return res.changes > 0;
  }

  agentExists(agentId) {
    return !!this.db.prepare('SELECT 1 AS x FROM agents WHERE agent_id = ? LIMIT 1').get(agentId);
  }

  insertWechatMessages(agentId, messages, now = new Date()) {
    const createdAt = isoNow(now);
    const db = this.db;
    db.exec('BEGIN IMMEDIATE');
    try {
      const stmt = db.prepare(
        `INSERT OR IGNORE INTO wechat_messages
           (agent_id, account_wxid, chat_id, chat_name, sender_wxid, sender_name,
            direction, msg_type, content, sent_at, msg_uid, created_at)
         VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
      );
      let inserted = 0;
      for (const m of messages) {
        const result = stmt.run(
          agentId,
          String(m.accountWxid || ''),
          String(m.chatId),
          String(m.chatName || ''),
          String(m.senderWxid || ''),
          String(m.senderName || ''),
          String(m.direction || ''),
          Number.isInteger(m.msgType) ? m.msgType : 1,
          String(m.content),
          String(m.sentAt),
          String(m.msgUid),
          createdAt,
        );
        inserted += Number(result.changes) || 0;
      }

      db.exec('COMMIT');
      return inserted;
    } catch (err) {
      try {
        db.exec('ROLLBACK');
      } catch {
        // ignore
      }

      throw err;
    }
  }

  getWechatMessages({
    agentId,
    chatId = null,
    q = null,
    from = null,
    to = null,
    limit = 100,
    offset = 0,
  }) {
    const where = ['agent_id = ?'];
    const params = [agentId];
    if (chatId) {
      where.push('chat_id = ?');
      params.push(chatId);
    }
    if (q) {
      where.push(
        "(content LIKE ? ESCAPE '\\' OR chat_name LIKE ? ESCAPE '\\' OR sender_name LIKE ? ESCAPE '\\' OR chat_id LIKE ? ESCAPE '\\')",
      );
      const like = '%' + escapeLike(q) + '%';
      params.push(like, like, like, like);
    }
    if (from) {
      where.push('sent_at >= ?');
      params.push(from);
    }
    if (to) {
      where.push('sent_at <= ?');
      params.push(to);
    }

    const clause = where.join(' AND ');
    const total = this.db
      .prepare(`SELECT COUNT(*) AS n FROM wechat_messages WHERE ${clause}`)
      .get(...params).n;
    const items = this.db
      .prepare(
        `SELECT id, agent_id AS agentId, account_wxid AS accountWxid, chat_id AS chatId,
                chat_name AS chatName, sender_wxid AS senderWxid, sender_name AS senderName,
                direction, msg_type AS msgType, content, sent_at AS sentAt, msg_uid AS msgUid
         FROM wechat_messages
         WHERE ${clause}
         ORDER BY sent_at DESC, id DESC
         LIMIT ? OFFSET ?`,
      )
      .all(...params, limit, offset);
    return { total, items };
  }

  getWechatChats(agentId) {
    return this.db
      .prepare(
        `SELECT chat_id AS chatId, MAX(chat_name) AS chatName,
                MAX(sent_at) AS lastAt, COUNT(*) AS messages
         FROM wechat_messages
         WHERE agent_id = ?
         GROUP BY chat_id
         ORDER BY lastAt DESC
         LIMIT 500`,
      )
      .all(agentId);
  }

  getEvents(agentId, type, options = {}) {
    const { since, until, q } = options;
    const rawLimit = Number(options.limit);
    const rawOffset = Number(options.offset);
    const limit =
      Number.isFinite(rawLimit) && rawLimit > 0 ? Math.min(Math.floor(rawLimit), 500) : 100;
    const offset = Number.isFinite(rawOffset) && rawOffset > 0 ? Math.floor(rawOffset) : 0;

    const defs = {
      files: {
        table: 'file_events',
        select: 'id, ts, path, action, app, source',
        search: ['path', 'action', 'app', 'source'],
      },
      web: {
        table: 'web_events',
        select: 'id, ts, url, title, browser, profile',
        search: ['url', 'title', 'browser'],
      },
      apps: {
        table: 'app_usage',
        select: 'id, ts, process_name AS process, window_title AS title, active_seconds',
        search: ['process_name', 'window_title'],
      },
    };
    const def = defs[type];
    if (!def) {
      throw new Error('unexpected event type');
    }

    const conds = ['agent_id = ?'];
    const params = [agentId];
    if (since) {
      conds.push('ts >= ?');
      params.push(since);
    }

    if (until) {
      conds.push('ts <= ?');
      params.push(until);
    }

    if (q) {
      conds.push('(' + def.search.map((col) => `${col} LIKE ?`).join(' OR ') + ')');
      const like = '%' + q + '%';
      for (let i = 0; i < def.search.length; i++) {
        params.push(like);
      }
    }

    const where = 'WHERE ' + conds.join(' AND ');
    const total = this.db
      .prepare(`SELECT COUNT(*) AS c FROM ${def.table} ${where}`)
      .get(...params).c;
    const items = this.db
      .prepare(
        `SELECT ${def.select} FROM ${def.table} ${where} ORDER BY ts DESC, id DESC LIMIT ? OFFSET ?`,
      )
      .all(...params, limit, offset);
    return { total, items };
  }

  // ---------- 文件请求 ----------

  getPendingRequests(agentId) {
    return this.db
      .prepare(
        `${REQUEST_SELECT} WHERE r.agent_id = ? AND r.status = 'pending' ORDER BY r.created_at`,
      )
      .all(agentId)
      .map(mapRequest);
  }

  getRequests(agentId, status, limit = 100) {
    const rawLimit = Number(limit);
    const lim =
      Number.isFinite(rawLimit) && rawLimit > 0 ? Math.min(Math.floor(rawLimit), 500) : 100;
    const conds = [];
    const params = [];
    if (agentId) {
      conds.push('r.agent_id = ?');
      params.push(agentId);
    }

    if (status) {
      conds.push('r.status = ?');
      params.push(status);
    }

    const sql =
      REQUEST_SELECT +
      (conds.length > 0 ? ' WHERE ' + conds.join(' AND ') : '') +
      ' ORDER BY r.created_at DESC, r.id DESC LIMIT ?';
    return this.db
      .prepare(sql)
      .all(...params, lim)
      .map(mapRequest);
  }

  getRequest(id) {
    return mapRequest(
      this.db.prepare(`${REQUEST_SELECT} WHERE r.id = ? LIMIT 1`).get(id),
    );
  }

  createRequest(id, agentId, filePath, mode, requestedBy, now = new Date()) {
    const ts = isoNow(now);
    this.db
      .prepare(
        `INSERT INTO file_requests (id, agent_id, path, mode, status, requested_by, created_at, updated_at)
         VALUES (?, ?, ?, ?, 'pending', ?, ?, ?)`,
      )
      .run(id, agentId, filePath, mode, requestedBy, ts, ts);
  }

  saveChunk(requestId, seq, total, partial, data, now = new Date()) {
    this.db
      .prepare(
        `INSERT INTO file_chunks (request_id, seq, total, partial, data, received_at)
         VALUES (?, ?, ?, ?, ?, ?)
         ON CONFLICT(request_id, seq) DO UPDATE SET
           total = excluded.total, partial = excluded.partial, data = excluded.data, received_at = excluded.received_at`,
      )
      .run(requestId, seq, total, partial ? 1 : 0, data, isoNow(now));
  }

  finalizeRequest(
    id,
    status,
    error,
    claimedSize,
    claimedSha,
    now = new Date(),
    maxContentBytes = 50 * 1024 * 1024,
  ) {
    const db = this.db;
    const nowTs = isoNow(now);
    db.exec('BEGIN IMMEDIATE');
    try {
      const req = db.prepare(`${REQUEST_SELECT} WHERE r.id = ? LIMIT 1`).get(id);
      if (!req || req.status === 'done' || req.status === 'failed') {
        db.exec('COMMIT');
        return;
      }

      const fail = (reason) => {
        db.prepare(
          `UPDATE file_requests SET status = 'failed', error = ?, size = NULL, sha256 = NULL, updated_at = ? WHERE id = ?`,
        ).run(reason, nowTs, id);
        db.prepare('DELETE FROM file_chunks WHERE request_id = ?').run(id);
        db.exec('COMMIT');
      };

      if (String(status).toLowerCase() !== 'done') {
        fail(error || 'agent_reported_failure');
        return;
      }

      if (req.mode === 'meta') {
        db.prepare(
          `UPDATE file_requests SET status = 'done', error = NULL, size = ?, sha256 = NULL, updated_at = ? WHERE id = ?`,
        ).run(claimedSize ?? null, nowTs, id);
        db.prepare('DELETE FROM file_chunks WHERE request_id = ?').run(id);
        db.exec('COMMIT');
        return;
      }

      const chunks = db
        .prepare('SELECT seq, total, partial, data FROM file_chunks WHERE request_id = ? ORDER BY seq')
        .all(id);
      const totalHint = chunks.length > 0 ? chunks[0].total : 0;
      let complete = totalHint > 0 && chunks.length === totalHint;
      if (complete) {
        for (let i = 0; i < chunks.length; i++) {
          if (chunks[i].seq !== i || chunks[i].total !== totalHint) {
            complete = false;
            break;
          }
        }
      }

      if (!complete) {
        fail('incomplete_chunks');
        return;
      }

      let totalBytes = 0;
      const buffers = chunks.map((c) => {
        const b = Buffer.from(c.data);
        totalBytes += b.length;
        return b;
      });
      if (totalBytes > maxContentBytes) {
        fail('file_too_large');
        return;
      }

      const content = Buffer.concat(buffers, totalBytes);
      const sha = createHash('sha256').update(content).digest('hex');
      if (claimedSha && String(claimedSha).toLowerCase() !== sha) {
        fail('hash_mismatch');
        return;
      }

      const truncated = chunks[0].partial !== 0;
      db.prepare(
        `INSERT OR REPLACE INTO file_contents (request_id, data, size, sha256, truncated)
         VALUES (?, ?, ?, ?, ?)`,
      ).run(id, content, content.length, sha, truncated ? 1 : 0);
      db.prepare(
        `UPDATE file_requests SET status = 'done', error = NULL, size = ?, sha256 = ?, updated_at = ? WHERE id = ?`,
      ).run(claimedSize ?? content.length, sha, nowTs, id);
      db.prepare('DELETE FROM file_chunks WHERE request_id = ?').run(id);
      db.exec('COMMIT');
    } catch (err) {
      try {
        db.exec('ROLLBACK');
      } catch {
        // ignore
      }

      throw err;
    }
  }

  getContent(requestId) {
    const row = this.db
      .prepare('SELECT data, truncated FROM file_contents WHERE request_id = ?')
      .get(requestId);
    if (!row) {
      return null;
    }

    return { data: Buffer.from(row.data), truncated: row.truncated !== 0 };
  }

  // ---------- 远程设置（经轮询通道下发给 Agent） ----------

  updateAgentConfigAck(agentId, version) {
    this.db
      .prepare('UPDATE agents SET last_config_version = ? WHERE agent_id = ? AND last_config_version < ?')
      .run(version, agentId, version);
  }

  getAgentSettings(agentId) {
    const agent = this.db
      .prepare('SELECT last_config_version FROM agents WHERE agent_id = ?')
      .get(agentId);
    if (!agent) {
      return null;
    }

    const row = this.db
      .prepare(
        'SELECT settings, version, updated_at AS updatedAt, updated_by AS updatedBy FROM agent_settings WHERE agent_id = ?',
      )
      .get(agentId);
    let settings = null;
    if (row) {
      try {
        settings = JSON.parse(row.settings);
      } catch {
        settings = null;
      }
    }

    return {
      agentId,
      settings,
      version: row ? row.version : 0,
      updatedAt: row ? row.updatedAt : null,
      updatedBy: row ? row.updatedBy : null,
      appliedVersion: agent.last_config_version || 0,
      current: this.getAgentState(agentId),
    };
  }

  saveAgentSettings(agentId, settings, updatedBy, now = new Date()) {
    const db = this.db;
    db.exec('BEGIN IMMEDIATE');
    try {
      const existing = db
        .prepare('SELECT version FROM agent_settings WHERE agent_id = ?')
        .get(agentId);
      const version = (existing ? existing.version : 0) + 1;
      db.prepare(
        `INSERT INTO agent_settings (agent_id, settings, version, updated_at, updated_by)
         VALUES (?, ?, ?, ?, ?)
         ON CONFLICT(agent_id) DO UPDATE SET
           settings = excluded.settings, version = excluded.version,
           updated_at = excluded.updated_at, updated_by = excluded.updated_by`,
      ).run(agentId, JSON.stringify(settings), version, isoNow(now), updatedBy);
      db.exec('COMMIT');
    } catch (err) {
      try {
        db.exec('ROLLBACK');
      } catch {
        // ignore
      }

      throw err;
    }

    return this.getAgentSettings(agentId);
  }

  getAgentSettingsForPoll(agentId) {
    const row = this.db
      .prepare('SELECT settings, version FROM agent_settings WHERE agent_id = ?')
      .get(agentId);
    if (!row) {
      return null;
    }

    let settings = {};
    try {
      settings = JSON.parse(row.settings) || {};
    } catch {
      settings = {};
    }

    return { ...settings, version: row.version };
  }

  // ---------- 一次性指令（经轮询通道下发） ----------

  createCommand(agentId, command, createdBy, now = new Date()) {
    const db = this.db;
    db.exec('BEGIN IMMEDIATE');
    try {
      db.prepare('DELETE FROM agent_commands WHERE agent_id = ? AND delivered_at IS NULL').run(agentId);
      const info = db
        .prepare(
          'INSERT INTO agent_commands (agent_id, command, created_at, created_by) VALUES (?, ?, ?, ?)',
        )
        .run(agentId, command, isoNow(now), createdBy);
      db.exec('COMMIT');
      return Number(info.lastInsertRowid);
    } catch (err) {
      try {
        db.exec('ROLLBACK');
      } catch {
        // ignore
      }

      throw err;
    }
  }

  takePendingCommands(agentId) {
    const rows = this.db
      .prepare(
        'SELECT id, command FROM agent_commands WHERE agent_id = ? AND delivered_at IS NULL ORDER BY id',
      )
      .all(agentId);
    if (rows.length === 0) {
      return [];
    }

    const now = isoNow(new Date());
    const upd = this.db.prepare('UPDATE agent_commands SET delivered_at = ? WHERE id = ?');
    for (const row of rows) {
      upd.run(now, row.id);
    }

    return rows.map((r) => ({ id: r.id, type: r.command }));
  }

  // ---------- Agent 上报的当前生效配置 ----------

  saveAgentState(agentId, state, now = new Date()) {
    this.db
      .prepare(
        `INSERT INTO agent_state (agent_id, allowed_roots, require_path_in_history, history_lookback_days, reported_at)
         VALUES (?, ?, ?, ?, ?)
         ON CONFLICT(agent_id) DO UPDATE SET
           allowed_roots = excluded.allowed_roots,
           require_path_in_history = excluded.require_path_in_history,
           history_lookback_days = excluded.history_lookback_days,
           reported_at = excluded.reported_at`,
      )
      .run(
        agentId,
        JSON.stringify(state.allowedRoots || []),
        state.requirePathInHistory ? 1 : 0,
        state.historyLookbackDays,
        isoNow(now),
      );
  }

  getAgentState(agentId) {
    const row = this.db
      .prepare(
        'SELECT allowed_roots, require_path_in_history, history_lookback_days, reported_at FROM agent_state WHERE agent_id = ?',
      )
      .get(agentId);
    if (!row) {
      return null;
    }

    let allowedRoots = [];
    try {
      const parsed = JSON.parse(row.allowed_roots);
      if (Array.isArray(parsed)) {
        allowedRoots = parsed;
      }
    } catch {
      allowedRoots = [];
    }

    return {
      allowedRoots,
      requirePathInHistory: row.require_path_in_history !== 0,
      historyLookbackDays: row.history_lookback_days,
      reportedAt: row.reported_at,
    };
  }

  // ---------- 删除文件请求记录 ----------

  deleteRequest(id) {
    const db = this.db;
    db.exec('BEGIN IMMEDIATE');
    try {
      const exists = db.prepare('SELECT 1 AS x FROM file_requests WHERE id = ?').get(id);
      if (!exists) {
        db.exec('ROLLBACK');
        return false;
      }

      db.prepare('DELETE FROM file_chunks WHERE request_id = ?').run(id);
      db.prepare('DELETE FROM file_contents WHERE request_id = ?').run(id);
      db.prepare('DELETE FROM file_requests WHERE id = ?').run(id);
      db.exec('COMMIT');
      return true;
    } catch (err) {
      try {
        db.exec('ROLLBACK');
      } catch {
        // ignore
      }

      throw err;
    }
  }

  deleteAgent(agentId) {
    const db = this.db;
    db.exec('BEGIN IMMEDIATE');
    try {
      const exists = db.prepare('SELECT 1 AS x FROM agents WHERE agent_id = ?').get(agentId);
      if (!exists) {
        db.exec('ROLLBACK');
        return false;
      }

      db.prepare(
        'DELETE FROM file_chunks WHERE request_id IN (SELECT id FROM file_requests WHERE agent_id = ?)',
      ).run(agentId);
      db.prepare(
        'DELETE FROM file_contents WHERE request_id IN (SELECT id FROM file_requests WHERE agent_id = ?)',
      ).run(agentId);
      db.prepare('DELETE FROM file_requests WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM file_events WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM web_events WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM app_usage WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM reports WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM agent_settings WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM agent_state WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM agent_commands WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM wechat_messages WHERE agent_id = ?').run(agentId);
      db.prepare('DELETE FROM agents WHERE agent_id = ?').run(agentId);
      db.exec('COMMIT');
      return true;
    } catch (err) {
      try {
        db.exec('ROLLBACK');
      } catch {
        // ignore
      }

      throw err;
    }
  }
}
