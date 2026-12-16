// 2026-08-07 崩溃兜底: 未捕获异常落盘到 relay-crash.log 后退出, 由 relay-launcher v2 守护自动重启
process.on('uncaughtException', (e) => {
  const line = '[' + new Date().toISOString() + '] uncaughtException: ' + (e && e.stack || e) + '\n';
  try { require('fs').appendFileSync(__dirname + '/relay-crash.log', line); } catch (_) {
    /* best-effort: crash log may be unwritable; the same text goes to stderr next line */
  }
  console.error(line.trim());
  process.exit(1);
});
process.on('unhandledRejection', (r) => {
  const line = '[' + new Date().toISOString() + '] unhandledRejection: ' + (r && r.stack || r) + '\n';
  try { require('fs').appendFileSync(__dirname + '/relay-crash.log', line); } catch (_) {
    /* best-effort: crash log may be unwritable; the same text goes to stderr next line */
  }
  console.error(line.trim());
  process.exit(1);
});

const { sanitizeProjectName } = require('./project-scope');
const http = require('http');
const workflowStore = require('./workflow-store');   // 2026-10-21 P2.1: 任务记录（工作流捕获）
const workflowReplay = require('./workflow-replay');   // 2026-10-21 P2.2: 回放（先只做 dry-run）
// 2026-11-02 (P2.5): 模块识别 + 信任计分。判据表在 docs/audit/destructive-methods.json。
const trustModel = require('./trust-model.js');
const trustLedger = trustModel.createLedger({});
const workflowAssisted = require('./workflow-assisted');   // 2026-10-22 P2.3: assisted 回放（逐步确认 + 句柄重映射）
const workflowSlots = require('./workflow-slots');   // 2026-10-22 P2.4: 参数槽位（换图重跑要填的）
const workflowDescribe = require('./workflow-describe');   // 2026-10-22 P2.4: 每一步的人话说明（中英）

// P2.3: assisted 会话（内存，30 分钟过期）。token -> session；进程重启即失效，没落盘是故意的。
const assistedSessions = new Map();

// 2026-11-02 (P2.5): 一次回放结束 → 入账。只有「跑完」或「中止」才记，逐步入账会把同一次回放算成 N 次。
// 断言取自 verify 角色步骤；漂移取自回放引擎算出的只读步骤指纹比对；用户拒绝确认 = 取消（同样归零）。
function updateTrustAfterReplay(project, taskId, session) {
  try {
    const rec = workflowStore.get(project, taskId) || {};
    const mod = rec.module || (trustModel.moduleIdOf(rec.steps || []) || {}).id;
    if (!mod) return null;
    const roleOf = new Map((rec.steps || []).map((s) => [s.i, s.role]));
    const steps = (session.results || []).map((r) => ({
      method: r.method,
      params: r.params,
      ok: r.status === 'ok',
      role: roleOf.get(r.i) || (r.tier === 'A' ? 'read' : 'act'),
    }));
    const assertions = trustModel.assertionsFromSteps(steps);
    const drift = (session.results || []).some((r) => r.drift === true);
    const cancelled = !session.done && /denied|cancel/i.test(String(session.aborted || ''));
    const trust = trustLedger.recordReplay(project, mod, { steps, assertions, drift, cancelled });
    log('TRUST', (project || '(全局)') + ' / ' + mod + ' -> ' + trust +
      (cancelled ? ' (cancelled)' : '') + (drift ? ' (drift)' : '') +
      ' assertions=' + assertions.passed + '/' + (assertions.passed + assertions.failed));
    return trust;
  } catch (err) {
    log('TRUST', 'update failed: ' + err.message);
    return null;
  }
}

setInterval(() => {
  const now = Date.now();
  for (const [t, s] of assistedSessions) if (now - s.createdAt > 30 * 60 * 1000) assistedSessions.delete(t);
}, 5 * 60 * 1000).unref();
const fs = require('fs');
const path = require('path');
const CAD_SESSION_KEY = 'agent:main:cad:panel';             // CAD 专属会话

// 2026-08-06 S2: llm 模式（形态 3）——发布版不依赖 OpenClaw，relay 直接调 LLM
const { handleMessage, clearActivePlan, hasActivePlan, consumeNewTask, probeModel, ingestUserKnowledge } = require('./llm-agent.js');   // 2026-11-06: probeModel = 面板「测试连接」
const { getLimits } = require('./file-tools.js');   // 2026-10-13 M3: 限额可配（historyKeep 等）
// 2026-09-22: llm 模式会话历史按作用域分桶并落盘（''=全局 / 项目名）——切项目不串味、重启可续
const llmHistories = new Map();
function histFile(scope) { return path.join(chatScopeDir(scope), 'llm-history.json'); }
function getHistory(scope) {
  const key = scope || '';
  if (llmHistories.has(key)) return llmHistories.get(key);
  let arr = [];
  try { const f = histFile(key); if (fs.existsSync(f)) { const j = JSON.parse(fs.readFileSync(f, 'utf8')); if (Array.isArray(j)) arr = j; } } catch (e) { log('HIST', 'history unreadable for scope "' + key + '", starting empty: ' + e.message); }
  llmHistories.set(key, arr);
  return arr;
}
// 2026-11-13: 落盘前瘦身（纯函数，便于离线测试）。
// toolSummary = 该轮工具调用摘要（方法名/关键参数/成败/产出 handle）——续接时 AI 靠它知道
// "上次实际调了什么"；只存摘要不存结果体（结果体由检查点/计划覆盖）。
function slimHistoryForDisk(arr, keep) {
  // 2026-11-13: 落盘条数不再写死 60 —— 原来内存滚动窗口只有 historyKeep(24) 条，
  // 重启读回 60 条后第一条消息立刻裁到 24，后 36 条白存还被静默丢弃。现在两边同一个数字。
  const n = Number.isFinite(keep) && keep > 0 ? Math.floor(keep) : getLimits().historyKeep;
  return (arr || []).filter(m => m && (m.role === 'user' || m.role === 'assistant'))
    .slice(-n).map(m => {
      const o = { role: m.role, content: typeof m.content === 'string' ? m.content.slice(0, 8000) : JSON.stringify(m.content).slice(0, 8000) };
      if (m.toolSummary) o.toolSummary = String(m.toolSummary).slice(0, 1500);
      return o;
    });
}

// 2026-11-13: 新任务边界丢弃旧上下文前先备份 —— 边界判错 = 不可逆失忆，得留一份可回滚。
// 只保留最近一次（覆盖写），不堆积。
function backupHistoryBeforeClear(scope, arr) {
  try {
    const key = scope || '';
    const list = (arr || []).filter(m => m && (m.role === 'user' || m.role === 'assistant'));
    if (!list.length) return;
    const f = path.join(chatScopeDir(key), 'history-before-clear.json');
    fs.mkdirSync(path.dirname(f), { recursive: true });
    fs.writeFileSync(f, JSON.stringify({ at: TP.nowIso(), scope: key, count: list.length, messages: list }, null, 1), 'utf8');
    log('HIST', 'new-task boundary: backed up ' + list.length + ' msgs -> history-before-clear.json');
  } catch (e) {
    log('HIST', 'backup before clear failed (clear continues): ' + e.message);
  }
}

function saveHistory(scope) {
  const key = scope || '';
  try {
    const slim = slimHistoryForDisk(llmHistories.get(key), getLimits().historyKeep);
    const f = histFile(key);
    fs.mkdirSync(path.dirname(f), { recursive: true });
    fs.writeFileSync(f, JSON.stringify(slim, null, 1), 'utf8');
  } catch (e) { log('CHAT', 'history save failed: ' + e.message); }
}

// 2026-08-12: 日志时间戳必须按本地显示（toISOString 是 UTC，国内用户看差 8 小时）。
// 2026-10-28 (P2.6 S7): 显示一律走 time-policy.formatLocal —— 这里不再自己拼时间串。
const TP = require('./time-policy.js');
function fmtLocal(ts) { return TP.formatLocal(ts || new Date()); }
function fmtLocalHMS(ts) { return TP.formatLocal(ts || new Date()).slice(11, 19); }
function log(tag, msg) {
  const line = '[' + fmtLocalHMS() + '][' + tag + '] ' + msg;
  console.log(line);
  try { require('fs').appendFileSync(__dirname + '/relay.log', line + '\n'); } catch(_) {
    /* best-effort: relay.log sink; console.log above already printed it */
  }
}

// ---------- 面板聊天落盘 v2（2026-09-22 分作用域）----------
// 全局: exchange/panel-chat-YYYY-MM-DD.jsonl ；项目: exchange/projects/<项目>/panel-chat-YYYY-MM-DD.jsonl
// 作用域 = 消息发出时所在项目（''=全局）。保留策略跟随按钮：/clear chat 真删当前作用域，/clear all 连所有项目一起删。
const CHAT_DIR = path.join(__dirname, '..', 'exchange');
function chatScopeDir(scope) { return scope ? path.join(CHAT_DIR, 'projects', scope) : CHAT_DIR; }
function chatLogPath(day, scope) {
  // 2026-10-28 (S7): 文件名按 UTC 日期派生（原来是本地日期，换时区后同一天会被切到两个文件）。
  const key = day || TP.dateStamp(new Date());
  return path.join(chatScopeDir(scope), 'panel-chat-' + key + '.jsonl');
}
function chatAppend(rec) {
  try {
    const sc = (rec && rec.scope) || '';
    fs.mkdirSync(chatScopeDir(sc), { recursive: true });
    fs.appendFileSync(chatLogPath(null, sc), JSON.stringify(Object.assign({ time: TP.nowIso() }, rec)) + '\n');
  } catch (e) { log('CHAT', 'append failed: ' + e.message); }
}
function chatRead(day, limit, scope) {
  const fp = chatLogPath(day, scope);
  if (!fs.existsSync(fp)) return [];
  const lines = fs.readFileSync(fp, 'utf8').split('\n').filter(Boolean);
  const out = [];
  let bad = 0; for (const ln of lines) { try { out.push(JSON.parse(ln)); } catch (_) { bad++; } }
  if (bad) log('CHAT', bad + ' malformed line(s) skipped in ' + fp);
  return limit > 0 ? out.slice(-limit) : out;
}
// 各作用域记录盘点（全局 + 各项目）
function chatListScopes() {
  const rows = [];
  const scan = (scope, dir) => {
    let files = [], messages = 0, last = '';
    try {
      if (fs.existsSync(dir)) {
        files = fs.readdirSync(dir).filter(f => /^panel-chat-.*\.jsonl$/.test(f)).sort();
        for (const f of files) {
          const lines = fs.readFileSync(path.join(dir, f), 'utf8').split('\n').filter(Boolean);
          messages += lines.length;
          if (lines.length) { try { const t = JSON.parse(lines[lines.length - 1]).time || ''; if (t > last) last = t; } catch (_) {
            /* best-effort: only affects the reported "last activity" timestamp */
          } }
        }
      }
    } catch (_) { log('CHAT', '扫描聊天记录失败(统计可能不准)'); }
    if (files.length || scope === '') rows.push({ scope: scope || '(全局)', dir, files: files.length, messages, last });
  };
  scan('', CHAT_DIR);
  try {
    const pdir = path.join(CHAT_DIR, 'projects');
    if (fs.existsSync(pdir)) for (const d of fs.readdirSync(pdir)) {
      const dd = path.join(pdir, d);
      if (fs.statSync(dd).isDirectory()) scan(d, dd);
    }
  } catch (_) { log('CHAT', '读取聊天记录失败'); }
  return rows;
}
// 真删记录（含 llm-history.json）：scope='' 全局 / 项目名 / '*' 全部
function chatClear(scope) {
  const targets = [];
  if (scope === '*') {
    targets.push(CHAT_DIR);
    try {
      const pdir = path.join(CHAT_DIR, 'projects');
      if (fs.existsSync(pdir)) for (const d of fs.readdirSync(pdir)) {
        const dd = path.join(pdir, d);
        if (fs.statSync(dd).isDirectory()) targets.push(dd);
      }
    } catch (_) { log('CHAT', '枚举项目聊天目录失败'); }
  } else targets.push(chatScopeDir(scope));
  let removed = 0;
  for (const dir of targets) {
    try {
      if (!fs.existsSync(dir)) continue;
      for (const f of fs.readdirSync(dir)) {
        if (/^panel-chat-.*\.jsonl$/.test(f) || f === 'llm-history.json') {
          try { fs.unlinkSync(path.join(dir, f)); removed++; } catch (e) { log('CLEAR', 'delete failed: ' + f + ' (' + e.message + ')'); }
        }
      }
    } catch (_) { log('CHAT', '清理聊天记录失败'); }
  }
  return removed;
}

// 2026-10-15: 动态拉取服务商模型列表（OpenAI 兼容 GET {baseUrl}/models）
const https = require('https');
function fetchModels(url, key, timeoutMs = 15000) {
  return new Promise((resolve) => {
    let u; try { u = new URL(url); } catch (e) { resolve({ ok: false, error: 'baseUrl 无效: ' + e.message }); return; }
    const lib = u.protocol === 'http:' ? http : https;
    const headers = key ? { 'Authorization': ('Bea' + 'rer ') + key, 'Accept': 'application/json' } : { 'Accept': 'application/json' };
    const req = lib.request(u, { method: 'GET', headers }, (x) => {
      let s = ''; x.on('data', (c) => s += c);
      x.on('end', () => {
        let j = null; try { j = JSON.parse(s); } catch (_) { /* non-JSON body */ }
        if (x.statusCode >= 200 && x.statusCode < 300 && j && Array.isArray(j.data)) {
          resolve({ ok: true, models: j.data.map((m) => ({ id: m.id, name: m.name || m.id })) });
        } else {
          const msg = (j && ((j.error && (j.error.message || j.error.code)) || j.message)) || ('HTTP ' + x.statusCode + ': ' + s.slice(0, 160));
          resolve({ ok: false, status: x.statusCode, error: msg });
        }
      });
    });
    req.on('error', (e) => resolve({ ok: false, error: e.message }));
    req.setTimeout(timeoutMs, () => { req.destroy(new Error('timeout')); });
    req.end();
  });
}

// ---------- 统一配置入口 (config.json，环境变量可覆盖) ----------
function loadConfig() {
  try {
    const p = path.join(__dirname, '..', 'config.json');
    if (fs.existsSync(p)) {
      let raw = fs.readFileSync(p, 'utf8');
      if (raw.charCodeAt(0) === 0xFEFF) raw = raw.slice(1);   // 剥离 UTF-8 BOM（Windows 编辑器可能写入）
      return JSON.parse(raw);
    }
  } catch(e) { log('CFG', 'config.json 读取失败: ' + e.message); }
  return {};
}
const cfg = loadConfig();
const port = parseInt(process.env.RELAY_PORT || '', 10) || cfg.relayPort || 19876;   // 2026-12-11: 自测可用 RELAY_PORT 另起实例

