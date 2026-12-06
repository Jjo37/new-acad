'use strict';
// workflow-store.js -- P2.1: capture a finished task as a reviewable artifact.
//
// Design: docs/design/2026-10-21-p2-workflow-capture.md
// Scope of this file (P2.1 only): record / list / get / export (json + md) / prune.
// Replay (P2.2+) intentionally lives elsewhere so capture can ship and be tested first.
//
// Hard rules taken from the design:
//   1. fingerprints and counts only -- never the result payload (a single getEntitiesByLayer
//      can return ~900KB; 200 records would blow up the disk)
//   2. only the drawing NAME is stored, never the full path (paths carry the user name)
//   3. records are project-scoped: exchange/projects/<project>/workflows/<YYYY-MM>/<id>.json
//   4. nothing here is uploaded, indexed for RAG, or packaged

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');

// 2026-10-28 (P2.6 S3): 任务成功/失败只有一个判定入口。
const { judgeOutcome } = require('./judgement.js');
// 2026-10-28 (P2.6 S7): 时间只有一种存法 —— UTC 存、UTC 派生标识，本地只用于显示。
const TP = require('./time-policy.js');
// 2026-11-02 (P2.5): 模块身份与断言计数都来自 trust-model，避免这里再算一套。
const { moduleIdOf, assertionsFromSteps } = require('./trust-model.js');

const ROOT = process.env.WORKFLOW_STORE_ROOT || path.join(__dirname, '..');   // test hook: point the store at a temp dir
const KEEP_PER_SCOPE = 200;

// 2026-11-14: 命名规则统一到 project-scope.js —— 原先这里 slice(0,64) 且替换 '.'，
// 把 100 字符的项目名切成 "...TO LOLO"，工作流记录因此落到与 agent-work 不同的幽灵目录。
const { sanitizeProjectName } = require('./project-scope');
function sanitizeProject(name) {
  const s = String(name || '').trim();
  if (!s) return '';
  return sanitizeProjectName(s) === 'unnamed' ? '' : sanitizeProjectName(s);
}

function scopeDir(project) {
  const p = sanitizeProject(project);
  return p
    ? path.join(ROOT, 'exchange', 'projects', p, 'workflows')
    : path.join(ROOT, 'exchange', 'workflows');
}


function newId(now) {
  const d = now || new Date();
  // 2026-10-28 (S7): 时间戳用 UTC 算 —— 本地时间拼 id 会让同一时刻在不同时区的机器上得到不同身份，
  // 而 id 同时是文件名，跨时区之后"哪条是新的"和 prune 的顺序都会跟着漂。
  return 'wf-' + TP.idStamp(d) + '-' + crypto.randomBytes(2).toString('hex');
}

const { extractSlots } = require('./workflow-slots');

const READONLY = /^(get|list|measure|calculate|analyze|profile(Get|Check)|qc(Check)|read|summarize|trace|assert)/;

// 2026-10-21: 结果指纹 —— 捕获时算一次，回放时再算一次，比"结果是否漂移"。
// 大结果只取头尾 + 长度（确定性、便宜），用于漂移检测足够；不用于内容校验。
// 2026-12-05: 验证证据 —— 结果里回传了"能对答案"的字段才算真验过（纯函数，进测试）。
//   为什么不用方法名前缀：名字带 check 也可能只是查一下；名字不带 check 也可能把
//   expected/deviation/verdict 全给了（量算类方法就是这样）。
const EVIDENCE_KEY = /^(expected|expectedValue|deviation|deviationPct|verdict|assertions|passedChecks|failedChecks|checksPassed|checksFailed)$/i;
function hasEvidenceFields(node, depth) {
  if (!node || typeof node !== 'object' || (depth || 0) > 2) return false;
  if (Array.isArray(node)) return node.slice(0, 5).some((n) => hasEvidenceFields(n, (depth || 0) + 1));
  for (const [k, v] of Object.entries(node)) {
    if (EVIDENCE_KEY.test(k)) return true;
    if (v && typeof v === 'object' && hasEvidenceFields(v, (depth || 0) + 1)) return true;
  }
  return false;
}

