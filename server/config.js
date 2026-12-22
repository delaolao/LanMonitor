import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));

function programDataDir() {
  return process.env.ProgramData || 'C:\\ProgramData';
}

export function resolveConfigPath() {
  const env = process.env.LANMONITOR_SERVER_CONFIG;
  if (env && env.trim()) {
    return path.resolve(env.trim());
  }

  if (process.platform === 'win32') {
    const installed = path.join(programDataDir(), 'LanMonitorServer', 'server.json');
    if (fs.existsSync(installed)) {
      return installed;
    }
  } else if (process.platform === 'darwin') {
    const installed = '/usr/local/etc/lanmonitor/server.json';
    if (fs.existsSync(installed)) {
      return installed;
    }
  } else {
    const installed = '/etc/lanmonitor/server.json';
    if (fs.existsSync(installed)) {
      return installed;
    }
  }

  return path.join(__dirname, 'server.json');
}

export function defaultDatabasePath() {
  if (process.platform === 'win32') {
    return path.join(programDataDir(), 'LanMonitorServer', 'monitor.db');
  }
  if (process.platform === 'darwin') {
    return '/usr/local/var/lanmonitor/monitor.db';
  }
  return '/var/lib/lanmonitor/monitor.db';
}

export function loadConfig(configPath) {
  const raw = JSON.parse(fs.readFileSync(configPath, 'utf8'));
  const s = raw && typeof raw.Server === 'object' && raw.Server ? raw.Server : {};

  const num = (value, fallback) => {
    const n = Number(value);
    return Number.isFinite(n) && n > 0 ? n : fallback;
  };

  const agentTokens = {};
  if (s.AgentTokens && typeof s.AgentTokens === 'object') {
    for (const [key, value] of Object.entries(s.AgentTokens)) {
      if (typeof value === 'string') {
        agentTokens[String(key)] = value;
      }
    }
  }

  const configDir = path.dirname(path.resolve(configPath));
  const databasePath =
    typeof s.DatabasePath === 'string' && s.DatabasePath.trim()
      ? path.resolve(configDir, s.DatabasePath.trim())
      : defaultDatabasePath();
  const tlsCert =
    typeof s.TlsCert === 'string' && s.TlsCert.trim()
      ? path.resolve(configDir, s.TlsCert.trim())
      : '';
  const tlsKey =
    typeof s.TlsKey === 'string' && s.TlsKey.trim()
      ? path.resolve(configDir, s.TlsKey.trim())
      : '';
  const tlsCaCert =
    typeof s.TlsCaCert === 'string' && s.TlsCaCert.trim()
      ? path.resolve(configDir, s.TlsCaCert.trim())
      : '';
  const agentPackageCandidates = [];
  if (typeof s.AgentPackagePath === 'string' && s.AgentPackagePath.trim()) {
    agentPackageCandidates.push(path.resolve(configDir, s.AgentPackagePath.trim()));
  }
  agentPackageCandidates.push(path.join(path.dirname(databasePath), 'agent-package.zip'));
  agentPackageCandidates.push(path.join(__dirname, 'agent-package.zip'));
  agentPackageCandidates.push(path.join(__dirname, '..', 'publish-agent.zip'));

  return {
    listenUrl:
      typeof s.ListenUrl === 'string' && s.ListenUrl.trim()
        ? s.ListenUrl.trim()
        : 'http://0.0.0.0:9527',
    adminUser: typeof s.AdminUser === 'string' && s.AdminUser ? s.AdminUser : 'admin',
    adminPassword: typeof s.AdminPassword === 'string' ? s.AdminPassword : '',
    sharedAgentToken: typeof s.SharedAgentToken === 'string' ? s.SharedAgentToken : '',
    agentTokens,
    databasePath,
    sessionHours: num(s.SessionHours, 12),
    maxFileSizeBytes: num(s.MaxFileSizeBytes, 50 * 1024 * 1024),
    maxChunkBytes: num(s.MaxChunkBytes, 4 * 1024 * 1024),
    maxReportBytes: num(s.MaxReportBytes, 16 * 1024 * 1024),
    agentPackageCandidates,
    tlsCert,
    tlsKey,
    tlsCaCert,
  };
}