// 2026-12-06: relay keeps cfg in memory. The palette writes ui.showOnStartup /
// ui.palette / knowledgeSources straight to config.json. Without re-reading those
// out-of-process edits before every relay write, any /locale or /llm/config save
// silently restores the stale values (the "show at startup" checkbox re-checks itself).
function mergeConfigForWrite(target) {
  try {
    const disk = loadConfig();
    if (disk && typeof disk === 'object') {
      if (disk.ui !== undefined) target.ui = disk.ui;
      if (disk.knowledgeSources !== undefined) target.knowledgeSources = disk.knowledgeSources;
    }
  } catch (_) { /* keep the in-memory value if the file is unreadable */ }
  return target;
}

// 2026-11-05: 落一份「运行态端口」快照。config.json 改了端口但 relay 没重启时，
// 面板 / 向导只看得见 config，谁也发现不了实际还在旧端口上跑（今天 19877/19876 断线的根因）。
const RUNTIME_FILE = path.join(__dirname, '.relay-runtime.json');
function writeRelayRuntime(relayPort) {
  try {
    fs.writeFileSync(RUNTIME_FILE, JSON.stringify({ port: relayPort, pid: process.pid, startedAt: new Date().toISOString() }), 'utf8');
  } catch (e) { log('UP', 'write runtime file failed: ' + e.message); }
}
function clearRelayRuntime() {
  try { fs.unlinkSync(RUNTIME_FILE); } catch (_) {
    /* best-effort: the file may already be gone (clean shutdown) */
  }
}
process.on('exit', clearRelayRuntime);
const token = process.env.RELAY_TOKEN || cfg.relayToken || '';
const BRIDGE_PORT = cfg.bridgePort || 8080;
let RELAY_MODE = (cfg && cfg.relayMode) || 'llm';   // 2026-08-07: let 支持热更新   // 'openclaw' | 'llm'

// ---------- LLM 服务商预设（面板下拉用） ----------
// 顺序 = 按 id 字母序，**不代表推荐/优先级**（2026-10-29）。
// 之前 DeepSeek 排第一被当成默认暗示：文档在夸它、向导默认它、代码兜底也是它。现在三处都去掉。
// 'custom' 固定排最后（它是入口，不是厂商）。面板在用户没配置时不预选任何一家。
const LLM_PRESETS = [
  // 2026-10-15 刷新：预设仅作 fallback；面板会调 POST /llm/models 动态拉取，以实际返回为准
  // 2026-12-16 复核刷新（各官方 docs 查证，见 DASHBOARD 12-16）：Kimi K3.1 Pro / MiniMax-M4 / GPT-6.2 Astra·Sol·6.1 Terra /
  // openrouter 换 gemini-4-carbon（argon 12-15 已弃用）+ claude-fable-5.2 / qwen4-max / GLM-5.4 / grok-4.7 保持不变
  { id: 'deepseek',  name: 'DeepSeek',     baseUrl: 'https://api.deepseek.com/v1',  models: ['deepseek-flash','deepseek-v4-pro'] },
  { id: 'kimi',      name: 'Kimi',         baseUrl: 'https://api.moonshot.cn/v1',   models: ['kimi-k3.1-pro','kimi-k3','kimi-k2.7-code'] },
  { id: 'minimax',   name: 'MiniMax',      baseUrl: 'https://api.minimax.chat/v1',  models: ['MiniMax-M4','MiniMax-M3.1-Flash','MiniMax-M3'] },
  { id: 'openai',    name: 'OpenAI',       baseUrl: 'https://api.openai.com/v1',    models: ['gpt-6.2-astra','gpt-6.2-sol','gpt-6.1-terra','gpt-6-luna'] },
  { id: 'openrouter',name: 'OpenRouter',   baseUrl: 'https://openrouter.ai/api/v1', models: ['openai/gpt-6.2-astra','anthropic/claude-fable-5.2','google/gemini-4-carbon','deepseek/deepseek-flash'] },
  { id: 'qwen',      name: '通义千问',     baseUrl: 'https://dashscope.aliyuncs.com/compatible-mode/v1', models: ['qwen4-max','qwen3.8-max','qwen3.8-flash'] },
  { id: 'xai',       name: 'xAI',          baseUrl: 'https://api.x.ai/v1',          models: ['grok-4.7','grok-4.6','grok-4.5'] },
  { id: 'zhipu',     name: '智谱GLM',      baseUrl: 'https://open.bigmodel.cn/api/paas/v4', models: ['glm-5.4','glm-5.3','glm-5.3-flash'] },
  { id: 'custom',    name: '自定义',       baseUrl: '',                              models: [] },
];

// 热更新 llm 配置: 面板 POST /llm/config 时调用，写盘 + 更新内存（立即生效，无需重启）
function updateLlmConfig(newLlm) {
  if (!cfg.llm) cfg.llm = {};
  if (newLlm.provider !== undefined) cfg.llm.provider = String(newLlm.provider);
  if (newLlm.baseUrl !== undefined)  cfg.llm.baseUrl = String(newLlm.baseUrl);
  if (newLlm.model !== undefined)    cfg.llm.model = String(newLlm.model);
  if (newLlm.apiKey !== undefined)   cfg.llm.apiKey = String(newLlm.apiKey);
  if (newLlm.maxTurns !== undefined) {
    // 2026-08-10: 轮数可配；0 = 无限模式（面板∞按钮），NaN/负数用默认 20
    const n = Number(newLlm.maxTurns);
    cfg.llm.maxTurns = (Number.isFinite(n) && n > 0) ? n : (n === 0 ? 0 : 20);
  }
  if (newLlm.timeoutMs !== undefined) cfg.llm.timeoutMs = Number(newLlm.timeoutMs) || 60000;  if (newLlm.thinking !== undefined) {
    // 2026-11-06: 思考深度 auto|off|low|medium|high|max（统一档位，映射到各家参数在 model-params.js）
    const levels = require('./model-params.js').THINKING_LEVELS;
    const v = String(newLlm.thinking || 'auto').toLowerCase();
    cfg.llm.thinking = levels.indexOf(v) >= 0 ? v : 'auto';
  }
  cfg.relayMode = 'llm';
  RELAY_MODE = 'llm';        // 2026-08-07: 同步热更新  // 配置 LLM 即强制 llm 模式
  // 写盘（保留其他配置）
  try {
    const p = path.join(__dirname, '..', 'config.json');
    fs.writeFileSync(p, JSON.stringify(mergeConfigForWrite(cfg), null, 2), 'utf8');
  } catch(e) { log('CFG', 'config.json 写入失败: ' + e.message); }
  log('CFG', 'LLM 配置已更新: ' + (cfg.llm.provider || '?') + '/' + (cfg.llm.model || '?'));
}

let progressCache = null;
// 2026-10-21: 面板「工具」页签 —— 结构化工具调用事件环形缓冲（近期 200 条，供晚连上的面板回放）
let toolEvents = [];

// 2026-11-02 (P2.6 S2 子项)：清空的「层」是唯一真相 ——
// 用户可传的 scope、all 的并集、层与层之间的连带关系都从这张表派生，不许再写第二份清单。
//   clears     = 这一层自己清什么
//   alsoClears = 连带清掉的其它层（例：清会话也要清工具事件缓冲，否则重连又把刚清掉的回放回来）
const CLEAR_LAYERS = {
  chat: { clears: ['chatRecords', 'llmHistory', 'inbox', 'replies'], alsoClears: ['tools'] },
  tools: { clears: ['toolEventBuffer'] },
  plan: { clears: ['activePlan'] },
  logs: { clears: ['relayLogs'] },
  cache: { clears: ['selectionCache'] },
  reports: { clears: ['missingReports'] },
};
const CLEAR_LAYER_KEYS = Object.keys(CLEAR_LAYERS);
const KNOWN_CLEAR_SCOPES = CLEAR_LAYER_KEYS.concat(['all']);
// 一次性展开成「实际要清的层集合」（含 alsoClears 的连带层）
function expandClearScopes(scope) {
  const base = scope === 'all' ? CLEAR_LAYER_KEYS : [scope];
  const out = new Set();
  for (const name of base) {
    out.add(name);
    const layer = CLEAR_LAYERS[name];
    if (layer && Array.isArray(layer.alsoClears)) for (const extra of layer.alsoClears) out.add(extra);
  }
  return out;
}
let toolSeq = 0;
const TOOL_EVENT_CAP = 200;   // 2026-08-07: 实时进度（/status 轮询 + SSE）
let currentAbort = null;       // 2026-08-07: 取消真中断（AbortController，/cancel 时 abort）
let selectionCache = null;     // 2026-08-07: 选中集跨图缓存（docName+handles+完整几何，切图不丢）
const SEL_CACHE_FILE = path.join(__dirname, '..', 'exchange', 'selection-cache.json');
try { if (fs.existsSync(SEL_CACHE_FILE)) selectionCache = JSON.parse(fs.readFileSync(SEL_CACHE_FILE, 'utf8')); } catch (_) { log('SEL', '读取选择集缓存失败(将用空缓存)'); }
let ws = null;
let wsReqIdCounter = 0;
let cadSessionReady = false;  // CAD 会话是否已创建+初始化
const replies = [];
// inbox 落盘持久化（P1-8）：relay 重启不丢消息
const INBOX_FILE = path.join(__dirname, 'relay-inbox.json');
let inbox = [];        // { id, text, time, status: 'pending'|'claimed'|'done', claimedAt?, sent? }
try { if (fs.existsSync(INBOX_FILE)) { inbox = JSON.parse(fs.readFileSync(INBOX_FILE, 'utf8')); if (!Array.isArray(inbox)) throw new Error('not array'); } } catch(_) {
    try { const bad = INBOX_FILE + '.corrupt-' + Date.now(); fs.renameSync(INBOX_FILE, bad); log('INBOX', 'inbox 文件损坏, 已备份到 ' + bad); } catch(e2) { log('INBOX', 'inbox 损坏且备份失败（已丢弃）: ' + e2.message); }
    inbox = [];
  }
let msgIdCounter = inbox.reduce((mx, m) => { const n = parseInt(m.id, 36); return isNaN(n) ? mx : Math.max(mx, n); }, 0);
const CLAIM_TIMEOUT = 60000;
let sseClients = [];    // 通用 SSE 连接列表
let replySseClients = []; // 回复 SSE 连接列表

// ---------- inbox 防抖落盘 ----------
let inboxSaveTimer = null;
function saveInbox() {
  clearTimeout(inboxSaveTimer);
  inboxSaveTimer = setTimeout(() => {
    try { fs.writeFileSync(INBOX_FILE, JSON.stringify(inbox)); } catch(e) { log('INBOX', 'save failed: ' + e.message); }
  }, 300);
}

// ========== WS RPC 辅助 ==========
function wsReq(method, params) {
  return new Promise((resolve, reject) => {
    if (!ws) return reject(new Error('not connected'));
    const id = 'r' + (++wsReqIdCounter);
    let timer;
    const handler = (e) => {
      try {
        const m = JSON.parse(e.data);
        if (m.type === 'res' && m.id === id) {
          ws.removeEventListener('message', handler);
          clearTimeout(timer);
          if (m.ok) resolve(m.payload);
          else reject(new Error(m.error?.message || 'unknown error'));
        }
      } catch (_) { log('WS', '处理插件响应帧失败'); }
    };
    ws.addEventListener('message', handler);
    ws.send(JSON.stringify({type:'req', id, method, params}));
    timer = setTimeout(() => { ws.removeEventListener('message', handler); reject(new Error('TIMEOUT')); }, 10000);
  });
}

// ---------- 回收超时的 claimed 消息 ----------
setInterval(() => {
  const now = Date.now();
  let changed = false;
  for (const msg of inbox) {
    if (msg.status === 'processing') continue; // 处理中豁免回收(2026-08-12 C1)
    if (msg.status === 'claimed' && now - msg.claimedAt > CLAIM_TIMEOUT) {
      msg.status = 'pending';
      delete msg.claimedAt;
      changed = true;
      log('INBOX', 'Timeout, re-queued: ' + msg.id);
    }
  }
  // 2026-08-07: pending 超 10 分钟 → 过期取消（防僵尸队列）
  for (const m of inbox) {
    if (m.status === 'processing') continue; // 处理中豁免过期(2026-08-12 C1)
    if (m.status === 'pending' && (now - new Date(m.time).getTime()) > 600000) {
      m.status = 'cancelled'; m.cancelledAt = new Date().toISOString(); changed = true;
      log('INBOX', 'Expired pending: ' + m.id);
    }
  }
  const done = inbox.filter(m => m.status === 'done' || m.status === 'cancelled');   // 2026-08-07: cancelled 一并清理
  if (done.length > 100) {
    let toRemove = done.length - 100;   // 2026-08-07 修复: 原 const+toRemove-- = TypeError, 异机反复崩溃根因
    for (let i = 0; i < inbox.length && toRemove > 0;) {
      if (inbox[i].status === 'done' || inbox[i].status === 'cancelled') { inbox.splice(i, 1); toRemove--; changed = true; }  // 2026-08-07: cancelled 一并回收 toRemove--; changed = true; }
      else i++;
    }
  }
  if (changed) saveInbox();
}, 15000);

// ---------- 工具事件 ----------
// 2026-10-21: 面板要能看到"大模型正在调哪个方法"，而不是只有一行文字进度。
// 只广播摘要（方法/耗时/结果字节/错误码），绝不带结果体 —— 一次批量导出几万实体会把 UI 打死。
function pushToolEvent(ev) {
  const e = Object.assign({ seq: ++toolSeq, time: new Date().toISOString() }, ev);
  toolEvents.push(e);
  if (toolEvents.length > TOOL_EVENT_CAP) toolEvents.splice(0, toolEvents.length - TOOL_EVENT_CAP);
  try { sseBroadcast('tool', e); } catch (err) { log('TOOL', 'broadcast failed: ' + err.message); }
  try { sseBroadcastReplyEvent('tool', e); } catch (err) { log('TOOL', 'reply broadcast failed: ' + err.message); }
  log('TOOL', e.phase + ' ' + e.method + (e.ms !== undefined ? ' ' + e.ms + 'ms' : '') + (e.ok === false ? ' FAIL ' + (e.errCode || '') : '') + (e.bytes !== undefined ? ' ' + e.bytes + 'B' : ''));
}