function fingerprint(v) {
  let s;
  try { s = typeof v === 'string' ? v : JSON.stringify(v); } catch (e) { return ''; }
  if (!s) return '';
  const buf = Buffer.from(s, 'utf8');
  if (buf.length <= 65536) return crypto.createHash('sha256').update(buf).digest('hex').slice(0, 16);
  const h = crypto.createHash('sha256');
  h.update(buf.subarray(0, 32768));
  h.update(buf.subarray(buf.length - 8192));
  h.update(String(buf.length));
  return h.digest('hex').slice(0, 16);
}

// 2026-10-22: 成功判据类方法名（verifyAssemblyGeometry / qcCheck / check* …）。
// 原来只认 assertChecks —— 一次真机装配任务里 3 次 verifyAssemblyGeometry 全被标成 act，
// 记录反而报“no verification step”，评分被凭空压低。
const VERIFY = /^(verify|check|validate|inspect|assert|qcCheck|audit)/;

// 2026-10-22: agent 侧本地工具（不经过插件/MCP），它们不是可重放的工件步骤。
// 原来一律被当成 cadCall 步骤记进 calls[]：
//   ① 回放时按插件方法去调 → -32601，任何查过知识库的任务都必然“回放失败”；
//   ② 问答轮（listMethods×2 + readKnowledge）凑够 3 步 → 被当成工作流存下来；
//   ③ 拉高步骤数、污染评分。
const LOCAL_TOOLS = new Set([
  'readKnowledge', 'searchKnowledge', 'ingestKnowledge',
  'readMemory', 'writeMemory', 'revertMemory',
  'readFile', 'writeFile', 'listDir', 'deleteFile', 'queryFile',
  'readImage', 'traceImage',
  'createPlan', 'updatePlan', 'getPlan',
]);

function isLocalTool(method) {
  return LOCAL_TOOLS.has(String(method || ''));
}

// 2026-10-22 P2.3: 结果里产出的句柄（供回放重映射）。只认句柄形态的短十六进制串，最多 64 个。
function collectHandles(result) {
  const out = [];
  const push = (v) => {
    if (typeof v === 'string' && /^[0-9A-Fa-f]{1,8}$/.test(v) && out.length < 64 && !out.includes(v)) out.push(v);
  };
  // 2026-10-22: key match is deliberately broad -- `createdHandles` (offsetEntity / breakEntity)
  // was missed by the first version, so the next step's handle could never be remapped and the
  // replay dead-ended on "needs-remap". Any key containing "handle" counts (except *Error notes).
  const walk = (node, depth) => {
    if (!node || depth > 3) return;
    if (Array.isArray(node)) { for (const v of node) walk(v, depth + 1); return; }
    if (typeof node !== 'object') return;
    for (const [k, v] of Object.entries(node)) {
      if (/handle/i.test(k) && !/error/i.test(k)) {
        if (Array.isArray(v)) v.forEach(push); else push(v);
      } else if (/^(created|entities|items|subassemblies|results|objects)$/i.test(k)) {
        walk(v, depth + 1);
      }
    }
  };
  walk(result, 0);
  return out;
}

function roleOf(method) {
  if (VERIFY.test(String(method || ''))) return 'verify';
  if (READONLY.test(String(method || ''))) return 'probe';
  return 'act';
}

// calls[] entries come from llm-agent: { method, params, blocked?, ok?, errCode?, errMsg?, ms?, bytes? }
function toSteps(calls) {
  const steps = [];
  let i = 0;
  for (const c of calls || []) {
    if (!c || !c.method) continue;
    if (c.blocked) { i++; steps.push({ i, method: c.method, blocked: true, role: 'probe' }); continue; }
    // collapse job polling into the step that started it
    if (/^getJob(Status|Result)$/.test(c.method) && steps.length) {
      const owner = steps[steps.length - 1];
      owner.polling = (owner.polling || 0) + 1;
      continue;
    }
    i++;
    steps.push({
      i,
      method: c.method,
      params: c.params && typeof c.params === 'object' ? compactParams(c.params) : {},
      channel: isLocalTool(c.method) ? 'local'
        : (String(c.method).startsWith('mcpCall:') ? 'mcp' : 'tcp'),
      ms: typeof c.ms === 'number' ? c.ms : null,
      bytes: typeof c.bytes === 'number' ? c.bytes : null,
      ok: c.ok !== false,
      errCode: c.errCode || '',
      // 2026-11-14: 记录错误原文（≤300 字）。原来只有 errCode，事后复盘看不出“到底哪个参数错了”，只能重跑。
      errMsg: c.ok === false ? String(c.errMsg || '').slice(0, 300) : '',
      fp: c.fp || '',            // 结果指纹（回放时对比）
      handlesOut: Array.isArray(c.handlesOut) ? c.handlesOut.slice(0, 8) : [],   // P2.3: 本步产出的句柄
      // 2026-12-05: 验证证据标记（relay 侧按结果字段判定，见 llm-agent.hasEvidenceFields）。
      //   只认"结果回传了可对答案的字段"，不靠方法名猜。
      evidence: !!c.evidenceOut,
      role: roleOf(c.method),
    });
  }
  return steps;
}

// keep params readable but bounded (arrays of handles/points can be enormous)
function compactParams(params) {
  const out = {};
  let budget = 40;
  for (const [k, v] of Object.entries(params)) {
    if (budget-- <= 0) { out['…'] = 'truncated'; break; }
    if (Array.isArray(v)) {
      out[k] = v.length > 5 ? { _array: v.length, sample: v.slice(0, 3) } : v;
    } else if (v && typeof v === 'object') {
      const keys = Object.keys(v);
      out[k] = keys.length > 8 ? { _object: keys.length, keys: keys.slice(0, 8) } : v;
    } else {
      out[k] = v;
    }
  }
  return out;
}

// 2026-12-05（Bro 拍板）: 评分拆成两个数，一个数字只回答一个问题。
//   结果   = outcome.ok（judgement.js 判定，本函数不重复判）
//   可复用性 = 这条记录换张图/换组参数还能不能重放 —— 与"这次做得好不好"无关。
//
// 旧实现（0.35/0.25/0.2/0.2 加权）有三个问题，都是真机数据算出来的：
//   ① 失败步只进 blockers 文案、一分不扣 → 失败任务真机拿到过 0.95（比成功任务还高）；
//   ② "无 handle 依赖"才给分 → 连续作业（拿 handle 接着改）被系统性打低分；
//   ③ verify 只认方法名前缀 → 名字不带 verify 但回传了 expected/deviation 的验证拿不到分。
//
// 新规则（权重按"重放有没有用"排，不按"跑得多不多"排）：
//   · 任务没成 → 0（失败的配方回放必然重演失败）
//   · 验证证据（verify 角色跑通，或结果里带 expected/deviation/verdict）: 0.4
//   · 有动作步骤（纯只读检查最多 0.7）: 0.3
//   · 句柄可重放（无外部句柄，或全部由本任务前面步骤产出）: 0.3
function handleParamsOf(step) {
  const p = step && step.params;
  if (!p || typeof p !== 'object') return [];
  const out = [];
  for (const k of ['handle', 'handles']) {
    if (!(k in p)) continue;
    const v = p[k];
    if (Array.isArray(v)) out.push(...v);
    else out.push(v);
  }
  return out.map((x) => String(x)).filter((x) => x && x !== 'undefined' && x !== 'null');
}

function scoreRecord(allSteps, verdict) {
  const steps = (allSteps || []).filter((s) => s.channel !== 'local');   // 本地工具不参与复用评分
  const acts = steps.filter((s) => s.role === 'act');
  const blockers = [];
  const succeeded = !!(verdict && verdict.ok);

  if (!succeeded) {
    blockers.push('task did not succeed');
    return {
      score: 0,
      blockers,
      parts: { succeeded: false, verified: false, acted: acts.length > 0, remappable: false },
    };
  }

  // 验证证据：verify 角色且这一步本身没失败（名字不足以证明真的验了，所以还接受结果里的自证字段）
  const verified = steps.some((s) => s.ok !== false && (s.role === 'verify' || s.evidence));
  const acted = acts.length > 0;

  // 句柄可重放：引用的每个 handle 都必须由本记录前面的步骤产出（回放才有得重映射）
  const produced = new Set();
  let remappable = true;
  let externalHandles = 0;
  for (const s of steps) {
    for (const h of handleParamsOf(s)) {
      if (!produced.has(h)) { remappable = false; externalHandles++; }
    }
    for (const h of (s.handlesOut || [])) produced.add(String(h));
  }

  let score = 0;
  if (verified) score += 0.4; else blockers.push('no verification step');
  if (acted) score += 0.3; else blockers.push('no action step');
  if (remappable) score += 0.3;
  else blockers.push(externalHandles + ' step(s) depend on handles this task did not produce');

  return {
    score: Math.round(Math.min(1, score) * 100) / 100,
    blockers,
    parts: { succeeded: true, verified, acted, remappable },
  };
}