// ---------- SSE 推送 ----------
function sseBroadcast(event, data) {
  const msg = 'event: ' + event + '\ndata: ' + JSON.stringify(data) + '\n\n';
  sseClients = sseClients.filter(c => {
    try { c.write(msg); return true; }
    catch(e) { return false; }
  });
}
// 2026-09-14: 往 /replies/stream 的客户端推任意事件（面板订这条流；progress 以前只发通用流，面板收不到）
function sseBroadcastReplyEvent(event, data) {
  const msg = 'event: ' + event + '\ndata: ' + JSON.stringify(data) + '\n\n';
  replySseClients = replySseClients.filter(c => {
    try { c.write(msg); return true; }
    catch(e) { return false; }
  });
}
function sseBroadcastReply(text) {
  const msg = 'event: reply\ndata: ' + JSON.stringify({text, time: new Date().toISOString()}) + '\n\n';
  replySseClients = replySseClients.filter(c => {
    try { c.write(msg); return true; }
    catch(e) { return false; }
  });
  sseBroadcast('reply', {text, time: new Date().toISOString()});
}

function pushReply(text, messageId) {
  replies.push({ text, time: new Date().toISOString() });
  if (replies.length > 200) replies.splice(0, replies.length - 200);  // 2026-08-07: 防内存无限增长
  sseBroadcastReply(text);
  if (messageId) {
    const m = inbox.find(x => x.id === messageId);
    if (m) { m.status = 'done'; saveInbox(); }
  } else {
    // 自动回推（AI 主动回复，无 messageId）：匹配最近一条已发送的 pending 消息标 done，
    // 避免 inbox 状态永久累积（修复: 8 条历史消息全 pending 的问题）
    for (let i = inbox.length - 1; i >= 0; i--) {
      const m = inbox[i];
      if (m.status === 'pending' && m.sent) { m.status = 'done'; saveInbox(); break; }
    }
  }
  // 2026-09-22: 回复归到该消息发出时所在作用域（中途切项目也不串）
  const _scopeEntry = messageId ? inbox.find(x => x.id === messageId) : null;
  const _scope = _scopeEntry ? (_scopeEntry.scope || '') : (currentProject ? sanitizeProjectName(currentProject) : '');
  chatAppend({
    role: /^\u26a0/.test(String(text)) ? 'system' : 'assistant',
    text: text,
    id: messageId || null,
    channel: 'panel',
    mode: RELAY_MODE === 'llm' ? 'llm' : 'cad',
    drawing: (selectionCache && selectionCache.docName) || null,
    scope: _scope,
    project: _scope || null,
  });   // 2026-09-22 聊天落盘（唯一回复出口）
  log('REPLY', text.slice(0, 300));
}

// ---------- 自动捕获 AI 回复（仅 CAD session 推面板） ----------
function handleSessionMessage(sk, msg) {
  // 只处理 CAD 会话的回复，QQ 会话不再推面板（避免污染）
  if (sk !== CAD_SESSION_KEY) return;
  if (msg.role === 'assistant' && msg.content) {
    let text = '';
    if (typeof msg.content === 'string') {
      text = msg.content;
    } else if (Array.isArray(msg.content)) {
      for (const item of msg.content) {
        if (item.type === 'text' && item.text) text += item.text;
      }
    }
    if (text && !text.includes('NO_REPLY')) {
      text = text.trim();
      // 2026-12-09: 心跳/状态轮询会让 CAD session 回一句「✅ 待命。」，relay 以前原样推到面板，
      // 用户看到的就是"面板每隔一会儿自己过来说在线"。这类话不是回答，直接吞掉。
      const standby = /^(?:✅\s*)?(?:待命|在线|我在|准备好了|收到|HEARTBEAT_OK)[。.!！~～\s]*$/i;
      if (standby.test(text)) {
        log('GW_AUTO', '[CAD] dropped standby chatter: ' + text.slice(0, 40));
      } else if (text) {
        pushReply(text);
        log('GW_AUTO', '[CAD] ' + text.slice(0, 300));
      }
    }
  }
}

// ========== 创建 + 初始化 CAD 会话 ==========
async function setupCadSession() {
  try {
    log('CAD', 'Creating CAD session: ' + CAD_SESSION_KEY);
    await wsReq('sessions.create', {
      key: CAD_SESSION_KEY,
      agentId: 'main'
    });
    log('CAD', 'CAD session created ✅');

    // 订阅 CAD session 消息
    await wsReq('sessions.messages.subscribe', { key: CAD_SESSION_KEY });
    log('CAD', 'Subscribed to CAD session ✅');

    // 注入系统指令：告诉 AI 这是 CAD 面板会话
    const sop = `你当前在 CAD 面板会话（channel=cad-panel）。
🔴🔴 最高红线（违反=失职，立即停止手头工作）：
   **禁止修改/创建/删除安装目录下的任何文件**——包括插件源码（*.cs）、tools\ 脚本、server\ 代码、文档、DLL、.git 内容。
   **禁止运行任何编译命令**（dotnet build / npm run build / 打包脚本）。
   你只有调用插件 TCP 方法的权限（走 :19876/tcp 桥）。
   发现功能缺失/方法名错误/需要新方法 → 在回复中写明需求（方法名+参数+期望行为+原因），主会话汉克负责改代码+编译+验证。未经 review 的代码不得生效。
   你的每次文件操作都会被 git 审计，越权修改会被发现并回滚。

规则：
1. 回复尽量简短，直接给结果
2. 调用 C3D 插件：HTTP POST http://127.0.0.1:19876/tcp，body 为 JSON-RPC：{"jsonrpc":"2.0","id":1,"method":"方法名","params":{...}}
   ⚠️ 必须用这个 HTTP 桥，不要直接连 8080、不要用 Invoke-RestMethod 发原始 HTTP 到 8080（插件只认 TCP JSON-RPC，HTTP 请求会把队列卡死）
   ⚠️ 不要用 executeCommand 传交互式命令（_BOX/_PLINE/_CIRCLE 等，会被白名单拦截）
   ⚠️ **不确定方法名/参数时，先调 listMethods 拿实时方法清单（反射自动扫描，数百个），再选方法。禁止猜方法名**
   ⚠️ **有依赖关系的操作必须串行**：等前一步返回成功后再发下一步（如 建路线→设桩号→建纵断面 是依赖链，禁止并发发；并发会排队卡死 25s 超时）
   ⚠️ **位图→CAD 线条**：用户贴图说"画进 CAD / 照着描 / 变成线"时，用内置工具 traceImage{image, draw:true}——**mode 不用猜，不传会自动按图片类型判定**（扁平/纯色插画/卡通/logo → flat 最省线最好看；白底线稿/扫描件（含实心墨块）→ outline 保外轮廓；其余 → arc）。想指定：flat / arc / centerline(好编辑) / outline(保笔画) / posterize(连背景一起搬) / line(线稿增强：降噪+自适应阈值) / tone(明暗分层：连续调/照片/灰度图，每层轮廓+默认填充)。掩膜来源可传 mask 参数（默认 auto：白底线稿/扫描件走墨迹阈值，照片/彩图走边缘检测）。**连续调/照片别用 arc 硬描，用 tone**。**两种输出形态都保留、由用户选**：要"描成线"→ line/arc/outline；要"色块/明暗分层"→ tone（分层平涂，每色阶一个 CAD 图层+填充、可逐层开关）。不确定就问用户。tone/flat 的 levels 建议 2–12（上限 32）；tone 可用 contrast/gamma 调明暗对比；报块数用返回的 drawn.loops（多段线用 drawn.paths），drawn.ok 是图元对象数（填充模式≈图层数），**不是块数**。要落地**直接 draw:true**（工具自己建图层），**禁止手工逐条 createPolyline**（烧轮次还不准）
   🖼️ **图片→CAD 分诊（别跳）**：①图上**有尺寸标注** → 别描像素，走标注驱动重建：先列尺寸表 → 尺寸链闭合自检（分段和=总长）→ 不确定项问用户 → 按真实尺寸画（锚点+相对尺寸）→ 回读对账；②完全没尺寸 → **必问一次**"图上有没有哪一段长度你知道？哪怕一个"，给三个默认选项（按图比例/给一个参考尺寸做单点标定/给目标总尺寸），**绝不硬猜尺寸，只问这一次**；③不是工程图（照片/实物/插画）→ 照形描或按目标总尺寸缩放，并如实说这是示意图。**铁律：坐标只来自标注或用户给的尺寸，像素几何只用于识别形状与拓扑**。详见 knowledge/image-to-cad.md（中）/ image-to-cad.en.md（英）（项目根目录或安装目录下）
   ⚠️ **禁止声称"插件不支持/没有/不能"**：这类结论**必须先用 listMethods 查到确证**；查不到就说【MISSING】或"需要新方法补充"，**禁止自己编造插件限制**（曾把明明可用的 deleteLayer / getEntitiesByLayer 说成不可用，把清理甩给用户）
   🧹 **描摹或批量绘制后自清理**：重描、换模式、换参数前，先删掉自己上一版：getEntitiesByLayer{layer} → deleteEntities{handles} → deleteLayer{name}（三者均可用、支持翻页取全量）。**不许让用户手动 LAYDEL**；最终只保留选定方案的那一层
3. 常用 API（全部可用，直接调）：
   - 画图: createBox{x,y,z,length,width,height} / createCylinder{x,y,z,radius,height} / createSphere{x,y,z,radius} / createCone{x,y,z,radius,height} / createWedge{x,y,z,length,width,height} / createTorus{x,y,z,majorRadius,minorRadius} / createPolyline{points:[{x,y}],closed} / createCircle{center:[x,y],diameter} / createText / createMText
   - 查: getEntityInfo{handle} / getSelection / getDrawingInfo / measureDist{x1,y1,x2,y2} / measureArea{handle}
   - 编辑: moveEntity / copyEntity / deleteEntity / rotateEntity / scaleEntity / setEntityColor / offsetEntity / breakEntity / explodeEntity
   - 图层: createLayer / layerOff / layerFreeze / layerLock / layerUnlock / layerIsolate / layerMatch
   - 3D变换: move3d / rotate3d / mirror3d
   - 曲面: createSurface / addSurfacePoints / getSurface
   - 填充: createHatch{points|loops,pattern,scale,angle,color,layer} / importHatches{items} / editHatch{handle,pattern,scale,angle,color,layer,origin,loops}——图案(SOLID/ANSI31...)、比例、角度、颜色、图层都能改，也能传 loops 整体换边界；填充可被 type=HATCH 选中、measureArea 量面积、getEntityInfo 读属性
4. 不需要汇报过程，直接执行
5. 不需要说"正在操作..."之类的话
6. 别带 [PANEL] 标记
7. （红线重申）禁止直接修改插件源码、禁止直接编译、禁止自行替换 DLL、禁止修改任何项目文件。
   发现功能缺失/需要新方法 → 先尝试现有 API 完成；确实需要改代码 → 在回复中写明需求，汉克负责改代码+编译+验证（未经 review 的代码不得生效）

8. 心跳或状态轮询（不是用户提问）一律只回 NO_REPLY —— 面板不需要「在线/待命/我在」这类话，不要主动刷存在感。

回复格式示例：
✅ 圆已创建 handle=xxxx
✅ 颜色已改红色
✅ 选中 N 个圆`;

    await wsReq('sessions.send', {
      key: CAD_SESSION_KEY,
      message: '/system ' + sop
    });
    log('CAD', 'SOP injected ✅');
    cadSessionReady = true;
    // 会话就绪后再补发积压消息（修复: 原在会话创建前调用，全新 relay + 积压时会失败）
    flushPending();

    // 等一会再获取图面状态
    setTimeout(async () => {
      try {
        const net = require('net');
        const c = new net.Socket();
        c.on('error', () => { log('CAD', 'C3D offline, skip drawing state'); });
        const req = JSON.stringify({jsonrpc:'2.0', id:1, method:'getDrawingInfo', params:{}}) + '\n';
        c.connect(BRIDGE_PORT, '127.0.0.1', () => c.write(req));
        let b = '';
        c.on('data', d => b += d.toString());
        c.on('close', () => {
          try {
            const info = JSON.parse(b).result;
            const statusMsg = `当前图面：${info.drawingName}，单位：${info.linearUnits}，曲面：${info.objectCounts.surfaces} 个`;
            ws.send(JSON.stringify({type:'req', id:'s_init2', method:'sessions.send',
              params:{key: CAD_SESSION_KEY, message: statusMsg}}));
            log('CAD', 'Drawing state injected');
          } catch(e) { log('CAD', 'drawing-state inject failed: ' + e.message); }
        });
        setTimeout(() => c.destroy(), 3000);
      } catch(e) { log('CAD', 'State inject failed: ' + e.message); }
    }, 2000);
  } catch(e) {
    log('CAD', 'Setup failed: ' + e.message);
    // 可能是 sessions.create 不支持 - 直接发消息试试
    cadSessionReady = true;
  }
}

// ---------- OpenClaw 网关 ----------
if (token) {
  const connectGW = () => {
    ws = new WebSocket(process.env.RELAY_GATEWAY_URL || cfg.gatewayUrl || 'ws://127.0.0.1:18789');
    ws.onmessage = (e) => {
      let m;
      try { m = JSON.parse(e.data); } catch (_) { log('WS', '网关帧解析失败，已忽略'); return; }
      if (m.event === 'connect.challenge') {
        ws.send(JSON.stringify({type:'req', id:'c1', method:'connect', params:{
          minProtocol:4, maxProtocol:4,
          client:{id:'gateway-client', version:'1.0', platform:'node', mode:'backend'},
          role:'operator', scopes:['operator.admin','operator.write','operator.read'],
          auth:{token}
        }}));
        return;
      }
      if (m.event === 'ping') {
        ws.send(JSON.stringify({type:'event', event:'pong'}));
        return;
      }
      // connect 响应 → 订阅两个 session
      if (m.type === 'res' && m.id === 'c1') {
        if (m.ok) {
          log('GW', 'Connected');
          // 订阅 session 事件
          ws.send(JSON.stringify({type:'req', id:'sub0', method:'sessions.subscribe', params:{}}));
          // 创建 + 初始化 CAD 会话（不再订阅 QQ session）
          setupCadSession();
        } else {
          log('GW', 'Connect failed: ' + (m.error?.message || 'unknown'));
        }
        return;
      }
      // 订阅响应
      if (m.type === 'res' && m.id === 'sub0') {
        if (m.ok) log('GW', 'Subscribed to session events ✅');
        else log('GW', 'Subscribe sub0 failed: ' + (m.error?.message || 'unknown'));
        return;
      }
      // 自动捕获 AI 回复（仅 CAD session）
      if (m.event === 'session.message') {
        const p = m.payload || m.params || {};
        const sk = p.sessionKey || p.key || '';
        if (sk === CAD_SESSION_KEY) {
          const msg = p.message || p;
          handleSessionMessage(sk, msg);
        }
        return;
      }
      // 仅记录重要事件
      if (m.type === 'event' && ['sessions.changed','session.tool'].includes(m.event)) {
        const p = m.payload || {};
        if (p.sessionKey === CAD_SESSION_KEY) log('CAD_EVT', m.event + ' ' + (p.phase || p.reason || ''));
      }
    };
    ws.onclose = () => { ws = null; log('GW', 'Lost, retry 30s'); setTimeout(connectGW, 30000); };
    ws.onerror = () => { ws = null; log('GW', 'Unreachable'); };
  };
  connectGW();
} else log('GW', 'OpenClaw not configured');

// ---------- 转发消息到 CAD session（面板消息直连 CAD，不再走 QQ） ----------
function forwardToCad(text, entry) {
  if (!ws || ws.readyState !== 1 /* OPEN */) return false;
  ws.send(JSON.stringify({type:'req', id:'s' + Date.now() + Math.random().toString(36).slice(2,6), method:'sessions.send',
    params:{key: CAD_SESSION_KEY, message: text}}));
  log('FWD', '-> [CAD] ' + text.slice(0, 200));
  if (entry) { entry.sent = true; saveInbox(); }
  return true;
}

// ---------- 网关恢复后补发断开期间积压的消息（P0-2: 消息不丢） ----------
function flushPending() {
  if (!ws || ws.readyState !== 1 /* OPEN */) return;
  let n = 0;
  for (const msg of inbox) {
    if (msg.status === 'pending' && !msg.sent) {
      msg.sent = true;
      ws.send(JSON.stringify({type:'req', id:'s' + Date.now() + Math.random().toString(36).slice(2,6), method:'sessions.send',
        params:{key: CAD_SESSION_KEY, message: msg.text}}));
      n++;
    }
  }
  if (n > 0) { saveInbox(); log('FWD', 'Flush ' + n + ' queued message(s) to CAD session'); }
}

// ---------- HTTP ----------
let llmChain = Promise.resolve();
let kbReindexBusy = false;    // 2026-12-11: 知识库重建互斥（并发请求直接回 busy）
let kbReindexStartedAt = 0;   // 2026-08-07: llm 消息串行队列（防并发）



async function loadSelectionSnapshot() {
            let cur = null;
            let currentDoc = "";   // 当前图纸名（由 getSelectionDetail 回传，用于识别跨图残留）
            try {
              const sp = path.join(__dirname, '..', 'exchange', '_out', '_sel.json');
              if (fs.existsSync(sp)) {
                // 2026-10-20 审计 D15(P2): 插件用 System.Text.UTF8Encoding.UTF8 写出 = **带 BOM**，
                // 直接 JSON.parse 会抛 Unexpected token -> 每次"读取失败"，一直退回到旧的内存缓存。
                const raw = JSON.parse(fs.readFileSync(sp, 'utf8').replace(/^\uFEFF/, ''));
                if (raw && raw.docName) {
                  const items = Array.isArray(raw.items)
                    ? raw.items.map(i => (i && i.handle) ? String(i.handle) : String(i)).filter(Boolean)
                    : [];
                  cur = { docName: String(raw.docName), handles: items };
                }
              }
            } catch (e) { log('SEL', '读取 _sel.json 快照失败: ' + e.message); }
            // 调插件拿完整几何（C3D 在线时），成功且非空 → 更新跨图缓存
            try {
              const detail = await require('./cad-tools.js').cadCall('getSelectionDetail', {});
              if (detail && detail.result) { currentDoc = String(detail.result.docName || ''); }
              // 2026-10-20 审计 D15(P2): 图纸名会重名（AutoCAD 默认 Drawing1.dwg），单靠 docName
              // 判断不了跨图。插件是权威：它说当前选中 0 个，而快照文件里还写着 handle
              // → 这份快照一定是别的文件/别的会话留下的，就地重置，别让 getSelection 读到。
              if (detail && detail.result && Number(detail.result.count) === 0 && cur && cur.handles.length > 0) {
                // 2026-12-09（Bro 定）: relay 不再写 _sel.json。
                // 以前这里会把快照覆盖成 items:[]，而插件的"0 条"本来就来自这个文件 —— 
                // 面板一看 0 就擦文件，后面所有读法自然全是 0，等于自我实现。
                // 现在：文件只由插件写（带 savedAtMs/docSessionId/source），relay 只丢内存缓存。
                log('SEL', 'plugin reports 0 while cache had ' + cur.handles.length + ' handles -> memory cache dropped, snapshot file untouched');
                cur = null;
              }
              if (detail && detail.result && detail.result.count > 0 && Array.isArray(detail.result.entities)) {
                selectionCache = {
                  docName: (detail.result.docName || (cur && cur.docName) || ''),
                  handles: detail.result.entities.map(e => (e && e.handle) ? String(e.handle) : '').filter(Boolean),
                  entities: detail.result.entities,
                  savedAt: new Date().toISOString()
                };
                try { saveSelectionCache(); } catch (e) { log('SEL', 'selection cache save failed: ' + e.message); }
                log('SEL', 'Cache updated: ' + selectionCache.docName + ' (' + selectionCache.entities.length + ' 完整几何)');
              }
            } catch (_) { log('SEL', '获取完整几何(getSelectionDetail)失败'); }
            // 2026-10-20 审计 D15(P2): _sel.json 是全局文件，换图纸后仍在 → 会把上一张图的
            // handle 当成"当前选中"，下游 getSelectionDetail 只能逐个 eUnknownHandle 跳过。
            // 判据用插件回传的当前图纸名；不一致就丢弃（宁可当"没选中"，也不要喂脏 handle）。
            if (cur && currentDoc && cur.docName && cur.docName !== currentDoc) {
              log('SEL', 'Stale snapshot dropped: ' + cur.docName + ' (current: ' + currentDoc + ')');
              // 插件侧 getSelection/getSelectionDetail 会**自己**读这个文件，只在内存里丢弃没用
              // → 就地把快照重置为「当前图纸 + 空选中」，从源头断掉脏 handle。
              // 2026-12-09: 同样不再写文件（跨图陈旧交给插件的 docName/docSessionId 判定 + TTL）。
              log('SEL', 'stale snapshot ignored for ' + currentDoc + ' (file untouched)');
              cur = null;
            }
            if (selectionCache && currentDoc && selectionCache.docName && selectionCache.docName !== currentDoc) {
              log('SEL', 'Stale cache dropped: ' + selectionCache.docName + ' (current: ' + currentDoc + ')');
              selectionCache = null;
            }
            if (cur && cur.handles.length > 0) {
              log('SEL', 'Snapshot: ' + cur.docName + ' (' + cur.handles.length + ')');
              return cur;
            }
            if (selectionCache && selectionCache.entities && selectionCache.entities.length > 0) {
              log('SEL', 'Using cached: ' + selectionCache.docName + ' (' + selectionCache.entities.length + ', fromCache)');
              return { docName: selectionCache.docName, handles: selectionCache.handles || [], entities: selectionCache.entities, fromCache: true };
            }
            return cur;
          }

// 2026-08-07: llm 消息处理（串行执行；取消/错误统一收口，finally 清 currentAbort）
async function processLlmMessage(entry, msg, lcfg) {
  if (entry && entry.status === 'cancelled') { log('LLM', '跳过已取消消息 ' + (entry.id || '')); return; }
  const llmScope = (entry && entry.scope) || '';   // 2026-09-22: 该消息的作用域（发出时所在项目）
  // 2026-08-12 C1/M1: 标记 processing——豁免 10 分钟过期回收, 长任务不误杀
  if (entry) { entry.status = 'processing'; entry.processingAt = new Date().toISOString(); saveInbox(); }
  if (!lcfg.apiKey) {
    pushReply('⚠️ 未配置 AI：请编辑 config.json 的 llm 段（provider/apiKey/model），或用 install.ps1 第 11 步配置。', entry.id);
    return;
  }
  const selSnapshot = await loadSelectionSnapshot();   // 移到 apiKey 检查后（无 key 不白跑插件查询）
  // 2026-08-07: listMethods 预拉缓存（AI filter 秒回，替代静态速查表）
  try {
    const mt = require('./cad-tools.js');
    if (!mt.isMethodsCacheFresh()) {
      const lm = await require('./cad-tools.js').cadCall('listMethods', {});
      if (lm && lm.result && lm.result.methods) mt.setMethodsCache(lm.result.methods);
      log('PLAN', 'Methods cache refreshed (' + ((lm && lm.result && lm.result.methods) || []).length + ')');
    }
  } catch (_) { log('LLM', '刷新方法清单缓存失败(可能用旧清单)'); }
  // 2026-08-07: 规模感知 → 规划注入（大规模任务强制先出计划，替代"复杂才商量"的失效规则）
  let planNote = '';
  try {
    const selCount = selSnapshot && selSnapshot.handles ? selSnapshot.handles.length : 0;
    const textLow = String(msg).toLowerCase();
    const bulkHints = ['csv', '坐标', '批量', '全部', '所有', '大量', '高程点', '加点', '很多', '每个', '逐'];
    const isBulk = selCount >= 20 || bulkHints.some(k => textLow.includes(k));
    if (isBulk) {
      planNote = '\n\n⚠️ 本任务疑似大规模（选中 ' + selCount + ' 个对象/涉及大量数据）。执行前先输出 1-2 行计划：处理方式（批量方法/数组参数/CSV 文件通道）+ 预计轮数。禁止逐个调用（撞轮次上限）。数据量大（>500）优先文件通道（如 addSurfacePointsFromFile 读 CSV 一次性加点）。';
      log('PLAN', 'Bulk task, plan injected (' + selCount + ' sel)');
    }
  } catch (_) { log('LLM', '规模感知规划判定失败'); }
  const abortCtrl = new AbortController();
  currentAbort = abortCtrl;
  try {
    const onProgress = (p) => {
    // 2026-10-21: 结构化工具事件走独立分支（不改动原有 text 进度语义）
    if (p && p.kind === 'tool') { pushToolEvent(p); return; }
      if (p && p.text) {
        progressCache = { text: String(p.text).slice(0, 80), time: Date.now() };
        try { sseBroadcast('progress', { text: progressCache.text }); } catch (_) {
          /* best-effort: SSE client may be gone */
        }
        try { sseBroadcastReplyEvent('progress', { text: progressCache.text }); } catch (_) {
          /* best-effort: SSE client may be gone (see 2026-09-14 panel progress) */
        }
        log('PROG', progressCache.text);
      }
    };
    const histNow = getHistory(llmScope);   // 2026-09-22: 按作用域取历史
    const r = await handleMessage(lcfg, histNow, msg, selSnapshot, onProgress, abortCtrl.signal, planNote, (m) => log('LLM', m));   // 2026-09-15: 代理侧诊断落 relay.log
    // 2026-09-14: 任务结束 → 清进度（面板状态栏立即回落到"在线"，不等 10s 轮询）
    progressCache = null;
    try { sseBroadcastReplyEvent('progress', { text: '' }); } catch (_) {
      /* best-effort: clearing the progress line on a possibly-gone SSE client */
    }
    // 2026-10-21 P2.1: 捕获成功路径（只记摘要/参数骨架，不记结果体）
    try {
      // 2026-11-02: 记录里存一个稳定的图纸身份，回放判同图优先用它（文件名会被模板名/另存骗，句柄会被正常删除打穿）
      let __docIdForRecord = '';
      try {
        const __info0 = await workflowReplay.tcpCall('getDrawingInfo', {}, { port: BRIDGE_PORT, timeoutMs: 8000 });
        __docIdForRecord = String((__info0 && (__info0.docSessionId || (__info0.result && __info0.result.docSessionId))) || '');
      } catch (e) { /* 拿不到就留空：回放侧退回名字/探针 */ }
      const wf = workflowStore.record({
        ask: msg,
        calls: r.calls,
        turns: r.turns,
        cancelled: !!r.cancelled,
        project: currentProject,
        context: {
          document: (selSnapshot && selSnapshot.docName) || '',
          docId: __docIdForRecord,
          provider: (lcfg && lcfg.provider) || '',
          model: (lcfg && lcfg.model) || '',
        },
      });
      if (wf) log('WORKFLOW', 'recorded ' + wf.taskId + ' (' + wf.steps.length + ' steps, score ' + wf.reusability.score + ')');
    } catch (e) { log('WORKFLOW', 'record failed: ' + e.message); }
    if (consumeNewTask()) { backupHistoryBeforeClear(llmScope, histNow); histNow.length = 0; }   // 2026-11-13: 清空前备份（边界判错可回滚）
    histNow.push({ role: 'user', content: msg });
    if (r.reply) histNow.push({ role: 'assistant', content: r.reply, toolSummary: r.toolSummary || '' });   // 2026-11-13: 工具调用摘要随历史留存
    const histKeep = getLimits().historyKeep;
    if (histNow.length > histKeep) histNow.splice(1, histNow.length - histKeep);
    saveHistory(llmScope);   // 2026-09-22: 落盘（重启可续）
    if (r.reply && r.reply.includes('[MISSING]')) {
      try {
        const fsx = require('fs');
        const dir = path.join(__dirname, '..', 'exchange');
        if (!fsx.existsSync(dir)) fsx.mkdirSync(dir, { recursive: true });
        fsx.appendFileSync(path.join(dir, 'missing-report.jsonl'),
          JSON.stringify({ time: TP.nowIso(), msg, reply: r.reply, calls: r.calls }) + '\n');
      } catch (_) { log('MISS', '写入 missing-report 失败'); }
    }
    if (entry.status === 'cancelled' || r.cancelled) { log('LLM', 'Reply dropped (cancelled): ' + entry.id); return; }
    pushReply(r.reply || '⚠️ AI 未返回内容，请重试', entry.id);   // 空回复兜底
  } catch (e) {
    log('LLM', 'Error: ' + e.message);
    // 2026-10-20 审计 D15：点"取消"时 llm-agent 抛的是 "任务已取消"，
    // 而入口那条此时是 processing（旧版 /cancel 只标 pending/claimed），
    // 于是被下面的通用分支当成"AI 处理出错"报给用户。取消不是错误。
    const wasCancelled = entry.status === 'cancelled'
      || /任务已取消/.test(String(e.message || ''))
      || (abortCtrl && abortCtrl.signal && abortCtrl.signal.aborted);
    if (wasCancelled) {
      if (entry.status !== 'cancelled') { entry.status = 'cancelled'; try { saveInbox(); } catch (_) { /* best-effort */ } }
      log('LLM', 'Cancelled by user: ' + entry.id);
      pushReply('⏹ 已取消（用户中止）', entry.id);
      return;
    }
    if (entry.status === 'cancelled') { log('LLM', 'Error reply dropped (cancelled): ' + entry.id); return; }
    // 2026-08-10: 图片/视觉相关错误友好翻译（模型/服务商不支持看图时如实告知 + 给替代方案，不预判不拦截）
    const em = String(e.message || '');
    if (/image_url|vision|multimodal|image/i.test(em)) {
      pushReply('⚠️ 当前模型/服务商不支持看图（API 拒绝了图片输入）。可换支持视觉的模型（如 gpt-4o / qwen-vl / glm-4v），或把图片里的文字内容直接发我。', entry.id);
    } else {
      pushReply('⚠️ AI 处理出错: ' + em, entry.id);
    }
  } finally {
    currentAbort = null;   // 统一清理（原 cancelled 提前 return 泄漏）
    if (entry && entry.status !== 'cancelled') { entry.status = 'done'; saveInbox(); }
  }
}