function record({ ask, calls, turns, cancelled, project, context }) {
  // test hook（与 WORKFLOW_STORE_ROOT 同类）：固定时钟，用来验证"同一时刻在不同时区落盘一致"
  const now = process.env.WORKFLOW_STORE_NOW ? new Date(process.env.WORKFLOW_STORE_NOW) : new Date();
  const steps = toSteps(calls);
  // 2026-10-22: 判断“是不是工作流”只看可重放步骤。本地工具（readKnowledge 等）凑出的 3 步不是工作流。
  const replayable = steps.filter((s) => s.channel !== 'local');
  const acts = replayable.filter((s) => s.role === 'act');
  // 2026-10-22 (Bro: “工作流这边已经不更新了”): the old rule was replayable < 3 -> drop, which threw
  // away perfectly normal small tasks (listMethods + setEntitiesColor = 2 calls). Pure probe Q&A
  // stays out, but 2+ steps containing a real action are a workflow.
  if (replayable.length < 3 && !(acts.length >= 1 && replayable.length >= 2)) return null;
  // 2026-10-21: 纯只读任务也记 —— 它是最安全、最值得回放的一类（出图前检查、量算报告）。
  // 只是 kind 标清、评分里体现"没有动作步骤"，不会和写路径混在一起。

  // 2026-10-28 (P2.6 S3): 判定收口到 server/judgement.js —— 这里不再自己算"算不算成功"，
  // 只把结论如实落盘。规则（act 才算失败 / 末步失败算失败 / 取消算失败 / local 不参与）都在那边，
  // 每条都带真实误判案例，也有独立测试和变异测试。
  const verdict = judgeOutcome(replayable, { cancelled });
  // 2026-11-02 (P2.5): 模块 = 方法名序列（忽略参数）；断言 = verify 角色步骤的成败计数。
  const mod = moduleIdOf(replayable);
  const assertions = assertionsFromSteps(replayable);
  const totalMs = steps.reduce((a, s) => a + (s.ms || 0), 0);
  const reusability = scoreRecord(steps, verdict);

  const rec = {
    schema: 'workflow/1',
    taskId: newId(now),
    createdAt: TP.nowIso(now),
    project: sanitizeProject(project) || null,
    ask: String(ask || '').slice(0, 500),
    context: {
      document: (context && context.document) || '',       // name only, never the path
      docId: (context && context.docId) || '',   // 2026-11-02: 稳定图纸身份（回放判同图用）
      entityCount: (context && context.entityCount) || null,
      pluginVersion: (context && context.pluginVersion) || '',
      provider: (context && context.provider) || '',
      model: (context && context.model) || '',
    },
    kind: acts.length ? 'write' : 'read-only',
    outcome: {
      ok: verdict.ok,
      turns: turns || 0,
      calls: replayable.length,
      // 判定与统计分开：判成功不代表没出错，探针失败次数照实记
      failed: verdict.failed,
      failedActs: verdict.failedActs,
      failedProbes: verdict.failedProbes,
      ms: totalMs,
      cancelled: !!cancelled,
      localCalls: steps.length - replayable.length,
      reasons: verdict.reasons,
    },
    steps,
    // 2026-10-22 P2.4: 参数槽位（换图重跑要填的就是这些）。句柄永不入槽（那是对象绑定）。
    // 2026-11-02 (P2.5): 信任账本的键与断言计数（派生值，不影响 ok/failed 的判定）
    module: (mod && mod.id) || null,
    moduleLabel: (mod && mod.label) || '',
    assertions,
    slots: extractSlots(replayable),
    // 2026-12-05: 原样落盘（score/blockers/parts）——parts 让"为什么是这个分"可复查，
    //   不用反推公式；面板/导出只展示 score。
    reusability,
  };

  // 2026-10-28 (S7): 月份目录同样从 UTC 算（原来用本地月份，跨月/跨时区会与 createdAt 不一致）
  const dir = path.join(scopeDir(project), TP.monthBucket(now));
  try {
    fs.mkdirSync(dir, { recursive: true });
    fs.writeFileSync(path.join(dir, rec.taskId + '.json'), JSON.stringify(rec, null, 2) + '\n', 'utf8');
    prune(project);
    return rec;
  } catch (e) {
    console.error('[WORKFLOW] write failed:', e.message);
    return null;
  }
}