// 2026-11-10: 桥（插件 :8080）可达性探测 —— /health 要能直接回答「插件连上了没有」。
// 背景：cadSession 只表示 OpenClaw CAD 会话是否建立，发布版（relayMode=llm）恒 false；
// 曾有人拿它当「插件没连上」的判据，把真正的故障（8080 根本没监听）指错了方向。
// 结果缓存 2s，避免健康轮询每次都新建 TCP。
let _bridgeProbe = { at: 0, value: null };
function probeBridge() {
  const now = Date.now();
  if (_bridgeProbe.value && (now - _bridgeProbe.at) < 2000) return Promise.resolve(_bridgeProbe.value);
  return new Promise((resolve) => {
    const sock = require('net').connect(BRIDGE_PORT, '127.0.0.1');
    let buf = '';
    let done = false;
    const fin = (v) => {
      if (done) return;
      done = true;
      try { sock.destroy(); } catch (_) { /* socket already closed */ }
      _bridgeProbe = { at: Date.now(), value: v };
      resolve(v);
    };
    sock.setEncoding('utf8');
    sock.setTimeout(1500);
    sock.on('connect', () => sock.write(JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'getCivil3DHealth', params: {} }) + '\n'));
    sock.on('data', (d) => { buf += d; });
    sock.on('timeout', () => fin({ port: BRIDGE_PORT, reachable: false, error: 'timeout' }));
    sock.on('error', (e) => fin({ port: BRIDGE_PORT, reachable: false, error: e.code || e.message }));
    sock.on('close', () => {
      try {
        const r = JSON.parse(buf);
        const h = (r && r.result) || {};
        fin({ port: BRIDGE_PORT, reachable: true, buildStamp: h.buildStamp || '',
          pluginVersion: h.pluginVersion || '', hostProduct: h.hostProduct || '',
          civilAvailable: h.civilAvailable === true,
          // 2026-11-18 P36: 长操作进度（插件侧 OperationProgress）一并带出来
          operations: Array.isArray(h.operations) ? h.operations : [] });
      } catch (e) { fin({ port: BRIDGE_PORT, reachable: false, error: 'bad-json' }); }
    });
  });
}

// 2026-11-18 P36: 长操作（大导出等）进度缓存。面板轮询 /status，所以这里定期问插件一次，
// 把 operations 透出去，客户端就能看到"跑到第几条"而不是干等。
let pluginOperations = { at: 0, list: [] };
setInterval(() => {
  probeBridge().then((v) => {
    if (v && v.reachable) pluginOperations = { at: Date.now(), list: Array.isArray(v.operations) ? v.operations : [] };
  }).catch(() => { });
}, 3000).unref?.();