function listFiles(project) {
  const base = scopeDir(project);
  const out = [];
  const walk = (d) => {
    let entries;
    try { entries = fs.readdirSync(d, { withFileTypes: true }); } catch (e) { return; }
    for (const e of entries) {
      const p = path.join(d, e.name);
      if (e.isDirectory()) { if (e.name === '_trash') continue;   // 清掉的记录不再算进列表
        walk(p); continue; }
      if (e.name.endsWith('.json')) out.push(p);
    }
  };
  walk(base);
  // 2026-10-23: never sort by the file name -- the id and the YYYY-MM folder are built from
  // LOCAL time, so a user who changes timezone (travel, or a laptop set to another region)
  // would see new records sink to the bottom and prune() could delete the newest one first.
  const createdMs = new Map();
  for (const p of out) {
    let ms = 0;
    try { ms = TP.toMillis(JSON.parse(fs.readFileSync(p, "utf8")).createdAt); } catch (e) { ms = 0; }
    if (!ms) { try { ms = fs.statSync(p).mtimeMs; } catch (e) { ms = 0; } }
    createdMs.set(p, ms);
  }
  return out.sort((a, b) => (createdMs.get(b) - createdMs.get(a)) || (a < b ? 1 : -1));   // newest first
}

function list(project, limit) {
  const files = listFiles(project).slice(0, limit || 50);
  return files.map((f) => {
    try {
      const r = JSON.parse(fs.readFileSync(f, 'utf8'));
      // 2026-10-22 P2.4: 老记录没有 slots 字段 —— 现场算，不要求用户重新跑一遍才看到槽位。
      // 2026-10-22: 面板要在列表里看见“这条任务注入了多少字符”（Bro 报「工作流界面看不到」）。
      // 口径：注入给模型的字符数（= 每个 step 的 bytes 之和，即 formatResult 之后的文本长度），
      // 不是插件原始结果体积 —— 后者会大 10~25 倍（listMethods 实测 41307 vs 1666）。
      const steps = r.steps || [];
      let chars = 0;
      let charsPeak = 0;
      for (const s of steps) {
        if (typeof s.bytes !== 'number') continue;
        chars += s.bytes;
        if (s.bytes > charsPeak) charsPeak = s.bytes;
      }
      return {
        taskId: r.taskId, createdAt: r.createdAt, ask: r.ask,
        // steps = replayable steps (a record may also carry agent-local tools)
        steps: (r.outcome && typeof r.outcome.calls === 'number') ? r.outcome.calls : steps.length,
        slots: (Array.isArray(r.slots) ? r.slots : extractSlots(steps.filter((s) => s.channel !== 'local'))).length,
        ok: r.outcome && r.outcome.ok,
        ms: r.outcome && r.outcome.ms, score: r.reusability && r.reusability.score,
        chars, charsPeak,
      };
    } catch (e) { return null; }
  }).filter(Boolean);
}

function get(project, taskId) {
  const files = listFiles(project);
  const hit = files.find((f) => path.basename(f) === taskId + '.json');
  if (!hit) return null;
  try {
    const r = JSON.parse(fs.readFileSync(hit, 'utf8'));
    // backfill: records written before P2.4 carry no slots; compute them on read (never written back,
    // so the file stays exactly as recorded).
    if (!Array.isArray(r.slots)) r.slots = extractSlots((r.steps || []).filter((s) => s.channel !== 'local' && s.ok !== false));
    return r;
  } catch (e) { return null; }
}

// 2026-10-21: 用户要能把记录清掉。**不真删** —— 移到 _trash/（可恢复），
// 因为"清掉了"和"删没了"是两件事，记录里虽然只有骨架，但仍是用户的工作痕迹。
function purge(project, ids) {
  const want = Array.isArray(ids) && ids.length ? new Set(ids) : null;
  const base = scopeDir(project);
  const trash = path.join(base, '_trash');
  const moved = [];
  for (const file of listFiles(project)) {
    const taskId = path.basename(file, '.json');
    if (want && !want.has(taskId)) continue;
    try {
      fs.mkdirSync(trash, { recursive: true });
      const dest = path.join(trash, path.basename(file));
      fs.renameSync(file, dest);
      moved.push(taskId);
    } catch (e) {
      console.error('[WORKFLOW] purge failed for ' + taskId + ': ' + e.message);
    }
  }
  return { moved: moved.length, ids: moved, trash };
}

function prune(project) {
  const files = listFiles(project);
  for (const f of files.slice(KEEP_PER_SCOPE)) {
    try { fs.unlinkSync(f); } catch (e) { /* best-effort: a stuck file must not block recording */ }
  }
}

// ---------- export ----------
function toMarkdown(r) {
  const L = [];
  L.push('# 工作流：' + (r.ask || '(未命名)'));
  L.push('');
  L.push('- 任务号：`' + r.taskId + '`');
  L.push('- 时间：' + r.createdAt);
  L.push('- 项目：' + (r.project || '（全局）'));
  L.push('- 图纸：' + (r.context.document || '（未记录）'));
  L.push('- 结果：' + (r.outcome.ok ? '成功' : '未成功') + ' · ' + r.outcome.calls + ' 步 · ' + Math.round(r.outcome.ms / 1000) + 's' + (r.outcome.failed ? ' · 失败 ' + r.outcome.failed : ''));
  L.push('- 可复用性：' + r.reusability.score + (r.reusability.blockers.length ? '（' + r.reusability.blockers.join('；') + '）' : ''));
  L.push('');
  L.push('## 步骤');
  L.push('');
  L.push('| # | 方法 | 作用 | 耗时 | 结果 |');
  L.push('|--:|---|---|--:|---|');
  const roleZh = { probe: '探查', act: '操作', verify: '验证' };
  for (const s of r.steps) {
    if (s.blocked) { L.push('| ' + s.i + ' | `' + s.method + '` | 被拦截 | — | ✗ |'); continue; }
    if (s.collapsed) continue;
    const poll = s.polling ? '（含 ' + s.polling + ' 次轮询）' : '';
    L.push('| ' + s.i + ' | `' + s.method + '`' + poll + ' | ' + (roleZh[s.role] || s.role) + ' | ' + (s.ms != null ? s.ms + 'ms' : '—') + ' | ' + (s.ok ? '✓' : '✗ ' + (s.errCode || '')) + ' |');
  }
  L.push('');
  L.push('## 参数骨架');
  L.push('');
  for (const s of r.steps) {
    if (s.blocked || !s.params || !Object.keys(s.params).length) continue;
    L.push('**' + s.i + '. ' + s.method + '**');
    L.push('```json');
    L.push(JSON.stringify(s.params, null, 2));
    L.push('```');
  }
  L.push('');
  L.push('> 本文件由 new-acad 生成，仅含调用摘要与参数骨架（不含结果数据）。');
  return L.join('\n') + '\n';
}

function exportOne(project, taskId, opts) {
  const r = get(project, taskId);
  if (!r) return { ok: false, error: 'not found' };
  const format = (opts && opts.format) || 'both';
  const outPath = (opts && opts.path) || '';
  const base = outPath || path.join(require('os').homedir(), 'Desktop', 'new-acad-workflow-' + taskId);
  const written = [];
  try {
    if (format === 'json' || format === 'both') {
      const p = base.endsWith('.json') ? base : base + '.json';
      fs.writeFileSync(p, JSON.stringify(r, null, 2) + '\n', 'utf8');
      written.push(p);
    }
    if (format === 'md' || format === 'both') {
      const p = base.endsWith('.md') ? base : (format === 'md' && base.endsWith('.json') ? base.replace(/\.json$/, '.md') : base + '.md');
      fs.writeFileSync(p, toMarkdown(r), 'utf8');
      written.push(p);
    }
  } catch (e) {
    return { ok: false, error: e.message, written };
  }
  return { ok: true, written, format };
}

module.exports = { record, list, get, exportOne, prune, purge, toMarkdown, roleOf, compactParams, sanitizeProject, scopeDir, fingerprint, hasEvidenceFields, READONLY, isLocalTool, collectHandles };