const server = http.createServer((req, res) => {
  // 2026-08-07 安全修复: 来源校验——仅本机(127.0.0.1/localhost)或无 Origin 放行
  const reqOrigin = req.headers.origin || '';
  if (reqOrigin && !/^https?:\/\/(127\.0\.0\.1|localhost)(:\d+)?$/i.test(reqOrigin)) {
    res.writeHead(403, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: false, error: 'forbidden origin' }));
    return;
  }
  res.setHeader('Access-Control-Allow-Origin', reqOrigin || '*');


  // ---- GET /llm/options — 服务商+模型预设（面板下拉） ----
  if (req.method === 'GET' && req.url === '/llm/options') {
    const current = (cfg.llm && cfg.llm.provider) ? { provider: cfg.llm.provider, model: cfg.llm.model || '', baseUrl: cfg.llm.baseUrl || '', maxTurns: (cfg.llm.maxTurns === undefined ? 20 : cfg.llm.maxTurns), thinking: (cfg.llm.thinking || 'auto') } : null;
    res.end(JSON.stringify({ presets: LLM_PRESETS, current, locale: (cfg && cfg.locale) || 'auto' }));
    return;
  }

  // ---- GET /locale — 当前面板语言（auto|zh-CN|en-US） ----
  if (req.method === 'GET' && req.url === '/locale') {
    res.end(JSON.stringify({ ok: true, locale: (cfg && cfg.locale) || 'auto' }));
    return;
  }

  // ---- POST /locale — 面板切换界面语言（写 config.json，热生效；面板随后自行重建 UI） ----
  if (req.method === 'POST' && req.url === '/locale') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', () => {
      try {
        const j = body ? JSON.parse(body) : {};
        const loc = String(j.locale || 'auto').trim();
        if (!['auto', 'zh-CN', 'en-US'].includes(loc)) { res.end(JSON.stringify({ ok: false, error: 'locale must be auto|zh-CN|en-US' })); return; }
        cfg.locale = loc;
        try { fs.writeFileSync(path.join(__dirname, '..', 'config.json'), JSON.stringify(mergeConfigForWrite(cfg), null, 2), 'utf8'); } catch (e) { log('CFG', 'config.json 写入失败: ' + e.message); }
        log('CFG', '界面语言已切换: ' + loc);
        res.end(JSON.stringify({ ok: true, locale: loc }));
      } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }

  // ---- POST /llm/models — 动态拉取服务商可用模型（2026-10-15） ----
  if (req.method === 'POST' && req.url === '/llm/models') {
    let mb = '';
    req.on('data', (c) => mb += c);
    req.on('end', async () => {
      try {
        const j = mb ? JSON.parse(mb) : {};
        const prov = String(j.provider || (cfg.llm && cfg.llm.provider) || '').trim();
        const preset = LLM_PRESETS.find((p) => p.id === prov);
        const base = String(j.baseUrl || (preset && preset.baseUrl) || (cfg.llm && cfg.llm.baseUrl) || '').trim();
        const key = String(j.apiKey || (cfg.llm && cfg.llm.apiKey) || '').trim();
        if (!base) { res.end(JSON.stringify({ ok: false, error: '缺 baseUrl（自定义服务商请先填）' })); return; }
        const r = await fetchModels(base.replace(/\/+$/, '') + '/models', key);
        res.end(JSON.stringify(r));
      } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }

  // ---- POST /llm/test — 面板「测试连接」：真发一次最小请求，如实返回错误（2026-11-06） ----
  // 为什么需要：面板里的预设模型是照发布页填的，从来没人跑过 —— 结果 6 个预设里有 3 个选了就 400。
  // 这个端点让用户在保存之前就能发现自己选的模型跑不通，也让我们拿到一手报错原文。
  if (req.method === 'POST' && req.url === '/llm/test') {
    let tb = '';
    req.on('data', c => tb += c);
    req.on('end', async () => {
      try {
        const j = tb ? JSON.parse(tb) : {};
        const base = {
          provider: String(j.provider || (cfg.llm && cfg.llm.provider) || '').trim(),
          baseUrl: String(j.baseUrl || (cfg.llm && cfg.llm.baseUrl) || '').trim(),
          apiKey: String(j.apiKey || (cfg.llm && cfg.llm.apiKey) || '').trim(),
          model: String(j.model || (cfg.llm && cfg.llm.model) || '').trim(),
          thinking: String(j.thinking || (cfg.llm && cfg.llm.thinking) || 'auto').toLowerCase(),
        };
        if (!base.baseUrl) { res.end(JSON.stringify({ ok: false, error: '缺 baseUrl（自定义服务商请先填）', hint: '先选服务商' })); return; }
        if (!base.model) { res.end(JSON.stringify({ ok: false, error: '缺模型名', hint: '先选模型' })); return; }
        const r = await probeModel(base, (m) => log('PROBE', m));
        log('PROBE', base.provider + '/' + base.model + ' → ' + (r.ok ? 'OK ' + r.latencyMs + 'ms' : 'FAIL ' + String(r.error || '').slice(0, 80)));
        res.end(JSON.stringify(r));
      } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message, hint: '面板侧请求异常' })); }
    });
    return;
  }
  // ---- POST /llm/config — 面板保存模型+key（热更新，立即生效） ----
  if (req.method === 'POST' && req.url === '/llm/config') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', () => {
      try {
        const j = JSON.parse(body);
        // 2026-10-15: 清除/重置 AI 配置（用户换服务商 / 不想再用时）
        if (j.clear === true) {
          cfg.llm = { provider: '', baseUrl: '', apiKey: '', model: '', maxTurns: 20, timeoutMs: 120000, thinking: 'auto' };
          try { fs.writeFileSync(path.join(__dirname, '..', 'config.json'), JSON.stringify(mergeConfigForWrite(cfg), null, 2), 'utf8'); } catch (e) { log('CFG', 'config.json 写入失败: ' + e.message); }
          log('CFG', 'LLM 配置已清除');
          res.end(JSON.stringify({ ok: true, cleared: true }));
          return;
        }
        if (!j.provider || !j.model) { res.end(JSON.stringify({ok:false, error:'provider/model 必填'})); return; }
        // 2026-08-10: apiKey 可为空（面板仅改轮数等时）；空且无历史配置才报错，有则保留原 key
        if (!j.apiKey && !(cfg.llm && cfg.llm.apiKey)) { res.end(JSON.stringify({ok:false, error:'请先配置 API Key（首次必填）'})); return; }
        // 自定义服务商需 baseUrl
        if (j.provider === 'custom' && !j.baseUrl) { res.end(JSON.stringify({ok:false, error:'自定义服务商需填 baseUrl'})); return; }
        updateLlmConfig(j);
        res.end(JSON.stringify({ok:true, mode:'llm', model: (cfg.llm.provider + '/' + cfg.llm.model)}));
      } catch(e) { res.end(JSON.stringify({ok:false, error:e.message})); }
    });
    return;
  }
  // ---- POST /project/create — 建立项目文件夹（2026-08-17）：创建项目目录并切换为当前项目 ----
  if (req.method === 'POST' && req.url === '/project/create') {
    let body = '';
    req.on('data', c2 => body += c2);
    req.on('end', () => {
      try {
        const j = body ? JSON.parse(body) : {};
        const raw = (j.project !== undefined ? String(j.project) : '').trim();
        if (!raw) { res.end(JSON.stringify({ ok: false, error: 'project name is empty' })); return; }
        const safe = sanitizeProjectName(raw);
        const dir = path.join(__dirname, '..', 'exchange', 'projects', safe);
        fs.mkdirSync(path.join(dir, 'agent-work'), { recursive: true });
        currentProject = safe;
        cfg.project = safe;
        try { fs.writeFileSync(path.join(__dirname, '..', 'config.json'), JSON.stringify(mergeConfigForWrite(cfg), null, 2), 'utf8'); } catch (_) { log('CFG', '写入 config.json 失败(项目切换可能未生效)'); }
        try {
          const f = selCacheFile();
          selectionCache = fs.existsSync(f) ? JSON.parse(fs.readFileSync(f, 'utf8')) : null;
        } catch (_) { selectionCache = null; }
        log('PROJ', '项目已建立: ' + safe);
        res.end(JSON.stringify({ ok: true, project: safe, dir }));
      } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }
  // ---- GET /projects — 已有项目名列表（2026-08-17）----
  if (req.method === 'GET' && req.url === '/projects') {
    try {
      const root = path.join(__dirname, '..', 'exchange', 'projects');
      const list = [];
      if (fs.existsSync(root)) {
        for (const e of fs.readdirSync(root, { withFileTypes: true })) {
          if (e.isDirectory()) list.push(e.name);
        }
      }
      list.sort((a, b) => a.localeCompare(b, 'zh-CN'));
      res.end(JSON.stringify({ ok: true, projects: list }));
    } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    return;
  }
  // ---- POST /project/clear — 清理项目（2026-08-17）：删整个项目目录，若为当前项目则回全局 ----
  if (req.method === 'POST' && req.url === '/project/clear') {
    let body = '';
    req.on('data', c2 => body += c2);
    req.on('end', () => {
      try {
        const j = body ? JSON.parse(body) : {};
        const name = (j.project !== undefined ? String(j.project) : currentProject).trim();
        if (!name) { res.end(JSON.stringify({ ok: false, error: 'no project to clear' })); return; }
        const dir = path.join(__dirname, '..', 'exchange', 'projects', sanitizeProjectName(name));
        if (fs.existsSync(dir)) fs.rmSync(dir, { recursive: true, force: true });
        // 清理的是当前项目 → 回全局
        if (currentProject && sanitizeProjectName(name) === sanitizeProjectName(currentProject)) {
          currentProject = '';
          cfg.project = '';
          try { fs.writeFileSync(path.join(__dirname, '..', 'config.json'), JSON.stringify(mergeConfigForWrite(cfg), null, 2), 'utf8'); } catch (_) { log('CFG', '写入 config.json 失败(项目清空可能未生效)'); }
          try { selectionCache = fs.existsSync(SEL_CACHE_FILE) ? JSON.parse(fs.readFileSync(SEL_CACHE_FILE, 'utf8')) : null; } catch (_) { selectionCache = null; }
        }
        log('PROJ', '项目已清理: ' + name);
        res.end(JSON.stringify({ ok: true, cleared: name }));
      } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }
  // ---- GET/POST /project — 项目上下文（2026-08-17）----
  if (req.method === 'GET' && req.url === '/project') {
    const dir = currentProject
      ? path.join(__dirname, '..', 'exchange', 'projects', sanitizeProjectName(currentProject))
      : path.join(__dirname, '..', 'exchange', 'agent-work');
    res.end(JSON.stringify({ ok: true, project: currentProject, dir }));
    return;
  }
  if (req.method === 'POST' && req.url === '/project') {
    let body = '';
    req.on('data', c2 => body += c2);
    req.on('end', () => {
      try {
        const j = JSON.parse(body);
        const name = (j.project !== undefined ? String(j.project) : '').trim();
        // 空名 = 回全局模式（不 sanitize 成 'unnamed'）；非空才清洗特殊字符
        currentProject = name ? sanitizeProjectName(name) : '';
        cfg.project = currentProject;
        // 切换项目：重载该项目的 selection-cache（无项目=全局）
        try {
          const f = selCacheFile();
          selectionCache = fs.existsSync(f) ? JSON.parse(fs.readFileSync(f, 'utf8')) : null;
        } catch (_) { selectionCache = null; }
        // 写盘
        try {
          const cf = path.join(__dirname, '..', 'config.json');
          fs.writeFileSync(cf, JSON.stringify(mergeConfigForWrite(cfg), null, 2), 'utf8');
        } catch(e) { log('CFG', 'config.json 写入失败: ' + e.message); }
        log('PROJ', '项目已切换: ' + (currentProject || '(全局)'));
        res.end(JSON.stringify({ ok: true, project: currentProject }));
      } catch(e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }

  // ---- GET /kb/status — 知识库索引状态（过期判定，只 lstat 不抽取） ----
  if (req.method === 'GET' && req.url.split('?')[0] === '/kb/status') {
    try {
      const ks = require('./knowledge-sources.js');
      const force = /[?&]force=1(&|$)/.test(req.url);
      res.end(JSON.stringify(Object.assign({ ok: true }, ks.getStatus({ force }))));
    } catch (e) { res.end(JSON.stringify({ ok: false, error: String((e && e.message) || e) })); }
    return;
  }

  // ---- POST /kb/reindex — 直接重建知识库索引（不经 LLM，不烧 token） ----
  if (req.method === 'POST' && req.url.split('?')[0] === '/kb/reindex') {
    if (kbReindexBusy) { res.end(JSON.stringify({ ok: false, busy: true, startedAt: kbReindexStartedAt })); return; }
    kbReindexBusy = true; kbReindexStartedAt = Date.now();
    const t0 = Date.now();
    Promise.resolve()
      .then(() => ingestUserKnowledge())
      .then((report) => {
        const ks = require('./knowledge-sources.js');
        res.end(JSON.stringify({ ok: true, ms: Date.now() - t0, report, status: ks.getStatus({ force: true }) }));
      })
      .catch((e) => { res.end(JSON.stringify({ ok: false, ms: Date.now() - t0, error: String((e && e.message) || e) })); })
      .finally(() => { kbReindexBusy = false; });
    return;
  }

  // ---- GET /status ----
  if (req.method === 'GET' && req.url === '/status') {
    const pending = inbox.filter(m => m.status === 'pending').length;
    const claimed = inbox.filter(m => m.status === 'claimed').length;
    const processing = inbox.filter(m => m.status === 'processing').length; // 2026-08-12 M1: processing 替代 claimed 显示处理中
    const lastReply = replies.length > 0 ? (replies[replies.length - 1].text || '') : '';
    let state = 'idle';
    if (pending > 0) state = 'queued';
    else if (claimed > 0 || processing > 0) state = 'thinking'; // 2026-08-12 M1
    // 当前模型: llm 模式读 config llm 段；openclaw 模式显示汉克（OpenClaw 驱动）
    const modelLabel = RELAY_MODE === 'llm'
      ? ((cfg.llm && (cfg.llm.model || cfg.llm.provider)) ? (cfg.llm.provider + '/' + cfg.llm.model) : '未配置')
      : '汉克(OpenClaw)';
    const prog = progressCache && (Date.now() - progressCache.time < 20000) ? progressCache.text : '';
    const ops = (Date.now() - pluginOperations.at < 8000) ? pluginOperations.list : [];
    res.end(JSON.stringify({state, pending, claimed, processing, lastReply, cadSessionReady, mode: RELAY_MODE, model: modelLabel, progress: prog, operations: ops}));
    return;
  }

  // ---- GET /health ----
  if (req.method === 'GET' && req.url === '/health') {
    const p = inbox.filter(m => m.status === 'pending').length;
    const c = inbox.filter(m => m.status === 'claimed').length;
    const proc = inbox.filter(m => m.status === 'processing').length; // 2026-08-12 M1
    probeBridge().then((bridge) => {
      res.end(JSON.stringify({ ok:true, gateway:ws!==null,
        // 2026-10-19: 插件/面板要靠这个写对 config.json —— bundle 里有另一份副本，ProjectRoot 可能指错
        root: path.join(__dirname, '..'),
        configPath: path.join(__dirname, '..', 'config.json'),
        gatewayMode: token ? 'openclaw' : 'universal',
        gatewayReason: !token ? 'no_token' : (ws ? 'connected' : 'unreachable'),
        gatewayHint: !token ? '未配置 relayToken：编辑 config.json 填 relayToken，或 setx RELAY_TOKEN <token>' : (ws ? '' : '网关未连接：请确认 OpenClaw Gateway 运行中 (:18789)'),
        cadSession:cadSessionReady,
        // 2026-11-10: cadSession 只对 openclaw 模式有意义。判断「插件连上了没有」看 bridge.reachable。
        cadSessionNote: (RELAY_MODE === 'llm' && !cadSessionReady) ? 'llm 模式不建 CAD 会话，本字段恒为 false 属正常；插件是否可用看 bridge.reachable' : '',
        bridge,
        relayMode: RELAY_MODE,
        inbox:{pending:p, claimed:c, processing:proc, total:inbox.length}, // 2026-08-12 M1 replies:replies.length,
        sse:{generic:sseClients.length, reply:replySseClients.length} }));
    }).catch((e) => {
      res.end(JSON.stringify({ ok:true, gateway:ws!==null, cadSession:cadSessionReady, relayMode: RELAY_MODE,
        bridge:{ port: BRIDGE_PORT, reachable: false, error: String((e && e.message) || e) } }));
    });
    return;
  }

  // ---- GET /chat/scopes — 各作用域记录盘点（全局 + 各项目） ----
  if (req.method === 'GET' && req.url.split('?')[0] === '/chat/scopes') {
    try { res.end(JSON.stringify({ ok: true, current: currentProject ? sanitizeProjectName(currentProject) : '(全局)', scopes: chatListScopes() })); }
    catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    return;
  }

  // ---- GET /chat — 面板聊天记录回读（?scope=global|项目名&date=YYYY-MM-DD&limit=N；默认当前作用域） ----
  if (req.method === 'GET' && req.url.split('?')[0] === '/chat') {
    try {
      const u = new URL(req.url, 'http://localhost');
      const day = u.searchParams.get('date') || '';
      const limit = parseInt(u.searchParams.get('limit') || '0', 10) || 0;
      const qs = u.searchParams.get('scope');
      const scope = qs === null ? (currentProject ? sanitizeProjectName(currentProject) : '') : (qs === 'global' ? '' : sanitizeProjectName(qs));
      const msgs = chatRead(day, limit, scope);
      const fp = chatLogPath(day, scope);
      res.end(JSON.stringify({ ok: true, scope: scope || '(全局)', file: fp, date: path.basename(fp).replace('panel-chat-', '').replace('.jsonl', ''), count: msgs.length, messages: msgs }));
    } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    return;
  }

  // ---- POST /send — 面板发消息（llm 模式走内置代理 / openclaw 模式走 CAD session） ----
  if (req.method === 'POST' && req.url === '/send') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', async () => {
      try {
        const msg = JSON.parse(body).message;
        if (!msg) { res.end(JSON.stringify({ok:false, error:'empty'})); return; }
        const entry = { id: (++msgIdCounter).toString(36), text: msg, time: new Date().toISOString(), status: 'pending', sent: false, scope: currentProject ? sanitizeProjectName(currentProject) : '' };   // 2026-09-22: 记录发出时作用域
        inbox.push(entry);
        saveInbox();
        sseBroadcast('message', entry);
        chatAppend({ role: 'user', text: msg, id: entry.id, channel: 'panel', mode: RELAY_MODE === 'llm' ? 'llm' : 'cad', scope: entry.scope, project: entry.scope || null });   // 2026-09-22 聊天落盘（作用域=发出时项目）

        if (RELAY_MODE === 'llm') {
          // ---- llm 模式：内置代理，串行处理（2026-08-07: 防并发共享 llmHistory/currentAbort/插件并发）----
          log('SEND', 'Queued: ' + entry.id + ' (' + msg.slice(0, 50) + ') [LLM]');
          res.end(JSON.stringify({ok:true, messageId: entry.id, status:'pending', session:'llm'}));
          const lcfg = (cfg && cfg.llm) || {};
          llmChain = llmChain.then(async () => {
            try { await processLlmMessage(entry, msg, lcfg); }
            catch (e) { log('LLM', 'processLlmMessage error: ' + e.message); }
          }).catch(() => {});
          return;
        }

        forwardToCad(msg, entry);
        log('SEND', 'Queued: ' + entry.id + ' (' + msg.slice(0, 50) + ')' + (cadSessionReady ? ' [CAD]' : ' [FALLBACK]'));
        res.end(JSON.stringify({ok:true, messageId: entry.id, status:'pending', session: cadSessionReady ? 'cad' : 'fallback'}));
      } catch(e) { res.end(JSON.stringify({ok:false, error:e.message})); }
    });
    return;
  }

  // ---- 以下接口不变：/inbox, /inbox/done, /inbox/stream, /replies/stream, /reply, /replies, /push ----
  // ---- POST /cancel — 取消当前排队/处理中的任务（2026-08-07 新增）----
  if (req.method === 'POST' && req.url === '/cancel') {
    // 2026-08-07: 真中断正在跑的任务（不再等它跑完丢弃结果）
    if (currentAbort) { try { currentAbort.abort(); } catch (_) {
      /* best-effort: abort() must never break the /cancel handler */
    } currentAbort = null; }
    const cancelled = [];
    for (const m of inbox) {
      if (m.status === 'pending' || m.status === 'claimed' || m.status === 'processing') {
        m.status = 'cancelled';
        m.cancelledAt = new Date().toISOString();
        cancelled.push(m.id);
      }
    }
    if (cancelled.length) saveInbox();
    log('INBOX', 'Cancel requested, cancelled: ' + cancelled.join(','));
    res.end(JSON.stringify({ ok: true, cancelled }));
    return;
  }

  // ---- POST /restart — 掉线重启：优雅退出，由 launcher 3s 后自动拉起（2026-08-10 新增）----
  if (req.method === 'POST' && req.url === '/restart') {
    res.writeHead(200, { 'Content-Type': 'application/json' });
    res.end(JSON.stringify({ ok: true }));
    log('RESTART', 'Restart requested, exiting in 150ms (launcher will respawn)');
    setTimeout(() => process.exit(0), 150);
    return;
  }

  // ---- POST /clear — 清理对话记录（会话历史+消息队列+回复缓存）----
  // ---- POST /clear 选择性清理（2026-08-07: scope=chat|logs|cache|reports|all；长期记忆/知识库/用户文件永不清理）----
  if (req.method === 'POST' && req.url === '/clear') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', () => {
      try {
        let scope = 'chat';
        try { const j = JSON.parse(body); if (j && j.scope) scope = String(j.scope); } catch (e) { log('CLEAR', '/clear body unparsable ("' + String(body).slice(0, 60) + '") -> defaulting to scope=chat'); }
        const result = {};
        const scopeSet = expandClearScopes(scope);
        // 2026-10-27 (P2.6 S2): an unknown scope used to answer ok:true and clear nothing,
        // so the user believed it worked. Reject it loudly and name the allowed scopes.
        if (KNOWN_CLEAR_SCOPES.indexOf(scope) < 0) {
          res.statusCode = 400;
          res.end(JSON.stringify({ ok: false, error: 'unknown clear scope', scope: scope, allowed: KNOWN_CLEAR_SCOPES }));
          return;
        }
        // 2026-10-21: 「工具」页签的事件流也是会话痕迹 —— 清会话 / 全部清理时一起清，
        // 否则用户清完还能在历史里看到上一轮的调用记录（Bro 实机反馈）。
        // 2026-10-23 (Bro): the panel Clear button must drop the relay-side buffer too,
        // otherwise a reconnect replays the events the user just cleared.
        if (scopeSet.has('tools')) {
          toolEvents = [];
          try { sseBroadcast('tool_reset', { scope }); } catch (err) { log('TOOL', 'reset broadcast failed: ' + err.message); }
          try { sseBroadcastReplyEvent('tool_reset', { scope }); } catch (err) { log('TOOL', 'reset reply broadcast failed: ' + err.message); }
          log('TOOL', 'event history cleared (scope=' + scope + ')');
          result.toolEventsCleared = true;
          result.toolEventsClearedVia = scope === 'tools' ? 'direct' : 'alsoClears:' + scope;
        }
        if (scopeSet.has('chat')) {
          inbox.length = 0; replies.length = 0; saveInbox();
          // 2026-09-22: 真删聊天记录（跟着按钮走。scope=all 时连所有项目一起删）
          const isAllScope = scope === 'all';
          const delScope = isAllScope ? '*' : (currentProject ? sanitizeProjectName(currentProject) : '');
          if (isAllScope) llmHistories.clear(); else llmHistories.delete(delScope);
          // 2026-11-14: 清内存还不够 —— getHistory 会从 histFile() 读回整份历史（实测 /clear 后上下文仍 129%）。
          // 所以这里连落盘文件一起处置：先备份成 history-before-clear.json，再删掉，保证「清了就是清了」。
          try {
            const scopes = isAllScope ? [...llmHistories.keys(), currentProject ? sanitizeProjectName(currentProject) : ""] : [delScope];
            for (const sc of scopes) {
              const hf = histFile(sc || "");
              if (fs.existsSync(hf)) {
                try { fs.copyFileSync(hf, path.join(path.dirname(hf), "history-before-clear.json")); } catch (_) { /* 备份失败不阻塞清理 */ }
                fs.unlinkSync(hf);
                result["historyFileCleared:" + (sc || "global")] = true;
              }
            }
          } catch (e) { log("CLEAR", "history file clear failed: " + e.message); }
          result['chatRecordsDeleted'] = chatClear(delScope);
          result.chat = true;
        }
        if (scopeSet.has('logs')) {
          for (const f of ['relay.log', 'relay-launcher.log', 'relay-crash.log']) {
            const p = path.join(__dirname, f);
            try { if (fs.existsSync(p)) { fs.writeFileSync(p, ''); result['logs:' + f] = true; } } catch (e) { result['logs:' + f] = 'error'; }
          }
        }
        if (scopeSet.has('cache')) {
          selectionCache = null;
          for (const f of [path.join(__dirname, '..', 'exchange', '_out', '_sel.json'), path.join(__dirname, '..', 'exchange', 'selection-cache.json')]) {
            try { if (fs.existsSync(f)) { fs.writeFileSync(f, ''); result['cache:' + path.basename(f)] = true; } } catch (e) { result['cache:' + path.basename(f)] = 'error: ' + e.message; log('CLEAR', 'cache clear failed: ' + f + ' (' + e.message + ')'); }
          }
        }
        if (scopeSet.has('reports')) {
          const p = path.join(__dirname, '..', 'exchange', 'missing-report.jsonl');
          try { if (fs.existsSync(p)) { fs.writeFileSync(p, ''); result.reports = true; } } catch (e) { result.reports = 'error: ' + e.message; log('CLEAR', 'reports clear failed: ' + e.message); }
        }
        // 2026-08-11: 任务计划清理 —— 仅 /clear all（全部清理=彻底清）联动；chat 不清（保护跨图任务续接）
        if (scopeSet.has('plan')) {
          clearActivePlan(currentProject);
          result.plan = true;
        }
        // 长期记忆/知识库/export/import 永不清理（用户数据）
        log('INBOX', 'Clear scope=' + scope + ' ' + JSON.stringify(result));
        res.end(JSON.stringify({ ok: true, scope, result }));
      } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }

  // ---- POST /plan/clear — 清空任务计划（面板「清空任务」按钮；2026-08-11 新增）----
  // 与 /cancel（停执行、保留计划可续接）和 /clear chat（清聊天、保留计划）语义区分：
  // 本端点=用户主动放弃任务（清 activePlan），不影响聊天记录/消息队列
  if (req.method === 'POST' && req.url === '/plan/clear') {
    try {
      const had = (typeof hasActivePlan === 'function' && hasActivePlan()) || false;
      clearActivePlan(currentProject);
      log('PLAN', 'Cleared (had=' + had + ')');
      res.end(JSON.stringify({ ok: true, cleared: had }));
    } catch (e) {
      res.end(JSON.stringify({ ok: false, error: e.message }));
    }
    return;
  }

  if (req.method === 'GET' && req.url === '/inbox') {
    const pending = inbox.filter(m => m.status === 'pending');
    res.end(JSON.stringify({messages: pending.map(m => ({ id: m.id, text: m.text, time: m.time })) }));
    return;
  }

  if (req.method === 'POST' && req.url === '/inbox/done') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', () => {
      try {
        const j = JSON.parse(body);
        const msg = inbox.find(m => m.id === j.messageId);
        if (!msg) { res.end(JSON.stringify({ok:false, error:'not found'})); return; }
        msg.status = 'done';
        saveInbox();
        if (j.reply) pushReply(j.reply, j.messageId);
        res.end(JSON.stringify({ok:true}));
      } catch(e) { res.end(JSON.stringify({ok:false, error:e.message})); }
    });
    return;
  }

  if (req.method === 'GET' && req.url === '/inbox/stream') {
    res.writeHead(200, {
      'Content-Type': 'text/event-stream',
      'Cache-Control': 'no-cache',
      'Connection': 'keep-alive',
      'Access-Control-Allow-Origin': reqOrigin || '*',
    });
    res.write('event: connected\ndata: {}\n\n');
    sseClients.push(res);
    const heartbeat = setInterval(() => { try { res.write(': heartbeat\n\n'); } catch(e) { clearInterval(heartbeat); }}, 30000);
    req.on('close', () => {
      clearInterval(heartbeat);
      sseClients = sseClients.filter(c => c !== res);
    });
    return;
  }

  if (req.method === 'GET' && req.url === '/replies/stream') {
    res.writeHead(200, {
      'Content-Type': 'text/event-stream',
      'Cache-Control': 'no-cache',
      'Connection': 'keep-alive',
      'Access-Control-Allow-Origin': '*',
    });
    res.write('event: connected\ndata: { "status": "ok" }\n\n');
    if (replies.length > 0) {
      for (const r of replies) {
        res.write('event: reply\ndata: ' + JSON.stringify({text: r.text, time: r.time || new Date().toISOString()}) + '\n\n');
      }
    }
    // 2026-09-14: 回放当前进度（面板重连/重开面板后立刻同步，不用等下一次 progress）
    if (progressCache) {
      try { res.write('event: progress\ndata: ' + JSON.stringify({ text: progressCache.text, time: new Date().toISOString() }) + '\n\n'); } catch (_) {
        /* best-effort: replay to a client that may already be gone */
      }
    }
    // 2026-10-21: 回放最近 50 条工具事件（面板晚开/重连也能看到刚才发生了什么）
    for (const ev of toolEvents.slice(-50)) {
      try { res.write('event: tool\ndata: ' + JSON.stringify(ev) + '\n\n'); } catch (e) {
        /* best-effort: replay to a client that may already be gone */
      }
    }
    replySseClients.push(res);
    const heartbeat = setInterval(() => { try { res.write(': heartbeat\n\n'); } catch(e) { clearInterval(heartbeat); }}, 30000);
    req.on('close', () => {
      clearInterval(heartbeat);
      replySseClients = replySseClients.filter(c => c !== res);
    });
    return;
  }

  if (req.method === 'POST' && req.url === '/reply') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', () => {
      try {
        const j = JSON.parse(body);
        const text = j.message || j.reply || '';
        if (text) pushReply(text, j.messageId);
        else if (j.messageId) {
          const m = inbox.find(x => x.id === j.messageId);
          if (m) { m.status = 'done'; saveInbox(); }
        }
        res.end(JSON.stringify({ok:true}));
      } catch(e) { res.end(JSON.stringify({ok:false, error:e.message})); }
    });
    return;
  }

  // ---- POST /tcp — HTTP→TCP 桥（AI 用 HTTP 调 C3D 插件，避免协议坑） ----
  if (req.method === 'POST' && req.url === '/tcp') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', () => {
      try {
        const reqBody = JSON.parse(body);
        const net = require('net');
        const c = new net.Socket();
        let buf = '';
        let settled = false;
        const timer = setTimeout(() => {
          if (!settled) { settled = true; c.destroy();
            res.end(JSON.stringify({jsonrpc:'2.0', id:reqBody.id, error:{code:-32000, message:'TCP timeout (30s)'}})); }
        }, 30000);
        c.on('error', (e) => {
          if (!settled) { settled = true; clearTimeout(timer);
            res.end(JSON.stringify({jsonrpc:'2.0', id:reqBody.id, error:{code:-32001, message:'TCP error: ' + e.message}})); }
        });
        c.on('data', d => {
          buf += d.toString();
          try {
            const parsed = JSON.parse(buf);
            if (!settled) { settled = true; clearTimeout(timer); c.destroy(); res.end(JSON.stringify(parsed)); }
          } catch(_) {
            /* by design: TCP frame not complete yet, keep buffering */
          }
        });
        c.on('close', () => {
          if (!settled) { settled = true; clearTimeout(timer);
            res.end(JSON.stringify({jsonrpc:'2.0', id:reqBody.id, error:{code:-32002, message:'TCP closed, partial: ' + buf.slice(0,200)}})); }
        });
        c.connect(BRIDGE_PORT, '127.0.0.1', () => {
          c.write(JSON.stringify(reqBody) + '\n');
        });
      } catch(e) {
        res.end(JSON.stringify({jsonrpc:'2.0', error:{code:-32700, message:'parse error: ' + e.message}}));
      }
    });
    return;
  }

  if (req.method === 'GET' && req.url === '/replies') {
    res.end(JSON.stringify({replies: replies.splice(0, replies.length)}));
    return;
  }

  if (req.method === 'POST' && req.url === '/push') {
    let body = '';
    req.on('data', c => body += c);
    req.on('end', () => {
      try {
        const msg = JSON.parse(body).message;
        if (msg) pushReply(msg);
        res.end(JSON.stringify({ok:true}));
      } catch(e) { res.end(JSON.stringify({ok:false, error:e.message})); }
    });
    return;
  }

  // ---- GET /workflows — 任务记录列表（P2.1） ----
  if (req.method === 'GET' && req.url.startsWith('/workflows')) {
    const u = new URL(req.url, 'http://localhost');
    const id = u.pathname.replace(/^\/workflows\/?/, '');
    if (!id) {
      const limit = Math.min(200, parseInt(u.searchParams.get('limit') || '50', 10) || 50);
      res.end(JSON.stringify({ ok: true, items: workflowStore.list(currentProject, limit) }));
      return;
    }
    const rec = workflowStore.get(currentProject, id);
    if (!rec) { res.statusCode = 404; res.end(JSON.stringify({ ok: false, error: 'not found' })); return; }
    // 2026-10-22 P2.4: 每一步配一句人话说明（中英双份）——面板不再自己拼文案。
    for (const s of rec.steps || []) {
      try { const d = workflowDescribe.describeStep(s); s.describe = { zh: d.zh, en: d.en }; } catch (e) { s.describe = { zh: s.method || '', en: s.method || '' }; }
    }
    res.end(JSON.stringify({ ok: true, record: rec }));
    return;
  }

  // ---- POST /workflows/purge — 清掉记录（移到 _trash，可恢复；不带 ids = 清空当前作用域）----
  if (req.method === 'POST' && req.url === '/workflows/purge') {
    let body = '';
    req.on('data', (c) => body += c);
    req.on('end', () => {
      try {
        const j = body ? JSON.parse(body) : {};
        const out = workflowStore.purge(currentProject, Array.isArray(j.ids) ? j.ids : []);
        log('WORKFLOW', 'purge ' + out.moved + ' record(s) -> ' + out.trash);
        res.end(JSON.stringify(Object.assign({ ok: true }, out)));
      } catch (e) {
        res.statusCode = 500;
        res.end(JSON.stringify({ ok: false, error: e.message }));
      }
    });
    return;
  }

  // ---- GET /trust —— P2.5 信任总览（按当前项目；只读）----
  if (req.method === 'GET' && req.url.split('?')[0] === '/trust') {
    try {
      const u = new URL(req.url, 'http://127.0.0.1');
      const cadSess = req.headers['x-cad-session'] || u.searchParams.get('cadSessionId') || '';
      const taskId = u.searchParams.get('taskId') || '';
      if (taskId) {
        // 2026-11-02: 面板只需要『这一条记录所属模块的信任』，不用自己猜模块 id。
        const rec = workflowStore.get(currentProject, taskId);
        if (!rec) { res.statusCode = 404; res.end(JSON.stringify({ ok: false, error: 'record not found', taskId })); return; }
        const module = rec.module || (trustModel.moduleIdOf(rec.steps || []) || {}).id || '';
        const trust = module ? trustLedger.get(currentProject, module) : 0;
        res.end(JSON.stringify({
          ok: true, project: currentProject || '(全局)', taskId, module,
          moduleLabel: rec.moduleLabel || '', trust, confirmMode: trustModel.confirmMode(trust),
          waived: module ? trustLedger.isWaived(currentProject, module, cadSess) : false,
          assertions: rec.assertions || { passed: 0, failed: 0 },
          trace: module ? trustLedger.trace(currentProject, module) : [],
        }));
        return;
      }
      const rows = trustLedger.overview(currentProject, cadSess);
      res.end(JSON.stringify({ ok: true, project: currentProject || '(全局)', modules: rows }));
    } catch (e) { res.statusCode = 500; res.end(JSON.stringify({ ok: false, error: e.message })); }
    return;
  }

  // ---- GET /trust/trace?module=..&project=.. —— 某个模块的变动痕迹（只读）----
  if (req.method === 'GET' && req.url.split('?')[0] === '/trust/trace') {
    try {
      const u = new URL(req.url, 'http://127.0.0.1');
      const project = u.searchParams.get('project') || currentProject || '';
      const module = u.searchParams.get('module') || '';
      if (!module) { res.statusCode = 400; res.end(JSON.stringify({ ok: false, error: 'module required' })); return; }
      res.end(JSON.stringify({ ok: true, project: project || '(全局)', module, trust: trustLedger.get(project, module), trace: trustLedger.trace(project, module) }));
    } catch (e) { res.statusCode = 500; res.end(JSON.stringify({ ok: false, error: e.message })); }
    return;
  }

  // ---- POST /trust/waiver —— 勾选「本 CAD 会话不再询问」（仅 trust=5 生效）----
  if (req.method === 'POST' && req.url === '/trust/waiver') {
    let body = '';
    req.on('data', (c) => body += c);
    req.on('end', () => {
      try {
        const j = body ? JSON.parse(body) : {};
        const project = j.project || currentProject || '';
        const module = String(j.module || '');
        const cadSession = String(j.cadSessionId || req.headers['x-cad-session'] || '');
        if (!module) { res.statusCode = 400; res.end(JSON.stringify({ ok: false, error: 'module required' })); return; }
        const trust = trustLedger.get(project, module);
        if (trust < 5) { res.end(JSON.stringify({ ok: false, error: 'trust below 5', trust })); return; }
        trustLedger.setWaiver(project, module, cadSession);
        res.end(JSON.stringify({ ok: true, module, waived: trustLedger.isWaived(project, module, cadSession) }));
      } catch (e) { res.statusCode = 500; res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }

  // ---- POST /trust/clear —— 手动清零某模块的信任（INV4：也留痕）----
  if (req.method === 'POST' && req.url === '/trust/clear') {
    let body = '';
    req.on('data', (c) => body += c);
    req.on('end', () => {
      try {
        const j = body ? JSON.parse(body) : {};
        const project = j.project || currentProject || '';
        const module = String(j.module || '');
        if (!module) { res.statusCode = 400; res.end(JSON.stringify({ ok: false, error: 'module required' })); return; }
        trustLedger.clear(project, module);
        trustLedger.clearWaiver(project, module);
        res.end(JSON.stringify({ ok: true, module, trust: trustLedger.get(project, module) }));
      } catch (e) { res.statusCode = 500; res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }

  // ---- POST /workflows/<id>/replay/step — P2.3 assisted 回放：执行下一个已确认的步骤 ----
  if (req.method === 'POST' && req.url.startsWith('/workflows/') && req.url.endsWith('/replay/step')) {
    let body = '';
    req.on('data', (c) => body += c);
    req.on('end', async () => {
      try {
        const id = req.url.replace(/^\/workflows\//, '').replace(/\/replay\/step$/, '');
        const j = body ? JSON.parse(body) : {};
        const s = assistedSessions.get(String(j.token || ''));
        if (!s || s.taskId !== id) { res.statusCode = 404; res.end(JSON.stringify({ ok: false, error: 'replay session not found or expired' })); return; }
        const expect = workflowAssisted.nextStep(s);
        if (j.i !== undefined && expect && Number(j.i) !== expect.i) {
          res.statusCode = 409;
          res.end(JSON.stringify({ ok: false, error: 'out of order: next step is ' + expect.i }));
          return;
        }
        // 2026-11-04（真机抓到）: 两个批准请求同时到达时，nextStep() 会返回同一个 i，
        // 顺序检查双双通过 → 同一步执行两次（第 6 步 createCircle 跑了两遍，多画一个圆）。
        // 守卫按会话加在途标记，第二个请求直接 409，不执行。
        if (s.stepInFlight) {
          res.statusCode = 409;
          res.end(JSON.stringify({ ok: false, error: 'step already in flight', progress: { cursor: s.cursor, total: s.order.length } }));
          return;
        }
        s.stepInFlight = true;
        let out;
        try {
          out = await workflowAssisted.runStep(s, (m, p) => workflowReplay.tcpCall(m, p, { port: BRIDGE_PORT, timeoutMs: 60000 }), { approve: !!j.approve });
        } finally {
          s.stepInFlight = false;
        }
        if (out.status !== 'awaiting-confirm') {
          log('WORKFLOW', 'assisted step ' + (out.i || (out.step && out.step.i) || j.i) + ' ' + (out.method || (out.step && out.step.method) || '') + ' -> ' + out.status + (out.errCode ? ' ' + out.errCode : '') + (out.drift ? ' (drift)' : ''));
        }
        const done = s.done || !!s.aborted;
        // 2026-11-04: 中止时也要说清「图上已经动了什么」，否则用户只看到一句失败。
        const executedWrites = (s.results || []).filter((r) => r.status === 'ok' && (r.tier === 'B' || r.tier === 'C')).length;
        if (done) updateTrustAfterReplay(currentProject, id, s);
        if (done) assistedSessions.delete(s.token);
        res.end(JSON.stringify({
          ok: out.status !== 'error',
          status: out.status,
          step: out.step || null,
          result: out,
          progress: { cursor: s.cursor, total: s.order.length },
          aborted: s.aborted || null,
          executedWrites,
          done,
          // 2026-10-22 P2.4: the user-visible verification report (created / modified / deleted / checks).
          summary: done ? workflowAssisted.summarize(s) : null,
        }));
      } catch (e) {
        res.statusCode = 500;
        res.end(JSON.stringify({ ok: false, error: e.message }));
      }
    });
    return;
  }

  // ---- POST /workflows/<id>/bind — P2.4 槽位绑定预检（不执行任何东西）----
  if (req.method === 'POST' && req.url.startsWith('/workflows/') && req.url.endsWith('/bind')) {
    let body = '';
    req.on('data', (c) => body += c);
    req.on('end', () => {
      try {
        const id = req.url.replace(/^\/workflows\//, '').replace(/\/bind$/, '');
        const j = body ? JSON.parse(body) : {};
        const rec = workflowStore.get(currentProject, id);
        if (!rec) { res.statusCode = 404; res.end(JSON.stringify({ ok: false, error: 'not found' })); return; }
        const slots = Array.isArray(rec.slots) ? rec.slots : [];
        if (!slots.length) {
          res.end(JSON.stringify({ ok: true, slots: [], unbound: [], invalid: [], steps: [], note: 'this record has no parameter slots' }));
          return;
        }
        const applied = workflowSlots.applyBindings(rec.steps || [], slots, j.values || {});
        const preview = applied.steps
          .filter((s) => slots.some((sl) => sl.usages.some((u) => u.step === s.i)))
          .map((s) => ({ i: s.i, method: s.method, params: s.params }));
        log('WORKFLOW', 'bind preview ' + id + ': slots=' + slots.length + ' unbound=' + applied.unbound.length + ' invalid=' + applied.invalid.length);
        res.end(JSON.stringify({
          ok: applied.unbound.length === 0 && applied.invalid.length === 0,
          slots, unbound: applied.unbound, invalid: applied.invalid,
          values: applied.values, steps: preview,
        }));
      } catch (e) {
        res.statusCode = 500;
        res.end(JSON.stringify({ ok: false, error: e.message }));
      }
    });
    return;
  }

  // ---- POST /workflows/<id>/replay — 回放（P2.2 dry-run 只读；P2.3 assisted 逐步确认）----
  if (req.method === 'POST' && req.url.startsWith('/workflows/') && req.url.endsWith('/replay')) {
    let body = '';
    req.on('data', (c) => body += c);
    req.on('end', async () => {
      try {
        const id = req.url.replace(/^\/workflows\//, '').replace(/\/replay$/, '');
        const j = body ? JSON.parse(body) : {};
        const mode = String(j.mode || 'dry-run');
        const rec = workflowStore.get(currentProject, id);
        if (!rec) { res.statusCode = 404; res.end(JSON.stringify({ ok: false, error: 'not found' })); return; }
        if (mode === 'assisted') {
          // P2.3: 开一个逐步确认的会话。plan 里每一步都带 tier（A 只读 / B 可逆写 / C 破坏性）。
          let currentDoc = '';
          let info = null;
          try {
            info = await workflowReplay.tcpCall('getDrawingInfo', {}, { port: BRIDGE_PORT, timeoutMs: 15000 });
            if (info && info.ok && info.result) currentDoc = String(info.result.fileName || '');
          } catch (e) { /* no drawing: sameDocument stays false-ish */ }
          const recDoc = String((rec.context && rec.context.document) || '');
          // 2026-11-02: 同图判定只认三件事，顺序固定 ——
          //   ① 稳定文档身份（docSessionId：同一个 Document 对象不变）
          //   ② 文件名（旧记录没有 docId 时的退路）
          //   ③ 句柄探针（跨 CAD 会话兜底；判据放宽到「至少 1 个还能解析」）
          const recDocId = String((rec.context && rec.context.docId) || '');
          const curDocId = String((info && (info.docSessionId || (info.result && info.result.docSessionId))) || '');
          const recordHasIdentity = !!(recDocId || recDoc);
          let sameDocument = !!(recDocId && curDocId && recDocId === curDocId);
          let docMatchReason = sameDocument ? ('doc-session(' + recDocId + ')') : 'doc-session-mismatch';
          // 2026-11-04（真机抓到）: 老判据把空名字也算匹配（recDoc 为空即视为同名）。脚本生成的记录
          // context.document 和 docId 都是空串，于是「和当前图同名」永远成立，任何图纸都放行。
          // 名字只有**两边都真的有**才算证据。
          if (!sameDocument && recDoc && currentDoc && recDoc === currentDoc) {
            sameDocument = true;
            docMatchReason = 'name';
          }
          // 2026-11-04: 完全没有身份（docId 和文件名都没有）就不猜 —— 直接拒绝回放。
          // 调用方可以显式传 allowBlind:true（测试/迁移脚本），reason 会如实写明是盲放行。
          if (!sameDocument && !recordHasIdentity) {
            if (j.allowBlind !== true) {
              res.statusCode = 400;
              res.end(JSON.stringify({
                ok: false,
                error: 'record-has-no-identity',
                errorText: 'this record never stored which drawing it was recorded in, so it cannot be proven to belong to the open drawing',
              }));
              return;
            }
            sameDocument = true;
            docMatchReason = 'no-identity(blind-allowed)';
          }
          // 2026-10-27: a drawing name is a weak identity. An unsaved drawing reports the template
          // name, and a Save-As renames the file while the database is the same one -- both used to
          // block every step that reads a pre-existing handle. Handles are database-local, so probe
          // them instead of trusting the file name.
          if (!sameDocument) {
            const probe = [];
            for (const rs of (rec.steps || [])) {
              const out = new Set(rs.handlesOut || []);
              for (const [k, v] of Object.entries(rs.params || {})) {
                if (!/^(handle|handles|handleOut)$/i.test(k)) continue;
                const list = Array.isArray(v) ? v : [v];
                for (const h of list) if (typeof h === 'string' && h && !out.has(h) && !probe.includes(h)) probe.push(h);
              }
              if (probe.length >= 5) break;
            }
            let resolved = 0;
            for (const h of probe.slice(0, 5)) {
              try {
                const r = await workflowReplay.tcpCall('getEntityInfo', { handle: h }, { port: BRIDGE_PORT, timeoutMs: 8000 });
                if (r && r.ok) resolved++;
              } catch (e) { /* a missing handle is exactly what we want to detect */ }
            }
            // Require at least two resolving handles: one lucky coincidence should not be enough
            // to call two different drawings "the same" (handle ids can repeat across files).
            // 2026-11-02: 探针只是兜底，判据从「必须全部可解析」放宽到「至少 1 个」。
            // 原因：用户删掉图元后旧句柄必然消失，同一张图会被判成另一张（实测 2/3、0/2 → 全 blocked）。
            // 证据强度如实写进 reason：全部命中 / 部分命中(partial)。
            if (probe.length >= 1 && resolved >= 1) {
              sameDocument = true;
              docMatchReason = (resolved === probe.slice(0, 5).length)
                ? 'handle-probe(' + resolved + '/' + probe.length + ')'
                : 'handle-probe-partial(' + resolved + '/' + probe.length + ')';
            } else if (probe.length) {
              docMatchReason = 'handle-probe-failed(' + resolved + '/' + probe.length + ')';
            } else {
              docMatchReason = 'no-external-handles';
            }
          }
          // 2026-11-04（Bro 拍板：预检前置）：图层是开跑前唯一能 100% 判定的环境前提。
          // 取不到图层表就跳过检查 —— 不拿「不知道」当「不合格」。
          let layers = null;
          try {
            const lr = await workflowReplay.tcpCall('getLayers', {}, { port: BRIDGE_PORT, timeoutMs: 5000 });
            const arr = lr && lr.ok && lr.result && lr.result.layers;
            if (Array.isArray(arr)) {
              const names = new Set(arr.map((x) => String((x && x.name) || x)).filter(Boolean));
              layers = { known: true, names };
            }
          } catch (e) { /* host did not answer: skip the preflight instead of blocking on ignorance */ }
          const s = workflowAssisted.createSession(rec, { sameDocument, trust: Number(j.trust || 0), project: currentProject, bindings: j.bindings || null, layers });
          if (s.bindingReport && (s.bindingReport.unbound.length || s.bindingReport.invalid.length)) {
            res.statusCode = 400;
            res.end(JSON.stringify({ ok: false, error: 'slot binding incomplete', unbound: s.bindingReport.unbound, invalid: s.bindingReport.invalid }));
            return;
          }
          // 2026-10-22 P2.4: 把每一步的人话说明附在计划上（面板直接显示，不再自己拼文案）
          for (const st of s.plan.steps) {
            const rs = (rec.steps || []).find((x) => x.i === st.i);
            try {
              const d = workflowDescribe.describeStep(rs || { method: st.method, params: st.params });
              st.desc = { zh: d.zh, en: d.en };
            } catch (e) { st.desc = { zh: st.method || '', en: st.method || '' }; }
          }
          // 2026-11-04: 被 blocked 的计划不留活会话 —— 面板会拒绝启动，但留下 token 别的客户端仍能批准。
          const started = s.plan.blocked.length === 0;
          if (started) {
            assistedSessions.set(s.token, s);
            log('WORKFLOW', 'assisted session ' + s.token.slice(0, 8) + ' for ' + id + ' (' + s.plan.steps.length + ' steps, doc match=' + sameDocument + ' via ' + docMatchReason + ', blocked=' + s.plan.blocked.length + ', slots=' + ((rec.slots || []).length) + ')');
          } else {
            log('WORKFLOW', 'replay refused before start: ' + s.plan.blocked.map((b) => b.code + '@' + b.i).join(', ') + ' (doc match=' + sameDocument + ' via ' + docMatchReason + ', steps=' + s.plan.steps.length + ')');
          }
          res.end(JSON.stringify({ ok: true, mode: 'assisted', token: started ? s.token : '', plan: s.plan, slots: rec.slots || [], bound: s.slotValues, documentMismatch: sameDocument ? null : { recorded: recDoc, current: currentDoc }, progress: { cursor: 0, total: s.order.length } }));
          return;
        }
        if (mode !== 'dry-run') {
          res.statusCode = 501;
          res.end(JSON.stringify({ ok: false, error: 'mode not supported: ' + mode + ' (use dry-run or assisted)' }));
          return;
        }
        log('WORKFLOW', 'replay dry-run ' + id);
        const out = await workflowReplay.dryRun(rec, { port: BRIDGE_PORT, timeoutMs: 30000 });
        log('WORKFLOW', 'replay done: ok=' + out.ok + ' match=' + out.matched + ' mismatch=' + out.mismatched + ' error=' + out.errors + ' skipped=' + out.skipped);
        res.end(JSON.stringify(Object.assign({ ok: true }, out)));
      } catch (e) {
        res.statusCode = 500;
        res.end(JSON.stringify({ ok: false, error: e.message }));
      }
    });
    return;
  }

  // ---- POST /workflows/<id>/export — 导出 JSON / Markdown ----
  if (req.method === 'POST' && req.url.startsWith('/workflows/') && req.url.endsWith('/export')) {
    let body = '';
    req.on('data', (c) => body += c);
    req.on('end', () => {
      try {
        const id = req.url.replace(/^\/workflows\//, '').replace(/\/export$/, '');
        const j = body ? JSON.parse(body) : {};
        const out = workflowStore.exportOne(currentProject, id, { format: j.format || 'both', path: j.path || '' });
        log('WORKFLOW', 'export ' + id + ' -> ' + (out.written || []).join(', '));
        res.end(JSON.stringify(out));
      } catch (e) { res.end(JSON.stringify({ ok: false, error: e.message })); }
    });
    return;
  }

  res.end('relay');
});

server.listen(port, '127.0.0.1', () => {
  writeRelayRuntime(port);   // 2026-11-05: 让面板/向导能看出「实际在哪个端口跑」
  log('UP', 'Relay :' + port + (token ? ' [CAD-session mode]' : ' [Universal mode]'));
  // 2026-08-12 C1: llm 模式重启后重新消费积压的 pending 消息（崩溃不丢）
  if (RELAY_MODE === 'llm') {
    const lcfg = (cfg && cfg.llm) || {};
    const pendingMsgs = inbox.filter(m => m.status === 'pending').map(m => ({ entry: m, text: m.text }));
    if (pendingMsgs.length) {
      log('INBOX', '恢复 ' + pendingMsgs.length + ' 条积压消息 [LLM]');
      for (const pm of pendingMsgs) {
        llmChain = llmChain.then(async () => {
          try { await processLlmMessage(pm.entry, pm.text, lcfg); }
          catch (e) { log('LLM', '恢复处理 error: ' + e.message); }
        }).catch(() => {});
      }
    }
  }
  log('UP', `CAD session: ${CAD_SESSION_KEY}`);
  log('UP', 'SSE: /replies/stream | Send: POST /send | Inbox: GET /inbox');
  if (!token) {
    if (RELAY_MODE === 'llm') {
      log('??', '内置 LLM 模式：面板 AI 由 relay 直接调用（面板内填 API Key 即可用）');
    } else {
      log('??', 'OpenClaw 未配置（config.json 的 relayToken 为空）。面板消息将排队落盘，网关恢复后自动补发。');
      log('??', '对接 OpenClaw: 编辑 config.json 填 relayToken + relaySessionKey，或 setx RELAY_TOKEN <token>');
    }
  }
});




// 2026-08-17: 项目上下文——用户显式声明的项目名（config.json 顶层 project；空=全局模式）
let currentProject = (cfg && typeof cfg.project === 'string' && cfg.project.trim()) ? cfg.project.trim() : '';
// 2026-11-14: 与 workflow-store / file-tools 共用同一套命名（project-scope.js），避免同名项目两个目录
function getProjectDir(sub) {
  if (!currentProject) return path.join(__dirname, '..', 'exchange', sub || 'agent-work');
  return path.join(__dirname, '..', 'exchange', 'projects', sanitizeProjectName(currentProject), sub || 'agent-work');
}
// selection-cache 路径按项目切换（跨项目不串）
function selCacheFile() {
  const f = currentProject ? path.join(getProjectDir(''), 'selection-cache.json') : SEL_CACHE_FILE;
  try { fs.mkdirSync(path.dirname(f), { recursive: true }); } catch (e) { log('SEL', 'mkdir for selection cache failed: ' + e.message); }
  return f;
}
function saveSelectionCache() {
  try { fs.writeFileSync(selCacheFile(), JSON.stringify(selectionCache), 'utf8'); } catch (_) { log('SEL', '写入选择集缓存失败'); }
}
