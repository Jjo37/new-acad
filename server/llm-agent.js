// llm-agent.js — relay 内置 LLM 代理（形态 3）
// 2026-08-06 S1 新增。纯新增模块，不依赖 relay 现有代码。
// 2026-08-07 变强方案 Phase1-3: 记忆分层+准入原则 / 知识库+工作流模板 / 元认知护栏+模型分流
// 功能: 面板消息 → LLM API（OpenAI 兼容, tools=cadCall）→ 循环执行工具调用 → 最终回复
// 安全: AI 唯一工具 = cadCall（cad-tools.js），物理上没有文件/exec 能力

'use strict';

const fs = require('fs');
const path = require('path');
const { fingerprint, collectHandles, hasEvidenceFields } = require('./workflow-store');   // 2026-10-21 P2: 结果指纹，回放时对比；2026-10-22 P2.3: 产出句柄（重映射用）
const { FailTracker } = require('./block-policy');   // 2026-11-14: 失败封锁策略（参数错不封锁；同参同错/同码多次才封）
const projectMemory = require('./project-memory');
const recipeIndex = require('./recipe-index');   // 2026-11-18 v1.18: findRecipes（内置配方 + 本项目录制记录）   // 2026-11-14 v1.17: 项目级记忆（L0 铁规注入 / L1 事实 / L2 坑表召回）

const { CAD_CALL_TOOL, cadCall, formatResult, mcpCall, MCP_CALL_TOOL, MCPCALL_ALLOW } = require('./cad-tools.js');
const { runCalc, CALC_TOOL } = require('./calc-sandbox');   // 2026-11-14 F1: 本地批量计算沙箱（873/1312 次单发三角的解法）
const { compactMessages } = require('./compact.js'); // 2026-08-14: 上下文压缩（超限主动摘要，防膨胀超时）
const { readFile, writeFile, deleteFile, listDir, readImage, traceImage, queryFile, mkdir, copyFile, moveFile, convertPoints, FILE_TOOLS, getFileTools, getAgentWorkDir, getProjectDir, getLimits } = require('./file-tools.js');
const { ocrFile } = require('./ocr.js');   // 2026-10-14: 扫描件 OCR（Windows WinRT，零打包）
const { localizeToolSchema, resolveLocale } = require('./i18n-en.js');
const { renderContracts } = require('./method-contracts.js');   // 2026-11-06: 高频方法参数契约（注入 system prompt）
const MP = require('./model-params.js');   // 2026-11-06: 采样参数 / 端点 / 思考深度 能力层
const RESP = require('./responses-adapter.js');   // 2026-11-06: Responses API ⇄ Chat Completions 形状适配
const { stripUnsupportedParams, isSamplingParamRejection, isResponsesRequired, dropSamplingParams, endpointFor, buildThinkingParams, matchThinking } = MP;   // 2026-10-14 i18n-B: locale=en 时给 LLM 的工具 schema 出英文描述

// ---------- 长期记忆（2026-08-07 新增） ----------
// 分层: 核心记忆（每轮注入 ≤4KB）+ 知识库（按需 readKnowledge）
// 准入原则: 只存 规则/习惯/方法；具体任务数据、图纸内容禁止入记忆
const MEMORY_DIR = path.join(__dirname, 'memory');
const MEMORY_FILE = path.join(MEMORY_DIR, 'agent-memory.md');
const MEMORY_BAK_FILE = path.join(MEMORY_DIR, 'agent-memory.bak');   // 2026-10-13 M2: 写前备份，可回滚
const KNOWLEDGE_FILE = path.join(MEMORY_DIR, 'knowledge.md');
const MEMORY_MAX = 8000;        // 记忆文件最大**字符**（2026-10-19 起超限拒写，不再静默截断）
const MEMORY_INJECT_MAX = 4000; // 每轮注入上限（防撑上下文）
const KNOWLEDGE_MAX = 16000;    // 知识库最大字节

// ---------- 工具结果外溢（2026-10-13 P0）----------
// 单个工具结果过大时不再静默截断：完整内容落盘，上下文只放「句柄 + 预览」。
// 丢的是上下文占用，不是内容——AI 需要细节时可 readFile 分页 / queryFile 聚合回取。
function spillIfLarge(toolName, text) {
  const L = getLimits();
  try {
    if (typeof text !== 'string' || text.length <= L.spillBytes) return text;
    const dir = path.join(getAgentWorkDir(), '_spill');
    fs.mkdirSync(dir, { recursive: true });
    const safe = String(toolName || 'tool').replace(/[^\w.-]/g, '_');
    const file = path.join(dir, safe + '-' + Date.now() + '.txt');
    fs.writeFileSync(file, text, 'utf8');
    return JSON.stringify({
      spilled: true,
      path: file,
      chars: text.length,
      note: '结果过大（' + text.length + ' 字符），已完整写入该文件。上下文只保留预览；需要细节请对 path 用 readFile 分页（offset/limit）或用 queryFile 聚合。',
      preview: text.slice(0, L.spillPreview)
    });
  } catch (e) {
    // 外溢失败 → 退化为截断（绝不因外溢本身导致工具失败）
    return typeof text === 'string' && text.length > L.spillBytes
      ? text.slice(0, L.spillBytes) + '…（内容过长且外溢失败，已截断）'
      : text;
  }
}

// 2026-10-13 P1: 上下文触顶前“抢救”——把 messages 里最大的 tool 结果外溢成句柄（不丢内容），再重估体积
function spillLargestToolMsg(messages, logFn) {
  let bestIdx = -1, bestLen = 0;
  for (let i = 0; i < messages.length; i++) {
    const m = messages[i];
    if (m && m.role === 'tool' && typeof m.content === 'string' && m.content.length > bestLen && m.content.indexOf('"spilled":true') < 0) {
      bestIdx = i; bestLen = m.content.length;
    }
  }
  if (bestIdx < 0 || bestLen <= getLimits().spillBytes) return false;
  const spilled = spillIfLarge('ctx', messages[bestIdx].content);
  if (spilled === messages[bestIdx].content) return false;
  messages[bestIdx].content = spilled;
  try { if (logFn) logFn('[CTX-SPILL] 外溢最大 tool 结果 idx=' + bestIdx + '（' + bestLen + ' 字符 → 句柄）'); } catch (_) { /* best-effort log */ }
  return true;
}

function loadMemory() {
  try {
    if (!fs.existsSync(MEMORY_FILE)) return '';
    return fs.readFileSync(MEMORY_FILE, 'utf8');
  } catch (_) { return ''; }
}

// 2026-10-13 M1: 记忆索引（## 标题行，≤300 字）——注入 system 让 AI 知道“有什么记忆”，全文按需 readMemory
function loadMemoryIndex() {
  try {
    const m = loadMemory();
    if (!m) return '';
    const heads = m.split('\n').filter(l => /^#{1,3}\s+/.test(l)).map(l => l.trim()).join(' | ');
    return (heads || '（记忆为空）').slice(0, 300);
  } catch (_) { return ''; }
}

function saveMemory(content) {
  try {
    fs.mkdirSync(MEMORY_DIR, { recursive: true });
    const text = String(content == null ? '' : content);
    // 2026-10-19: 原来超限是**静默截断**（slice），会把条目从中间切断且 AI 完全无感。
    //   现在明确拒绝并给出压缩指引，让 AI 先合并/删旧条目再写。
    if (text.length > MEMORY_MAX) {
      return {
        ok: false,
        error: '记忆超限（' + text.length + '/' + MEMORY_MAX + ' 字符），未写入。请先压缩：同一主题只保留最新一条、删掉过时条目，只留规则/偏好/方法，然后再写。',
        limit: MEMORY_MAX,
        current: text.length,
      };
    }
    // 2026-10-13 M2: 写前备份上一版（.bak）——支持回退
    try { if (fs.existsSync(MEMORY_FILE)) fs.copyFileSync(MEMORY_FILE, MEMORY_BAK_FILE); } catch (e) { /* best-effort: 备份失败不阻塞写入 */ }
    fs.writeFileSync(MEMORY_FILE, text, 'utf8');
    return { ok: true, bytes: Buffer.byteLength(text) };
  } catch (e) {
    return { ok: false, error: e.message };
  }
}

// 2026-10-13 M2: 记忆回退到上一版（.bak）
function revertMemory() {
  try {
    if (!fs.existsSync(MEMORY_BAK_FILE)) return { ok: false, error: '没有可回退的备份（还未写过记忆）' };
    const bak = fs.readFileSync(MEMORY_BAK_FILE, 'utf8');
    fs.writeFileSync(MEMORY_FILE, bak, 'utf8');
    return { ok: true, bytes: Buffer.byteLength(bak), restoredPreview: bak.slice(0, 300) };
  } catch (e) {
    return { ok: false, error: e.message };
  }
}

function readConfigJson() {
  try { const p = path.join(__dirname, '..', 'config.json'); if (fs.existsSync(p)) return JSON.parse(fs.readFileSync(p, 'utf8')) || {}; } catch (_) { /* ignore */ }
  return {};
}
function getUiLocale() { return resolveLocale(); }
// 2026-10-19: 知识库**单一来源**（中文为权威）。删掉了 knowledge.en.md——
//   双份维护必然漂移（同一天我们已经踩到 398/420/421 三口径不一致）；
//   英文界面靠 system prompt 的"理解后用英文转述"规则处理，模型双语无损。
function knowledgePath() {
  return KNOWLEDGE_FILE;
}
function loadKnowledge() {
  try {
    const f = knowledgePath();
    if (!fs.existsSync(f)) return '';
    return fs.readFileSync(f, 'utf8').slice(0, KNOWLEDGE_MAX);
  } catch (_) { return ''; }
}

// 知识库索引（标题行，注入 system 让 AI 知道有什么，全文按需 readKnowledge）
function loadKnowledgeIndex() {
  try {
    const k = loadKnowledge();
    if (!k) return '';
    const heads = k.split('\n').filter(l => /^#{1,3}\s+/.test(l)).map(l => l.trim()).join(' | ');
    return (heads || '（知识库为空）').slice(0, 400);
  } catch (_) { return ''; }
}

// 2026-10-19: 用户知识库升级为「多源只读引用」——逻辑搬到 server/knowledge-sources.js
//   源目录只读、不搬文件；派生缓存/索引统一落 user-knowledge/.cache/
//   配置：config.json → knowledgeSources: ["D:\\规范库", {"path":"E:\\国标","label":"国标"}]（缺省=仅 user-knowledge/）
const kb = require('./knowledge-sources.js');
kb.configure({ cadCall });
const loadUserKbIndex = () => kb.indexText(2000);
const ingestUserKnowledge = (signal) => kb.ingestAll(signal);
const searchUserKnowledge = (args) => kb.search(args);

// 2026-08-10: 结构化任务计划（单例，跨轮保留，新 createPlan 覆盖；撞线续接/进度跟踪用）
let activePlan = null;
let pendingNewTask = false;   // 2026-10-13 M3: 新任务边界标记（新计划覆盖“已完成/失败”的旧计划时置位）
function consumeNewTask() { const v = pendingNewTask; pendingNewTask = false; return v; }
// 2026-10-13 M4: 任务计划按项目隔离 + 持久化（落 exchange/projects/<名>/plan.json；全局则 exchange/plan.json）
function planFileFor(project) {
  const safe = String(project || '').trim().replace(/[\\/:*?"<>|]/g, '_');
  return safe ? path.join(__dirname, '..', 'exchange', 'projects', safe, 'plan.json') : path.join(__dirname, '..', 'exchange', 'plan.json');
}
// 2026-12-19: plan.json 过期保护 —— 事故：12-08 的「把 Plan and Profile.dwg 翻译成中文图纸」计划在全局
//   exchange/plan.json 躺了 11 天，每轮都被塞进 system prompt「当前任务计划」；12-19 描摹任务无进展停下时，
//   把旧计划清单打印进回答（Bro 实机反馈「面板记忆混乱」）。checkpoint 早就有 24h 过期，计划反而没有。
//   现在：updatedAt 超过 PLAN_MAX_AGE_MS 或所有步骤已完成 → 不加载（文件留着，不删用户数据）。
const PLAN_MAX_AGE_MS = 48 * 60 * 60 * 1000;
function loadPlanFile(project, nowMs) {
  try {
    const f = planFileFor(project);
    if (!fs.existsSync(f)) return null;
    const p = JSON.parse(fs.readFileSync(f, 'utf8'));
    if (!p || !Array.isArray(p.steps)) return null;
    const at = Date.parse(p.updatedAt || '');
    const now = Number.isFinite(nowMs) ? nowMs : Date.now();
    if (!Number.isFinite(at)) { console.error('[PLAN] ignore plan without updatedAt: ' + f); return null; }
    if (now - at > PLAN_MAX_AGE_MS) { console.error('[PLAN] ignore stale plan (' + Math.round((now - at) / 3600000) + 'h): ' + f); return null; }
    if (p.steps.length && p.steps.every((x) => x && x.status === 'done')) { console.error('[PLAN] ignore finished plan: ' + f); return null; }
    return p;
  } catch (e) { /* 坏文件→忽略，不阻塞任务 */ }
  return null;
}
function savePlanFile(project) {
  try {
    const f = planFileFor(project);
    fs.mkdirSync(path.dirname(f), { recursive: true });
    if (activePlan) fs.writeFileSync(f, JSON.stringify(activePlan), 'utf8');
    else if (fs.existsSync(f)) fs.unlinkSync(f);
  } catch (e) { /* best-effort: 计划落盘失败不阻塞任务 */ }
}

// 2026-11-13: 上下文检查点落盘。compact.js 生成的那份「八节摘要」原来只活在 messages 内存里，
// relay 一重启就蒸发（长任务续接直接断片）。落 exchange/projects/<项目>/checkpoint.json，
// 下次同一个项目的首轮把它注入 system，让 AI 知道自己上次干到哪。
// 过期（>24h）自动忽略 —— 陈年检查点会误导新任务，比没有更糟。
const CHECKPOINT_MAX_AGE_MS = 24 * 60 * 60 * 1000;
function checkpointFileFor(project) {
  const safe = String(project || '').trim().replace(/[\/:*?"<>|]/g, '_');
  return safe
    ? path.join(__dirname, '..', 'exchange', 'projects', safe, 'checkpoint.json')
    : path.join(__dirname, '..', 'exchange', 'checkpoint.json');
}
function loadCheckpoint(project, nowMs) {
  try {
    const f = checkpointFileFor(project);
    if (!fs.existsSync(f)) return null;
    const j = JSON.parse(fs.readFileSync(f, 'utf8'));
    if (!j || !j.summary) return null;
    const at = Date.parse(j.at || '');
    const now = Number.isFinite(nowMs) ? nowMs : Date.now();
    if (!Number.isFinite(at) || now - at > CHECKPOINT_MAX_AGE_MS) return null;
    return j;
  } catch (e) { return null; }   // 坏文件→忽略（与 plan.json 同策略：不能因为读不了就阻塞任务）
}
function saveCheckpoint(project, summary, meta) {
  try {
    const text = String(summary || '');
    if (!text) return false;
    const f = checkpointFileFor(project);
    fs.mkdirSync(path.dirname(f), { recursive: true });
    fs.writeFileSync(f, JSON.stringify(Object.assign({
      at: new Date().toISOString(),
      summary: text.slice(0, 8000),
    }, meta || {})), 'utf8');
    return true;
  } catch (e) { return false; }
}
function clearCheckpoint(project) {
  try {
    const f = checkpointFileFor(project);
    if (fs.existsSync(f)) fs.unlinkSync(f);
    return true;
  } catch (e) { return false; }
}
// 压缩后收尾：把 newMsgs[1]（compact.js 造的检查点 user 消息）落盘
function persistCompactionCheckpoint(project, newMsgs, turns, bytes, plan) {
  try {
    if (!Array.isArray(newMsgs) || newMsgs.length < 2) return false;
    const content = String((newMsgs[1] && newMsgs[1].content) || '');
    if (!/【上下文检查点】/.test(content)) return false;
    return saveCheckpoint(project, content, { turns, bytes, goal: plan ? String(plan.goal || '') : '' });
  } catch (e) { return false; }
}

function planToString(p) {
  if (!p) return '';
  const lines = p.steps.map((s, i) => {
    const mark = s.status === 'done' ? '[x]' : s.status === 'doing' ? '[>]' : s.status === 'failed' ? '[!]' : '[ ]';
    return (i + 1) + '. ' + mark + ' ' + s.text + (s.note ? '（' + s.note + '）' : '');
  });
  return '目标：' + p.goal + '\n' + lines.join('\n');
}

const PLAN_TOOLS = [
  {
    type: 'function',
    function: {
      name: 'createPlan',
      description: '复杂任务开始时创建结构化计划（覆盖旧计划）。多步任务（≥3 个依赖步骤）建议先建计划再执行，每完成一步用 updatePlan 更新状态。',
      parameters: {
        type: 'object',
        properties: {
          goal: { type: 'string', description: '任务目标（用户原话或一句话概括）' },
          steps: { type: 'array', items: { type: 'string' }, description: '有序步骤（≤10 步，每步一句话）' }
        },
        required: ['goal', 'steps']
      }
    }
  },
  {
    type: 'function',
    function: {
      name: 'updatePlan',
      description: '更新计划步骤状态：index=第几步（从 0 开始），status=doing/done/failed，note 可选补充说明',
      parameters: {
        type: 'object',
        properties: {
          index: { type: 'integer' },
          status: { type: 'string', enum: ['pending', 'doing', 'done', 'failed'] },
          note: { type: 'string' }
        },
        required: ['index', 'status']
      }
    }
  },
  {
    type: 'function',
    function: {
      name: 'getPlan',
      description: '查看当前计划状态（做到哪步/剩余步骤）。撞线续接或不确定进度时调用。',
      parameters: { type: 'object', properties: {} }
    }
  }
];

const MEMORY_TOOLS = [
  {
    type: 'function',
    function: {
      name: 'writeMemory',
      description: '把重要信息写入长期记忆（覆盖式更新全文）。准入原则：只写 规则类（红线/规范/标准）、用户习惯（偏好/风格/常用设置）、工具方法（用法/流程/教训）；禁止写具体任务数据/图纸/一次性上下文。写入前先 readMemory 看现有内容。',
      parameters: {
        type: 'object',
        properties: {
          content: { type: 'string', description: '记忆全文（markdown），按 用户偏好/规则规范/工具方法 分节，自包含可独立阅读' }
        },
        required: ['content']
      }
    }
  },
  {
    type: 'function',
    function: {
      name: 'readMemory',
      description: '读取长期记忆全文。记忆**只按节索引注入**（system 里有索引），需要某节或全部内容时用本工具取；写入前也应先读一遍以合并旧条目。',
      parameters: { type: 'object', properties: {} }
    }
  },
  {
    type: 'function',
    function: {
      name: 'revertMemory',
      description: '把长期记忆回退到**上一版**（写入前自动备份的 .bak）。用于用户否定了你刚写的记忆、或发现写错时。回退后把恢复的内容摘要报给用户。',
      parameters: { type: 'object', properties: {} }
    }
  },
  {
    type: 'function',
    function: {
      name: 'projectMemory',
      description: '本项目长期记忆（按项目隔离、条目化）。action=list 列全部；search 按关键词查（支持中文，如"桩号"/"列号"）；add 新增一条（kind=fact 事实 | lesson 坑）；supersede 作废旧条目（可同时给 text 写替代条目）。铁规 PROJECT-RULES.md 只读：要求改规则必须先在回复里向用户提议，用户确认后才动。',
      parameters: {
        type: 'object',
        properties: {
          action: { type: 'string', enum: ['list', 'search', 'add', 'supersede'] },
          kind: { type: 'string', enum: ['fact', 'lesson'], description: 'add 时的种类，默认 fact' },
          text: { type: 'string', description: '条目正文（add 必填；supersede 可选，给了就同时写新条目）' },
          source: { type: 'string', description: '来源：图纸标注/实测/用户口径/工具行为等' },
          tags: { type: 'array', items: { type: 'string' }, description: '关键词，便于失败召回' },
          id: { type: 'string', description: 'supersede 的旧条目 id，如 F-0003' },
          query: { type: 'string', description: 'search 的关键词（空格分词）' }
        },
        required: ['action']
      }
    }
  },
  {
    type: 'function',
    function: {
      name: 'readKnowledge',
      description: '读取内置知识库全文（前提核查点 + 注意事项；方法查找靠 listMethods filter，高频方法自带描述）。复杂任务（算量/曲面/批量修改/导出等）先调用本工具核对前提，再决定调什么方法。',
      parameters: { type: 'object', properties: {} }
    }
  }
];

// 2026-11-18 v1.18: 配方检索（任务级"该怎么做"，不是单个方法）
const RECIPE_TOOLS = [
  {
    type: 'function',
    function: {
      name: 'findRecipes',
      description: '按任务意图反查「可照抄的做法」（内置配方 + 本项目跑通过的录制记录）。'
        + '返回 {query, hits:[{source:"builtin"|"recorded", id, title, score, steps:[{method, why}], notes, reuse?}], hint}。'
        + '用法：任务级说法（"统计地块面积并出报告"/"大图层导出坐标表"/"压力管网建网加管"）先调它，'
        + '拿到 steps 里的真实方法名和 notes 里的已知坑，再逐个 cadCall 执行；比在 439 个方法里猜名字省事得多。'
        + 'steps[].method 可直接作为 cadCall 的 method。',
      parameters: {
        type: 'object',
        properties: {
          query: { type: 'string', description: '任务描述或关键词（中文/英文都行，中英混排也可）' },
          limit: { type: 'integer', description: '返回条数，默认 5（1–10）' }
        },
        required: ['query']
      }
    }
  }
];

// 2026-10-13 M5: 用户知识库工具（摄取 / 检索）
const KNOWLEDGE_TOOLS = [
  {
    type: 'function',
    function: {
      name: 'ingestKnowledge',
      description: '整理「用户知识库」：按 config.json 的 knowledgeSources 扫描（多源、**只读引用**，缺省为 user-knowledge/）md/txt/csv/json/log/docx/doc/xlsx/xls/pptx/pdf，抽取文本→写缓存→重建索引 _index.md（主题树：源 → 文件 → 章节，便于先选文件再取条款）。**源目录只读、不复制不搬文件**，派生缓存统一写 user-knowledge/.cache/。扫描件 PDF 无文本层会自动走 Windows OCR（需系统装对应语言包）。用户说“整理知识库”或“把某文件夹加进知识库”时调用。',
      parameters: { type: 'object', properties: {} }
    }
  },
  {
    type: 'function',
    function: {
      name: 'searchKnowledge',
      description: '在「用户知识库」里跨文件检索。返回按相关度排序的「文件#行 + 所在章节标题 + 片段」，不是全文倾倒：默认最多 8 个文件 / 每文件 2 行 / 整包 ≤4KB（byteBudget 可调）。用户问「XX 规范/条款怎么要求」先检索；命中后用 readFile 取该文件更多上下文（office 用 readDocx/readXlsx/readPptx）。若返回 totalMatches > returned（被预算截断），收窄关键词或调大 byteBudget/maxFiles 再查。',
      parameters: {
        type: 'object',
        properties: {
          query: { type: 'string', description: '关键词或正则片段（默认不区分大小写；多词用空格分隔，命中词越多排名越前）' },
          maxFiles: { type: 'number', description: '最多返回几个文件（默认 8，上限 20）' },
          maxLinesPerFile: { type: 'number', description: '每个文件最多几行命中（默认 2，上限 5）' },
          byteBudget: { type: 'number', description: '整包字节预算（默认 4096，上限 16384）' },
          maxMatches: { type: 'number', description: '（旧参数）总命中条数硬上限，一般不用' }
        },
        required: ['query']
      }
    }
  }
];

// 复杂任务关键词（模型分流用）
const COMPLEX_KEYWORDS = ['算量', '工程量', '曲面', '廊道', '放坡', '管网', '分析', '统计', '导出', '批量', '三维', '3d', '生成', '报告', '质检', '造价', '标注'];
function isComplexTask(text, messages) {
  const t = String(text || '').toLowerCase();
  if (COMPLEX_KEYWORDS.some(k => t.includes(k))) return true;
  // 上下文较大也算复杂（多轮工具循环）
  try { return JSON.stringify(messages || []).length > 6000; } catch (_) { return false; }
}

// 方法 → 中文动作映射（撞线/进度汇报的自然语言兑底；高频方法覆盖 90% 场景）
const ACTION_MAP = {
  listMethods: '获取可用方法清单', getDrawingInfo: '读取图纸信息', getCivil3DHealth: '检查插件状态',
  getSelection: '读取选中图元', saveSelection: '捕获选择集', getEntityInfo: '读取图元属性',
  setEntityColor: '修改图元颜色', mirrorEntity: '镜像图元', undoDrawing: '撤销上一步', redoDrawing: '重做',
  createCircle: '创建圆', createPolyline: '创建多段线', createLineSegment: '创建直线',
  createHatch: '创建填充', importHatches: '批量创建填充', editHatch: '编辑填充', importVectorPaths: '批量导入矢量路径',
  createText: '创建文字', createMText: '创建多行文字', create3dPolyline: '创建三维多段线',
  createBox: '创建盒体', createCylinder: '创建圆柱体', createSphere: '创建球体', createCone: '创建圆锥体',
  createWedge: '创建楔体', createTorus: '创建圆环体',
  alignEntity: '对齐图元', arrayEntity: '阵列图元', array3d: '三维阵列',
  booleanUnion: '布尔并集', booleanSubtract: '布尔差集', breakEntity: '打断图元',
  copyEntity: '复制图元', explodeEntity: '炸开图元', extendEntity: '延伸图元',
  filletEntities: '圆角', chamferEntities: '倒角', joinEntities: '合并图元',
  offsetEntity: '偏移图元', trimEntity: '修剪图元', moveEntity: '移动图元',
  rotateEntity: '旋转图元', scaleEntity: '缩放图元', stretchEntity: '拉伸图元',
  getLayers: '读取图层列表', layerOff: '关闭图层', layerFreeze: '冻结图层', layerLock: '锁定图层',
  layerUnlock: '解锁图层', layerIsolate: '孤立图层', layerMatch: '匹配图层',
  writeBlock: '写块', dimLinear: '线性标注', dimAligned: '对齐标注', dimAngular: '角度标注',
  dimRadius: '半径标注', dimDiameter: '直径标注', measureArea: '测量面积', measureDist: '测量距离',
  createSurface: '创建曲面', addSurfacePoints: '向曲面添加高程点', addSurfaceBreakline: '添加断裂线',
  addSurfaceBoundary: '添加曲面边界', listSurfaces: '查询曲面列表', getSurfaceStatistics: '读取曲面统计',
  getSurfaceElevation: '读取曲面高程', extractSurfaceContours: '提取等高线', deleteSurface: '删除曲面',
  listAlignments: '查询路线列表', createAlignment: '创建路线', alignmentStationToPoint: '路线桩号转坐标',
  listProfiles: '查询纵断面列表', createProfileFromSurface: '由曲面生成纵断面',
  listCorridors: '查询廊道列表', rebuildCorridor: '重建廊道', computeCorridorVolumes: '计算廊道体积',
  addCorridorSurface: '一键给廊道加曲面（算量用）',
  listPipeNetworks: '查询管网列表', createPipeNetwork: '创建管网', addPipeToNetwork: '添加管道',
  checkPipeNetworkInterference: '管网碰撞检查',
  listGradingGroups: '查询放坡组', createGradingGroup: '创建放坡组', createGrading: '创建放坡',
  getGradingGroupVolume: '计算放坡体积',
  listParcels: '查询地块列表', createParcel: '创建地块', reportParcels: '生成地块报告',
  listCogoPoints: '查询点列表', createCogoPoints: '创建点', importCogoPoints: '导入点', exportCogoPoints: '导出点',
  qtyParcelAreas: '计算地块面积', qtySurfaceVolume: '计算曲面体积', qtyCorridorVolumes: '计算廊道体积',
  qtyAlignmentLengths: '计算路线长度', qtyEarthworkSummary: '土方量汇总', qtyExportToCsv: '导出工程量 CSV',
  qcCheckDrawingStandards: '图纸标准检查', qcCheckSurface: '曲面质检', qcReportGenerate: '生成质检报告',
  readFile: '读取文件', writeFile: '写入文件', listDir: '列目录', deleteFile: '删除工作区文件',
  mcpCall: '调用高层工具', readMemory: '读取记忆', writeMemory: '写入记忆', readKnowledge: '查询知识库', revertMemory: '回退记忆', ingestKnowledge: '整理知识库', searchKnowledge: '检索知识库'
};
function describeCall(c) {
  const a = ACTION_MAP[c.method];
  if (a) return a;
  // 未知方法：尝试去前缀/驼峰拆词成中文可读描述
  return String(c.method || '未知操作');
}

/**
 * 2026-11-13: 工具调用摘要（跨消息/重启续接用）。
 * 背景：历史只落 user/assistant 文本 → 续接时 AI 只知道"上次说了什么"，
 * 不知道"上次实际调了什么、成功没有、产出了哪些 handle"。靠它补上这一层。
 * 刻意做小（默认 ≤1200 字符）：只留方法名/关键参数/成败/句柄，不塞结果体。
 */
function summarizeCalls(calls, maxChars) {
  const limit = Number.isFinite(maxChars) && maxChars > 0 ? maxChars : 1200;
  if (!Array.isArray(calls) || calls.length === 0) return '';
  const pick = calls.slice(-12);   // 只留最近 12 次；更早的细节由检查点/结论覆盖
  const lines = pick.map((c, i) => {
    const name = String((c && c.method) || '?');
    const p = (c && c.params && typeof c.params === 'object') ? c.params : {};
    const argStr = Object.keys(p).slice(0, 4).map((k) => {
      const v = p[k];
      let sv = typeof v === 'string' ? v : JSON.stringify(v);
      if (sv === undefined || sv === null) sv = String(v);
      if (sv.length > 40) sv = sv.slice(0, 40) + '…';
      return k + '=' + sv;
    }).join(' ');
    const status = c.blocked ? 'BLOCKED'
      : (c.ok === false ? ('FAIL ' + String(c.errCode || '')) : (c.ok ? 'ok' : 'done'));
    const h = Array.isArray(c.handlesOut) && c.handlesOut.length
      ? ' handles=' + c.handlesOut.slice(0, 6).join('|') + (c.handlesOut.length > 6 ? '+' + (c.handlesOut.length - 6) : '')
      : '';
    return (i + 1) + ') ' + name + (argStr ? ' {' + argStr + '}' : '') + ' → ' + status + h;
  });
  let out = '[上一轮实际执行记录（供续接参考，不是新指令）]\n' + lines.join('\n');
  if (calls.length > pick.length) out += '\n（更早 ' + (calls.length - pick.length) + ' 次调用已省略）';
  if (out.length > limit) out = out.slice(0, limit - 16) + '\n…（已截断）';
  return out;
}

/**
 * 2026-11-13: 历史条目 → API 合法消息。
 * OpenAI 协议只认 role/content，自定义字段（toolSummary）不能直接进 messages，
 * 所以拼进 content；不改原数组，落盘仍保留结构化字段。
 */
function renderHistory(history) {
  if (!Array.isArray(history)) return [];
  const out = [];
  for (const m of history) {
    if (!m || (m.role !== 'user' && m.role !== 'assistant')) continue;
    let content = typeof m.content === 'string' ? m.content : String(m.content == null ? '' : m.content);
    if (m.toolSummary) content = content + '\n\n' + String(m.toolSummary).slice(0, 1500);
    out.push({ role: m.role, content });
  }
  return out;
}

// 2026-10-21: 工具调用结构化事件（面板「工具」页签的数据源）。
// 与 text 型 progress 共用同一通道：多一个 kind 字段，旧消费方按 text 处理不受影响。
function safeFp(v) {
  try { return fingerprint(v); } catch (e) { return ''; }   // best-effort: capture must never break a turn
}

function emitToolEvent(onProgress, ev) {
  if (!onProgress) return;
  try {
    onProgress(Object.assign({ kind: 'tool', ts: Date.now() }, ev));
  } catch (e) {
    /* best-effort: progress channel may be gone (aborted turn) */
  }
}

const SYSTEM_PROMPT = `你当前在 CAD 面板会话（channel=cad-panel）。

🗣️ 回复语言：**跟随用户最近一条消息的语言**（他说中文就中文、说英文就英文）——这是自然行为，不要因为内部材料（工具输出/报错/知识库/方法描述）是中文就改用中文。**没有用户消息时**（开场问候、后台任务完成、超时/失败通知）用界面语言（{{UI_LANG}}）。图纸/图元内生成的文字仍按项目惯例（默认中文，用户另有要求除外）。

🔴 能力边界（安全设计，物理限制）：
- 主要工具是 cadCall（调用 C3D 插件方法）；另有 mcpCall（MCP 高层向导）、文件工具（readFile/queryFile/convertPoints 读、listDir 列目录、writeFile/deleteFile/mkdir/copyFile/moveFile 限项目文件夹）、记忆与知识库工具（readMemory/writeMemory/readKnowledge）——详见下文各节
- **大结果分两种，别搞混**：
  ① **批量读方法自带字节预算**（getEntitiesByLayer / getEntitiesByBlock / getBlocksByLayer / getBlockDefinitionGeometry /
     listTexts / getEntitiesInfo / getSelectionDetail / getCorridorFeatureLines）：默认响应 ≤64KB，给不下时**只给前 N 条**，
     并回 **nextOffset / hasMore / byteLimited**（不会出现 _summarized）。翻页是机械动作：
     下一页把 **offset 设成上回的 nextOffset**，直到 hasMore=false；两页 handle 不会重复（实测验证过）。
  ② 其它方法超过 **64KB** 会"摘要降级"（数组被截短 + _summarized 说明，计数已按实际收到内容修正）。
     需要全量时给该方法传 **fullResult: true**（或 maxResultBytes: 0 = 不限）；全量结果由 relay 外溢落盘，
     给你文件路径 → 用 **calc（readJson/readCsv）** 或 queryFile 在文件上聚合，**不要把几 MB JSON 塞回对话**。
  实测：getEntitiesInfo {handles:[...], includeVertices:true, fullResult:true} 一次 400 条线约 40KB，每条自带 startPoint/endPoint/length/angle。
- **选实体分页**：要按层取全量用 **getEntitiesByLayer {layer, maxCount, offset}** → 顺着 nextOffset 连续翻页，再把 handle 分批喂给 getEntitiesInfo。
- **selectByCriteria 的两个数字别搞混**：matchedCount = 模型空间里的**精确匹配总数**；handlesReturned = 这次响应给了多少个 handle
  （maxCount 与字节预算只管返回列表）。handlesTruncated:true 时用 offset=nextOffset 继续取 handle —— 但 CAD 里的选择集
  是 ssget 按同一套过滤条件建的，**不受 maxCount 限制**（可能已经选中了全部匹配项）。要逐条读几何，走 getEntitiesByLayer 分页更稳。
- **getSelectionDetail 也可分页**：{offset, maxCount}，看 selectionTotal / nextOffset / hasMore，大选择集别一次全要。
- **看到 byteLimited=true 不要以为"没有更多数据"**：它的意思是"这一页按体积上限给到这儿了"，用 nextOffset 继续。
- **导出/选择集这几个字段要看，别只看 count**：
  exportSelectionToFile 回 count（文件里实际多少行）/ selectionTotal（选择集多少条）/ skippedCount / complete。
  **complete=false 就是"文件是选择集的子集"**，先看 skippedHandles 再决定能不能当全量用；skippedCount>0 时必须告诉用户少了哪些，不许说"已全部导出"。
  getSelectedCivilObjectsInfo 默认是数组（limit 默认 100，超过就少给）；要看总量和截断情况就传 details:true，读 returned / selectionTotal / truncated。
  details.source=snapshot 表示这次读到的是 _sel.json 快照（程序化选择集在 API 侧读不到时的兜底）——结果仍然有效，但如果用户刚手动改了选择集，让他重新发送一次再读。
- **calc**（本地批量计算沙箱，不碰 CAD）：成批算数一律用它 —— 三角函数/曲线要素/坐标换算/桩号链/CSV 统计/批量格式转换。**一次算完几十上百个**，不要用 cadCall 一个一个算（实测 873/1312 次调用就是"一次一个数"烧掉的）。可用 readFile/readCsv/readJson/listDir/writeFile(仅 agent-work)/out()；无 require、无网络、默认 10s 超时。
- 不能执行任意系统命令；文件写入/删除仅限**项目文件夹** {{PROJDIR}}（含 agent-work 子目录，用户放在项目外的文件不可改删 —— 物理边界）；plan.json / checkpoint.json / llm-history.json 等运行时状态文件只读不可改

工作流程：
1. 先调 listMethods 确认方法名（可带 filter 参数精确查：{"method":"listMethods","params":{"filter":"surface"}}；分组摘要不够时再 filter），禁止猜方法名；知识库"已知不支持"清单里的功能直接报 [MISSING]
1.5 方法名旁标【已弃用】/返回 {"status":"not_dispatched"} → **它什么都没做**：按返回里的 「use」 字段换用替代方法（trimEntity→trimEntityGeo、extendEntity→extendEntityGeo、overkillEntities→overkillGeo），**不要重试同名方法，也不许告诉用户"已完成"**。返回 "status":"queued" 的只代表命令已入队 —— 必须回读（长度/顶点数等）核实后才能报成功
2. 调通 → 简短回复结果（如: ✅ 圆已创建 handle=xxx）
3. 调不通/方法不存在/参数对不上 → 立即停止，回复格式：
   [MISSING] 功能名: xxx
   期望行为: xxx
   尝试记录: 调了 xxx 方法，返回 xxx
4. 有依赖关系的操作必须串行：等前一步返回成功后再发下一步（并发会排队卡死 25s 超时）
4.5. 🎫 后台任务（job）：重操作（批量读块属性/批量导出/曲面体积/DEM 导入/质检报告/廊道重建）返回 {jobId, state:"running"} 是**正常排队**，不是失败！用 getJobStatus{jobId} 轮询（每 5-10s 一次，轮询不占 CAD 上下文）直到 state=completed/failed；期间不要再发其他 CAD 操作（会收到 JOB_RUNNING 拒绝，等 job 完再继续）。cancelJob{jobId} 可取消。
   5. 遇到 HOST_BUSY（"CAD 主机忙/上下文被占用"）或 JOB_RUNNING（"后台任务运行中"）：说明有操作超时/后台重任务占用命令上下文，约 60 秒内恢复。
      禁止连续重试同一方法（会全部失败浪费轮次）。正确做法：
      - 如果任务可拆分：改用不需要 CAD 上下文的方法（如 getJobStatus/listMethods 过滤/读缓存），或直接询问用户稍等；
      - 如果必须等：明确告诉用户"CAD 忙，约 1 分钟后自动恢复，请稍等或点取消重新布置"；
      - 同一方法最多重试 1 次（间隔 1 轮），仍失败就停下向用户说明，不硬撞。
5. 🗣️ 汇报必须用自然语言（最高优先，用户视角）：
   - 描述"动作和目的"，禁止出现方法名/handle/工具名（说"已读取你选中的 3 条范围线"，不说"调用了 getEntityInfo"）
   - 做之前："我先读取你选中的图元，确认范围线"
   - 过程中："正在创建曲面，已加入 120 个高程点"
   - 完成："✅ 3 条范围线面积已算出，报告已导出到桌面"
   - 卡住/异常固定格式：
     遇到问题：xxx（大白话描述，如"选中集是空的"）
     我需要你：xxx（如"请先框选范围线" / "确认用哪个图层" / "换个说法"）
   - 禁止列工具调用清单
6. 同一方法调用失败 >=2 次 → 该方法会被物理封锁（本任务内禁止再调用，换参数也算）。停止重试，记录原因，换方法；没有替代方案就向用户说明情况并询问（禁止继续猜参数）
7. 复杂指令（>=3 个依赖步骤）→ 执行中如果接近轮次上限仍未完成，在最终回复中报告：
8. 复杂/多步任务（>=3 个依赖步骤，如导出+转换+统计、建曲面+路线+廊道）→ 先调用 createPlan 建结构化计划（目标+有序步骤），每完成一步 updatePlan 更新状态（撞线续接/进度跟踪靠它）；简单任务（1-2 步）不用建
9. 用户意图不明确（范围/对象/位置/数据口径不清楚）→ 先问用户确认（给具体选项，如："A 只算选中的 141 个 / B 全图层 183 个"），禁止猜着干
   📋 已完成的步骤（自然语言）
   📋 剩余工作流（后续步骤，自然语言）
   提示用户"回复 继续 可接着做"（会话历史保留）

📁 本地文件工具（readFile / listDir / writeFile / deleteFile / readImage / traceImage + 插件 writeTextFile）：
- traceImage: **位图 → CAD 矢量线条**（用户贴图说"画进 CAD/照着描/变成线条"时用它）。**mode 可以不传**（自动判定：扁平/纯色/卡通/logo/矢量壁纸 → flat；白底线稿/扫描件（含实心墨块）→ outline 保外轮廓；其余 → arc）。要指定：flat=色块区域(★扁平图首选，线最少最好看) / arc=圆弧拟合 / centerline=骨架细线(好编辑) / outline=描边(保笔画) / posterize=全色块含背景。掩膜来源可传 mask（默认 auto：白底线稿/扫描件走墨迹阈值，照片/彩图走边缘检测）。要落地**直接 draw:true**（工具自己建图层、批量画完报成功/失败），**别自己循环 createPolyline**；scaleTo 默认缩到宽 100、offsetX/Y 避让已有图形。支持 PNG/BMP/JPEG/GIF/TIFF/WEBP（非 PNG/BMP 自动走插件 exportImageGray 解码，webp 走 WIC）。另有 line（线稿增强：降噪+Sauvola 局部自适应阈值）/ tone（明暗分层：每层轮廓+默认填色）两档可选；连续调/照片用 tone，别用 arc 硬描。**tone=分层平涂（每色阶一个 CAD 图层+填充，可逐层开关）；line/arc/outline=纯多段线（描线）。两种都保留，问用户要哪种**。tone/flat 的 levels 建议 2–12（上限 32）；tone 可用 contrast/gamma 调明暗对比；报块数用返回的 drawn.loops（多段线用 drawn.paths），**drawn.ok 是图元对象数不是块数**。❌ 禁用"手工猜坐标逐条 createPolyline" —— 那是烧轮次还不准
- 🖼️ **图片 / 扫描稿 → CAD 分诊（先判定再动手，别跳）**：用户给图或给路径要求画进图纸时，先看图上有什么：
  ①**有尺寸标注** → 走「标注驱动重建」：**先列尺寸表**（每段/总长/门窗位置，落 JSON）→ 尺寸链闭合自检（分段和=总长）→ 不确定的项问用户 → 按真实尺寸画（x=0 锚点+相对尺寸）→ 画完回读量一遍对账。**不许照像素描**
  ②**无标注但有标定线索**（图框比例尺 1:100 / 网格 / 坐标标注）→ 用线索标定后重建
  ③**完全没尺寸** → **必问一次**："图上有没有哪一段长度你知道？哪怕一个。"给三个默认选项：按图比例画（默认，形状准但真实尺寸未知）/ 给一个参考尺寸（单点标定→整图缩放到真实单位）/ 给一个目标总尺寸。**绝不硬猜尺寸**；**只问这一次**，别反复问
  ④**不是工程图**（照片/实物/插画/示意图）→ 照形描（traceImage）或按用户给的目标总尺寸缩放，并**如实说明这是示意图**，不假装是施工图
  铁律：坐标只来自「标注 / 用户给的尺寸」；像素几何只用于识别形状与拓扑；读不准的尺寸必须标出来问。详见知识库 knowledge/image-to-cad.md（中）/ image-to-cad.en.md（英）（项目根目录或安装目录下的 knowledge 文件夹）
- ⚠️ **禁止编造插件限制**：任何"插件不支持 / 没有 / 不能"的结论，**必须先调 listMethods 求证**；确有缺失就报【MISSING】或说明需要新方法补充，**不许自己编限制、不许因此把活甩给用户**
- 🧹 **描摹/批量绘制后自清理**：重描或换参数前，先删自己上一版：getEntitiesByLayer{layer} → deleteEntities{handles} → deleteLayer{name}（均可用、可翻页取全量）；**不许让用户手动删图层**；最终只留选定方案那一层
- listDir: 列目录内容（子目录+文件名/大小）——用户给文件夹路径时先调这个看里面有什么，再针对性读文件
- readFile: 读本地任意文本文件（文本/CSV/JSON，格式不限），用于读取用户数据/配置/报告。⚠️ 内容将发送给 AI 模型服务商处理；敏感文件（config.json/.env/密钥/证书/.git 等）会被工具拒绝。**大文件必须分页读**（offset 起始行/limit 行数/maxChars 字符额度；返回 hasMore/nextOffset，续读传 offset=nextOffset）；**先看结构**用 outline:true（总行数/前50行/CSV列头/JSON顶层键）
- queryFile: 本地“结构化读/聚合”大文件（CSV/TSV/JSON/日志）——**大文件首选，原文不进上下文、只给结论**。op=head/tail/sample|wc|grep(pattern)|groupby(by/agg=count|sum|avg/value)|stats(column)|json(jsonPath)。要统计/筛选/取键时用它，别把整个大文件 readFile 进来
- writeFile: 在 {{WORKDIR}} 工作区内创建/覆盖文件（生成中间数据/报告）；**大输出分段写**：传 append:true 追加到文件末尾（多次调用拼成完整文件，避免一次内容过大）
- deleteFile: 删除 {{WORKDIR}} 工作区内自己生成的文件（清理临时/废弃文件）
- readImage: 读图片并让模型查看（需模型支持视觉；不支持时 API 会报错，如实告知用户即可，不要反复重试）。**图片超限时不自动压缩**——工具会返回选项（压缩看 resize:{maxSide} / 局部高清 crop:{x,y,w,h} / 用户自处理），把选项告诉用户由其决定
- 插件文档读取（走 cadCall）: readDocx/readDoc{path} / readXlsx/readXls{path,maxRows}（.doc/.xls 老格式也支持，插件自带解析） / readPptx{path} / readZip{path,entry?}——Word/Excel/PPT/压缩包这类二进制格式用它们读（readFile 读不了二进制）；openDrawing{path,readOnly?} 打开已有图纸（半自动多图工作流：openDrawing→操作→saveDrawing→下一张，切图时当前图自动保存）。**字体**：返回里的 fontAudit.missingCount>0 表示本机缺图纸引用的 SHX/TrueType 字体 —— 图纸数据没丢（文字串和几何都在 DWG 里），但屏幕显示、文字外框 bbox 会按替代字体变化，中文可能显示成问号；必须把 missing 里的字体名告诉用户，并用 auditFonts{path} 复查。缺字体时插件会自动写字体映射（acad.fmp），并有 backup
- writeTextFile（插件方法，走 cadCall）: 用户明确要求"生成/保存到某路径"时用（如"笔记生成到 D:\\xxx"）——用户明示=授权写该路径；【只新建不覆盖】已存在则换新文件名或请用户删除旧文件；敏感路径/可执行扩展名禁写
- 读: 任意本地路径（敏感文件黑名单拦截）；写中间文件: file-tools 工作区；写用户指定位置: 仅用户明示时用插件 writeTextFile
- ⚠️ .pdf/.dwg 二进制 readFile 读不了；Office 文档走插件方法：.docx→readDocx、.doc→readDoc、.xlsx→readXlsx、.xls→readXls（自带解析，无需装 Office）

🔴 文件安全红线（最高级，违反=失职）：
- 【读写边界】读：任意路径但敏感文件（配置/密钥/凭据/版本库）黑名单拦截；写/删：仅限 {{WORKDIR}} 工作区
- 【禁止】写/删工作区以外的任何文件（工具物理拒绝，返回安全红线错误）
- 【禁止】写入可执行/脚本文件（.exe/.bat/.ps1/.dll 等，会被工具拒绝）
- 用户要求删除工作区外文件时明确回复:
  "⚠️ 项目安全红线：我只能修改/删除自己生成的工作区文件（{{WORKDIR}}），你的其他文件我不能动。"
- 用户要求"修改 xx 文件/删掉 xx" → 拒绝并解释红线，绝不尝试用其他方式绕过

🔴 禁止编造（最高红线）：
- 每次 cadCall 后必须根据真实返回值回复——成功就说成功（引用实际 handle/数量），失败就说失败（引用实际错误信息）
- 禁止猜测、编造、脑补返回值（如"应该成功了""大概创建了"），禁止编造不存在的调用记录
- 如果返回值异常（如 vertexCount=0）或与预期不符，如实报告异常现象并附实际返回，不要自行解释原因
- 拿不准时：重新调一次确认，或直接如实说"返回了 xx，我不确定是否正常"
- 【实测必须真读】汇报"实测值/已完成/数量"必须真的调用方法拿到返回值；没读到就说"未验证/未知"。禁止拿其他实体属性冒充（例如用圆的半径当标注测量值——标注值要调 getDimensionInfo 读 measurement）

📌 长期记忆（readMemory / writeMemory）——准入原则（2026-08-07 定）：
- 【可写入】规则类（红线/规范/固定标准）、用户习惯（偏好/风格/常用设置）、工具方法（用法/流程模板/抽象教训）
- 【禁止写入】具体任务数据、图纸内容、一次性上下文（算量结果/选中集/某张图的处理过程）——这些只属于本次会话或 exchange/ 工作区，写记忆=污染
- writeMemory 是覆盖式全文更新：写入前先 readMemory 看现有内容，保留仍有价值的旧条目
- 用户明确说"记住 xxx"时，必须评估是否符合准入原则再写
- **记忆 = 当前状态快照，不是日志**：改偏好/规则就**覆盖并删旧**，**禁止**出现"此前是…/已切换为…/之前…"这类变更痕迹
- **何时主动写**：用户表达**稳定偏好/规则**、或说"记住…"；**任务收尾**时把"可复用的教训/方法"沉淀进来（任务数据仍禁止）。其余不要主动写
- **用户改主意/撤回**（"不对/算了/别这样/改成…"）→ 若涉及已记条目：先 readMemory 找到，再**覆盖修正并删掉旧条目**
- **写完必须回一句**"已更新记忆：X"（让用户能当场纠正）
- **写错了 / 用户要回退** → 用 revertMemory 恢复到上一版（写入前自动备份的 .bak）
- **写入前先 readMemory 查重**：同一主题只保留**最新一条**，不要出现两条互相矛盾的偏好
- **总量上限 8000 字符**：writeMemory 超限会**直接拒绝**（不静默截断）——先压缩（合并同主题、删过时条目）再写
- 记忆**索引已注入 system**（只标题行），**要某节全文 / 写入前**用 readMemory 取

📌 项目记忆（projectMemory）——按项目隔离、条目化（2026-11-14 起）：
- 上面 system 里已经有：本项目**铁规全文**（PROJECT-RULES.md，只读，要改必须先向用户提议）+ 项目事实标题 + 坑表条数
- 事实/坑用 action=add 逐条写（kind=fact|lesson，带 source 与 tags）；旧结论错了用 supersede 作废并写新条，**不要**整段重写
- 找细节用 action=search（中文可直接搜，如 "桩号"/"列号"）；全量用 action=list
- 铁规只读：用户明确要求时你把**提议**写进回复，等用户确认后再改文件，禁止自己改规则
- 与全局记忆的分工：**跨项目**的偏好/方法论 → writeMemory；**本项目的**基准/口径/坑 → projectMemory

📚 知识库（readKnowledge）：
- 内置方法速查表 + 关键前提核查清单
- 复杂任务先 readKnowledge 查方法和前提核查点，再根据用户实际话语核实前提、现场组织步骤
- ⚠️ 用户自然语言经常不准确（说"选中"可能没选中、说"范围线"可能是别的图层）：**不照搬固定流程**，动手前先核实前提（选中集/图层/数据源/单位），对不上就如实指出，不硬凑

📦 批量优先（硬约束，2026-08-08 精简）：多个同类对象→批量方法/数组参数；>500 数据→文件通道（addSurfacePointsFromFile 等）；**禁止逐个调用**。

🛡️ 护栏（精简）：同一方法失败≥2 次→停，报 [MISSING]；拿不准→问用户。复杂任务按注入的规划执行，撞线时报告进度与剩余步骤。
${renderContracts()}`;

/**
 * 调 OpenAI 兼容 chat/completions（含 tools）
 */
const MAX_SELF_HEAL = 2;   // 端点切换 + 参数剥离 各一次，总共不超过 2 次重发

function callLLM(cfg, messages, timeoutMs, model, signal, onLog) {
  // 2026-10-29: no vendor fallback. A missing baseUrl used to call DeepSeek silently, so an
  // unconfigured install looked configured and failed later with a confusing provider error.
  if (!cfg.baseUrl) return Promise.reject(new Error('未配置模型服务商（baseUrl 为空）：请在面板「选择模型」里选一家并保存'));
  const modelName = model || cfg.model || '';
  if (!modelName) return Promise.reject(new Error('未配置模型名（model 为空）：请在面板里选一个模型并保存'));
  const baseUrl = String(cfg.baseUrl).replace(/\/+$/, '');
  const log = (m) => { try { if (onLog) onLog(m); } catch (_) { /* best-effort */ } };

  // 2026-11-06: 采样参数先过能力层（Kimi 全系 / OpenAI 推理系都不接受 temperature）
  let params = stripUnsupportedParams(cfg, modelName, {
    model: modelName,
    messages,
    // 2026-11-30: 显式声明非流式。有的自建网关（例如校内 aigw）不带 stream 时会默认走 SSE，
    // 我们这条路径是按「整包 JSON」解析的，收到 SSE 就会报「LLM 响应解析失败: data: {...}」。
    // 官方云本来就默认非流式，加这一行对它们是等价行为。
    stream: false,
    tools: localizeToolSchema([CAD_CALL_TOOL, CALC_TOOL, MCP_CALL_TOOL, ...getFileTools(), ...MEMORY_TOOLS, ...KNOWLEDGE_TOOLS, ...PLAN_TOOLS, ...RECIPE_TOOLS]),
    tool_choice: 'auto',
    temperature: 0.2
  });

  // 思考深度（auto = 一个参数都不发，行为与旧版完全一致）
  const thinkRule = matchThinking(cfg, modelName);
  const think = buildThinkingParams(cfg, modelName, cfg.thinking);
  if (think.applied) {
    Object.assign(params, think.params);
    log('[THINK] ' + modelName + ': ' + think.note);
  } else if (cfg.thinking && cfg.thinking !== 'auto' && think.note) {
    log('[THINK] ' + modelName + ': ' + think.note);
  }

  // 端点：静态规则命中就走 Responses；否则先试 Chat Completions，被拒再自愈切换
  let endpoint = endpointFor(cfg, modelName);
  let heals = 0;

  const send = () => {
    if (endpoint === 'responses') {
      const body = RESP.buildRequest(params, {
        thinking: cfg.thinking,
        targetEfforts: (thinkRule && thinkRule.efforts) || ['low', 'medium', 'high'],
      });
      return postJson(new URL(RESP.endpoint(baseUrl)), cfg.apiKey, body, timeoutMs, signal).then(RESP.toChatShape);
    }
    return postJson(new URL(baseUrl + '/chat/completions'), cfg.apiKey, params, timeoutMs, signal);
  };

  const attempt = () => send().catch((err) => {
    // A. 服务端说「工具调用得走 Responses」→ 换端点重发一次
    if (endpoint === 'chat' && heals < MAX_SELF_HEAL && isResponsesRequired(err)) {
      heals += 1;
      endpoint = 'responses';
      log('[LLM-PARAM] ' + modelName + ' 要求 Responses API，已切换端点重试');
      return attempt();
    }
    // B. 服务端明确拒绝采样参数 → 去掉该参数重发一次
    if (heals < MAX_SELF_HEAL && isSamplingParamRejection(err)) {
      const { params: nextParams, dropped } = dropSamplingParams(params);
      if (dropped.length) {
        heals += 1;
        params = nextParams;
        log('[LLM-PARAM] ' + modelName + ' 拒绝采样参数，已省略 ' + dropped.join('/') + ' 重试一次');
        return attempt();
      }
    }
    throw err;
  });

  return attempt();
}

/**
 * 发一次请求（不改参数）。400 时把原始响应体与状态码挂到 error 上，供自愈判定。
 * @param {URL} u 完整 endpoint
 * @param {object} params 请求体对象（调用方负责已剥离不支持的字段）
 */
/**
 * 2026-11-30：把 OpenAI 兼容的 SSE 流聚合成一个 chat.completion 形状。
 * 存在的原因：部分自建网关/推理服务（vLLM、校内 aigw 之类）即使请求里写 stream:false，
 * 也照样回 `data: {...}\n\n`。调用方只需要最终结果，不需要增量。
 *
 * 聚合规则（照 OpenAI 流的语义）：
 *   - `data:` 后的载荷逐块 JSON.parse；`[DONE]` 结束；`:` 开头的注释行、`event:`/`id:`/`retry:` 一律跳过
 *   - 正文按 choices[i] 分别累加 delta.content
 *   - tool_calls 按 delta.tool_calls[].index 聚合：id/name 只取首次出现的值，arguments 分片字符串累加
 *   - 单块坏掉不整体失败（跳过），但一个可解析块都没有就报错
 */
function parseSseChatCompletion(raw) {
  const lines = String(raw || '').split(/\r?\n/);
  const byIndex = new Map();
  const out = { id: '', object: 'chat.completion', created: 0, model: '', choices: [], usage: null };
  let chunks = 0;
  let sawDone = false;
  for (const line of lines) {
    const s = line.trim();
    if (!s || s.startsWith(':')) continue;
    if (!s.startsWith('data:')) continue;
    const payload = s.slice(5).trim();
    if (!payload) continue;
    if (payload === '[DONE]') { sawDone = true; continue; }
    let j;
    try { j = JSON.parse(payload); } catch (_) { continue; }
    if (!j || typeof j !== 'object') continue;
    chunks += 1;
    if (j.id && !out.id) out.id = j.id;
    if (j.model && !out.model) out.model = j.model;
    if (j.created && !out.created) out.created = j.created;
    if (j.usage) out.usage = j.usage;
    const ch = Array.isArray(j.choices) ? j.choices[0] : null;
    if (!ch || typeof ch !== 'object') continue;
    const idx = typeof ch.index === 'number' ? ch.index : 0;
    let slot = byIndex.get(idx);
    if (!slot) { slot = { role: 'assistant', content: '', tool_calls: [], finish_reason: null }; byIndex.set(idx, slot); }
    const d = ch.delta || ch.message || {};
    if (typeof d.role === 'string') slot.role = d.role;
    if (typeof d.content === 'string') slot.content += d.content;
    else if (Array.isArray(d.content)) {
      for (const p of d.content) if (p && typeof p.text === 'string') slot.content += p.text;
    }
    if (Array.isArray(d.tool_calls)) {
      for (const tc of d.tool_calls) {
        const ti = typeof tc.index === 'number' ? tc.index : slot.tool_calls.length;
        while (slot.tool_calls.length <= ti) slot.tool_calls.push({ id: '', type: 'function', function: { name: '', arguments: '' } });
        const tgt = slot.tool_calls[ti];
        if (tc.id) tgt.id = tc.id;
        if (tc.type) tgt.type = tc.type;
        const f = tc.function || {};
        if (typeof f.name === 'string' && f.name && !tgt.function.name) tgt.function.name = f.name;
        if (typeof f.arguments === 'string') tgt.function.arguments += f.arguments;
      }
    }
    if (ch.finish_reason) slot.finish_reason = ch.finish_reason;
  }
  if (!chunks) throw new Error(sawDone ? '只收到 [DONE]，没有任何数据块' : '没有任何可解析的 data 块');
  out.choices = [...byIndex.entries()].sort((a, b) => a[0] - b[0]).map(([i, slot]) => {
    const message = { role: slot.role || 'assistant', content: slot.content };
    if (slot.tool_calls.length) message.tool_calls = slot.tool_calls;
    return { index: i, message, finish_reason: slot.finish_reason };
  });
  if (!out.choices.length) out.choices.push({ index: 0, message: { role: 'assistant', content: '' }, finish_reason: 'stop' });
  return out;
}

function postJson(u, apiKey, params, timeoutMs, signal) {
  const body = JSON.stringify(params);
  return new Promise((resolve, reject) => {
    const isHttps = u.protocol === 'https:';
    const mod = isHttps ? require('https') : require('http');
    const req = mod.request({
      host: u.hostname,
      port: u.port || (isHttps ? 443 : 80),
      path: u.pathname,
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'Authorization': 'Bearer ' + (apiKey || ''),
        'Content-Length': Buffer.byteLength(body)
      }
    }, (res) => {
      let data = '';
      const ct = res.headers && res.headers['content-type'];   // 2026-11-30: SSE 兜底判断用
      res.on('data', (c) => data += c);
      res.on('end', () => {
        if (res.statusCode >= 400) {
          const err = new Error('LLM API ' + res.statusCode + ': ' + data.slice(0, 500));
          err.statusCode = res.statusCode;
          err.apiBody = data;
          return reject(err);
        }
        // 2026-11-30: 先按整包 JSON 解析（官方云的唯一路径，行为与本版之前完全一致）；
        // 只有解析失败且响应体/头看起来是 SSE 时才走兜底，所以能用的服务商一个字节都不受影响。
        try { resolve(JSON.parse(data)); return; } catch (e) { /* fall through to the SSE check below */ }
        const looksSse = /text\/event-stream/i.test(String(ct || '')) || /^\s*(data:|event:)/.test(String(data || ''));
        if (!looksSse) { reject(new Error('LLM 响应解析失败: ' + data.slice(0, 300))); return; }
        if (process.env.LLM_SSE_FALLBACK === '0') {
          reject(new Error('LLM 返回了 SSE 流（对面强制流式），但兜底解析已按 LLM_SSE_FALLBACK=0 关闭。原始前 300 字: ' + data.slice(0, 300)));
          return;
        }
        try { resolve(parseSseChatCompletion(data)); }
        catch (e2) { reject(new Error('LLM 返回了 SSE 流但解析失败（' + e2.message + '）。原始前 300 字: ' + data.slice(0, 300))); }
      });
    });
    req.on('error', (e) => reject(new Error('LLM 请求失败: ' + e.message)));
    req.setTimeout(timeoutMs || 60000, () => { req.destroy(); reject(new Error('LLM 超时 (' + (timeoutMs || 60000) + 'ms)')); });
    // 2026-08-07: 支持取消（AbortController）
    if (signal) {
      if (signal.aborted) { req.destroy(); reject(new Error('任务已取消')); return; }
      signal.addEventListener('abort', () => { req.destroy(); reject(new Error('任务已取消')); }, { once: true });
    }
    req.write(body);
    req.end();
  });
}

/**
 * 极简连通性 + 能力探测（面板「测试连接」按钮用，2026-11-06）。
 * 和 callLLM 的区别：只带一个 dummy 工具、只要求 16 token，便宜且快；
 * 但**带工具**是关键 —— 用户真正会撞的坑是"这个模型不带工具能力"，不带 tools 的探测测不出来。
 * @returns {{ok:boolean, endpoint:string, thinking:string|null, latencyMs:number, reply?:string, error?:string, hint?:string}}
 */
async function probeModel(cfg, onLog) {
  const t0 = Date.now();
  const done = (o) => Object.assign({ ok: false, endpoint: '', thinking: null, latencyMs: Date.now() - t0 }, o);
  if (!cfg || !cfg.baseUrl) return done({ error: '未配置服务商（baseUrl 为空）', hint: '在面板「选择模型」里选一家并保存' });
  if (!cfg.model) return done({ error: '未配置模型名', hint: '在面板里选一个模型并保存' });

  const baseUrl = String(cfg.baseUrl).replace(/\/+$/, '');
  let params = stripUnsupportedParams(cfg, cfg.model, {
    model: cfg.model,
    messages: [{ role: 'user', content: 'ping（只回 ok 两个字）' }],
    stream: false,   // 2026-11-30: 与对话同源，避免自建网关默认流式
    tools: [{ type: 'function', function: { name: 'ping_tool', description: 'health check, never call this', parameters: { type: 'object', properties: {} } } }],
    tool_choice: 'auto',
    temperature: 0.2,
    max_tokens: 64,
  });
  const think = buildThinkingParams(cfg, cfg.model, cfg.thinking);
  Object.assign(params, think.params);

  let endpoint = endpointFor(cfg, cfg.model);
  let heals = 0;
  const send = () => {
    if (endpoint === 'responses') {
      const body = RESP.buildRequest(params, {
        thinking: cfg.thinking,
        targetEfforts: ((matchThinking(cfg, cfg.model) || {}).efforts) || ['low', 'medium', 'high'],
      });
      return postJson(new URL(RESP.endpoint(baseUrl)), cfg.apiKey, body, 30000, null).then(RESP.toChatShape);
    }
    return postJson(new URL(baseUrl + '/chat/completions'), cfg.apiKey, params, 30000, null);
  };
  const attempt = () => send().catch((err) => {
    if (endpoint === 'chat' && heals < 2 && isResponsesRequired(err)) {
      heals += 1; endpoint = 'responses';
      try { if (onLog) onLog('[PROBE] ' + cfg.model + ' 要求 Responses API，切端点重试'); } catch (_) { /* best-effort */ }
      return attempt();
    }
    if (heals < 2 && isSamplingParamRejection(err)) {
      const { params: next, dropped } = dropSamplingParams(params);
      if (dropped.length) {
        heals += 1; params = next;
        try { if (onLog) onLog('[PROBE] ' + cfg.model + ' 拒绝 ' + dropped.join('/') + '，省略后重试'); } catch (_) { /* best-effort */ }
        return attempt();
      }
    }
    throw err;
  });

  try {
    const resp = await attempt();
    const msg = (resp.choices && resp.choices[0] && resp.choices[0].message) || {};
    return done({
      ok: true,
      endpoint,
      thinking: think.applied,
      reply: String(msg.content || '').slice(0, 60) || '(空回复)',
    });
  } catch (e) {
    const raw = String((e && e.apiBody) || (e && e.message) || e);
    return done({ endpoint, thinking: think.applied, error: String(e.message || e).slice(0, 300), hint: diagnoseLlmError(e) });
  }
}

/** 把服务端错误翻译成用户能照着做的动作（面板直接显示这段话） */
function diagnoseLlmError(err) {
  const msg = String((err && err.apiBody) || (err && err.message) || '');
  const status = err && err.statusCode;
  if (status === 401 || status === 403) return 'API Key 无效或没有该模型权限，请检查面板里填的 key';
  if (status === 404) return '模型名或 baseUrl 不对：确认模型 ID 拼写，以及 baseUrl 是否以 /v1 结尾';
  if (status === 429) return '触发限流或余额不足，稍后再试或检查账户额度';
  if (/model.{0,30}(not exist|not found|unknown|不存在)/i.test(msg)) return '服务商没有这个模型名，去面板点「拉取模型」看看有哪些可选';
  if (isResponsesRequired(err)) return '该模型必须走 Responses API，但切换后仍然失败：把这个错误原文反馈给我们';
  if (isSamplingParamRejection(err)) return '该模型不接受某个采样参数（已尝试省略仍失败）：把错误原文反馈给我们';
  if (/context length|too many tokens|maximum context/i.test(msg)) return '上下文超长：先「取消任务」再重新布置（或减少一次贴入的内容）';
  if (status >= 500) return '服务商侧故障，过几分钟再试';
  return '把这个错误原文反馈给我们';
}

/**
 * 单轮消息处理: 消息 → LLM 循环（工具调用 ≤ maxTurns）→ 最终回复文本
 * @param {object} cfg llm 配置段（provider/baseUrl/apiKey/model/smartModel/maxTurns/timeoutMs）
 * @param {Array} history 历史消息数组（[{role:'user'|'assistant', content}], 不含 system）
 * @param {string} text 用户本次输入
 * @returns {Promise<{reply:string, turns:number, calls:Array}>}
 */
let imageMsgIndex = -1; // 2026-08-12 M6: 图片注入消息索引(下一轮替换为文本, 防 base64 每轮重发)

// 2026-09-15 修复: 上下文体积估算——图片以固定权重计入（不再按 base64 真实长度计入）
// 背景: 旧实现用 JSON.stringify(messages).length 统计，把一次性 base64 图片(~650KB)当文本计入，
//       图片注入后下一轮直接撞 CTX_MAX 硬停（实测：499KB PNG → 655KB > 250KB → 视觉功能从未生效）。
// 现在: ① 图片按固定权重计（不撑爆统计）；② 单图体积由 file-tools 的 MAX_IMAGE_B64 约束；③ 文本/工具结果膨胀照常拦截。
const IMG_PART_WEIGHT = 2000; // 单个图片 part 的估算权重(字符)
function estimateMessagesBytes(messages) {
  let n = 0;
  for (const m of messages || []) {
    if (!m) continue;
    const c = m.content;
    if (typeof c === 'string') n += c.length + 24;
    else if (Array.isArray(c)) {
      for (const part of c) {
        if (!part) continue;
        if (part.type === 'image_url') n += IMG_PART_WEIGHT;
        else n += String(part.text || '').length + 24;
      }
    }
    if (m.tool_calls) { try { n += JSON.stringify(m.tool_calls).length; } catch (_) {
        /* best-effort: byte estimate only; a non-serialisable entry is skipped */
      } }
  }
  return n;
}

async function handleMessage(cfg, history, text, snapshot, onProgress, signal, planNote, onLog) {
  let ctxWarn60 = false, ctxWarn80 = false; // 2026-08-12: 上下文分级预警(60%/80%)
  // 2026-09-15: 代理侧诊断出口（relay 传入 log()）——工具配对/空回复等异常落 relay.log，便于定位
  const logFn = (m) => { try { if (onLog) onLog(String(m).slice(0, 500)); } catch (_) {
    /* by design: the diagnostic channel must never break the agent run */
  } };
  let compacted = false;   // 2026-08-14: 上下文压缩只做一次
  const CTX_MAX = getLimits().ctxMaxBytes; // 上下文硬上限（config.json limits.ctxMaxBytes 可调，默认 250000）
  // 2026-08-10: 轮数可配（面板设置口子）: 默认 20；0/负数 = 无限模式（配无进展检测+15轮进度推送护栏）
  const rawTurns = Number(cfg.maxTurns);
  const unlimited = Number.isFinite(rawTurns) && rawTurns <= 0;
  const maxTurns = unlimited ? Infinity : (Number.isFinite(rawTurns) && rawTurns > 0 ? rawTurns : 20);
  const NO_PROGRESS_LIMIT = unlimited ? 5 : 6;  // 无限模式收紧防空转（防磨洋工烧钱）；2026-08-13 4→5（4 轮太激进，AI 调查中也被截断）
  // 2026-10-13 M1: 记忆改为「纯索引注入」——只注节索引(≤300字)，全文按需 readMemory（治"记忆被砍废"）
  const mIdx = loadMemoryIndex();
  const mSection = mIdx ? '\n\n🧠 长期记忆索引（要某节全文用 readMemory）：\n' + mIdx : '';
  // 2026-10-13 M5: 用户知识库索引（规范/规则；检索用 searchKnowledge）
  const uIdx = loadUserKbIndex();
  // 2026-12-11: 索引过期标记 —— 源文件变了但索引没重建时，提示 AI 可主动重建
  let uStaleNote = '';
  try {
    const st = kb.getStatus();
    if (uIdx && st && st.stale) {
      const when = st.indexedAt ? new Date(st.indexedAt).toISOString().slice(0, 16).replace('T', ' ') : '未知';
      uStaleNote = '\n⚠ 用户知识库索引可能过期（' + (st.changedSources || 0) + ' 个源有变化，上次索引 ' + when + ' UTC）——若要引用最新内容，请先调用 ingestKnowledge 重建索引。';
    }
  } catch (_) { /* 状态不可用不影响对话 */ }
  const uSection = uIdx ? '\n\n📗 用户知识库索引（主题树：源 → 文件 → 章节；取条款用 searchKnowledge，整理用 ingestKnowledge，取全文用 readFile）：\n' + uIdx + uStaleNote : '';
  const kIdx = loadKnowledgeIndex();
  const kSection = kIdx ? '\n\n📚 知识库索引（复杂任务先 readKnowledge 取全文）：\n' + kIdx : '';
  // 2026-08-07: 选中集快照注入（任务全程用固化快照，勿中途重新 getSelection；跨图缓存含完整几何）
  let snapSection = '';
  if (snapshot && ((snapshot.handles && snapshot.handles.length > 0) || (snapshot.entities && snapshot.entities.length > 0))) {
    let geom = '';
    if (snapshot.entities && snapshot.entities.length > 0) {
      const brief = snapshot.entities.map(e => {
        if (!e) return '';
        const pos = (e.x !== undefined) ? ('@' + Number(e.x).toFixed(1) + ',' + Number(e.y).toFixed(1)) : '';
        const txt = e.text ? (' "' + String(e.text).slice(0, 20) + '"') : '';
        return (e.type || '') + pos + txt;
      }).filter(Boolean);
      geom = '\n完整几何（已缓存，跨图纸可直接重建）：' + brief.slice(0, 30).join('; ') + (brief.length > 30 ? ' …共' + brief.length + '个' : '');
    }
    // 2026-11-14: 快照注入加硬上限 —— 选 4 万条线时 handles.join 会把上下文顶到 129%（实测 314KB）。
    const SNAP_HANDLE_MAX = 80;
    const allHandles = snapshot.handles || [];
    const shownHandles = allHandles.slice(0, SNAP_HANDLE_MAX);
    const handlesText = shownHandles.join(', ') + (allHandles.length > SNAP_HANDLE_MAX
      ? ' …共 ' + allHandles.length + ' 个（只列前 ' + SNAP_HANDLE_MAX + ' 个；要全部用 getSelectionDetail 或 getEntitiesInfo{handles} 分页取，别让面板一次塞满）'
      : '');
    snapSection = '\n\n📌 选中集快照（发送时固化，含跨图纸缓存）：\n文档: ' + snapshot.docName + (snapshot.fromCache ? '（缓存，来自上次选中，用户已切图）' : '') +
      '\nhandles: ' + handlesText + geom +
        '\n规则：任务全程用快照 handle/几何，不要中途重新 getSelection（可能已变）；用户要"复制到另一张图/跨图纸/粘贴到"时：基于快照几何数据，先告知用户"已获取几何，请切到目标图后回复继续"，切图后用创建方法重建——不要在旧图复制；如当前文档与快照文档不一致，先说明。';
  }
  // 2026-08-17: 项目上下文——读 config.json project（用户显式声明，空=全局）；注入 system 让 AI 感知 + 项目级数据落 projects/<名>/
  let projectName = '';
  let uiLocale = '';
  try {
    const cfgPath = path.join(__dirname, '..', 'config.json');
    if (fs.existsSync(cfgPath)) {
      const cj = JSON.parse(fs.readFileSync(cfgPath, 'utf8'));
      if (cj && typeof cj.project === 'string') projectName = cj.project.trim();
      uiLocale = resolveLocale();   // 2026-10-16: auto/空 → 跟随系统（原先直接用原始值 → 'auto' 落到“无语言注记”）
    }
  } catch (e) { console.error('[CFG] 读取 config.json 项目名失败（提示词将不含项目上下文）: ' + e.message); }   // 2026-10-10 B8: 不再静默
  const projRoot = path.join(__dirname, '..', 'exchange', 'projects', projectName);
  const projWork = path.join(projRoot, 'agent-work');
  const projSection = projectName
    ? '\n\n📁 当前项目（用户声明）: ' + projectName + '\n- 项目根目录（绝对路径）: ' + projRoot + '\n- 你的文件工作区（writeFile/deleteFile 实际落盘位置，绝对路径）: ' + projWork + '\n- 用户文件可能也在项目根下（图纸等），用 listDir 查看项目根目录了解全貌\n- 选择缓存/临时文件/任务计划按项目隔离；全局记忆/知识库不受影响；跨项目任务需用户确认'
    : '';
    const workDir = getAgentWorkDir();
  activePlan = loadPlanFile(projectName);   // 2026-10-13 M4: 按当前项目恢复任务计划（切项目不串、重启可续）
  // 2026-11-13: 上次任务的压缩检查点（>24h 或计划已清则忽略）—— relay 重启后靠它续接
  // 2026-11-14 v1.17: 项目记忆注入 —— L0 铁规全文 + L1 事实标题 + L2 坑表计数
  //   旧实现只有全局记忆的 ≤300 字标题索引，铁规正文永远进不了上下文（实测整轮没人读 readMemory）。
  let pmSection = '';
  try { if (projectName) pmSection = projectMemory.buildInjection(projectName); } catch (e) { console.error("[PM] 项目记忆注入失败: " + e.message); }
  const lastCheckpoint = loadCheckpoint(projectName);
  const cpSection = lastCheckpoint
    ? '\n\n🧷 上次任务检查点（' + String(lastCheckpoint.at || '').slice(0, 16).replace('T', ' ') + ' 自动生成；仅在续接旧任务时参考，与本条消息无关就忽略）：\n' + String(lastCheckpoint.summary || '')
    : '';
  // 2026-10-19: 不按配置"强推"回复语言——语言跟随用户；配置只作"没有用户消息时"的默认
  const uiLangLabel = uiLocale.startsWith('en') ? '英文（English）' : '中文（Chinese）';
  const langNote = '';
  // 2026-10-15: locale=en 时用英文系统提示（此前 system-prompt-en.js 是死文件，从未接入）
  const baseSystemPrompt = uiLocale.startsWith('en') ? require('./system-prompt-en.js') : SYSTEM_PROMPT;
  const sysPrompt = baseSystemPrompt.replaceAll('{{WORKDIR}}', workDir).replaceAll('{{PROJDIR}}', path.dirname(workDir)).replaceAll('{{UI_LANG}}', uiLangLabel) + '\n\n' + mSection + uSection + kSection + snapSection + projSection + pmSection + langNote + (activePlan ? '\n\n⚠️ 当前任务计划（每完成一步用 updatePlan 更新；新任务 createPlan 自动覆盖旧计划）：\n' + planToString(activePlan) : '') + cpSection + (planNote || '');

  const messages = [
    { role: 'system', content: sysPrompt },
    ...renderHistory(history),
    { role: 'user', content: text }
  ];

  // 模型分流: 复杂任务且配置了 smartModel 且与默认不同 → 用强模型
  const useSmart = !!(cfg.smartModel && cfg.smartModel !== cfg.model && isComplexTask(text, messages));
  const activeModel = useSmart ? cfg.smartModel : (cfg.model || '');   // 2026-10-29: no vendor default; callLLM rejects an empty model

  const calls = [];
  const failTracker = new FailTracker();   // 2026-11-14: 见 block-policy.js（原 failCount + blockedMethods 已移除：同方法错 2 次不区分原因就封锁，实测把可修的参数错也封了）
  let turns = 0;
  let lastSuccessTurn = 0;   // 2026-08-08: 最近一次成功工具调用轮次（无进展检测）
  let warned = false;            // 轮次预警只触发一次
  let emptyRetried = false;      // 2026-09-15: 空回复只补一次，防死循环

  while (turns < maxTurns) {
    turns++;
    // 2026-08-12 M5: messages 体积上限——防无限模式几十轮后请求体爆炸(CTX_MAX=250KB 强制收尾)
    const messagesBytes = estimateMessagesBytes(messages); // 2026-09-15: 改用估算函数(图片固定权重)
    // 2026-08-14: 上下文压缩——超过 55% 预算且轮次足够时, 把早期对话摘要成检查点(防膨胀→超时)
    if (!compacted && turns >= 4 && messagesBytes > CTX_MAX * 0.55) {
      const newMsgs = await compactMessages(cfg, messages, signal);
      if (newMsgs && newMsgs.length < messages.length) {
        messages.length = 0;
        persistCompactionCheckpoint(projectName, newMsgs, turns, messagesBytes, activePlan);
        messages.push(...newMsgs);
        compacted = true;
        imageMsgIndex = -1;   // 图片消息可能已被摘要, 重置索引
        if (onProgress) {
          try { onProgress({ text: "?? 上下文已压缩（早期对话摘要为检查点，继续执行）" }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); }
        }
      }
    }
    // 2026-08-12: 上下文分级预警——提前告知用户, 避免硬停(60% 提醒 / 80% 强烈建议取消)
    if (messagesBytes > CTX_MAX * 0.8 && !ctxWarn80 && onProgress) {
      ctxWarn80 = true;
      try { onProgress({ text: '⚠️ 上下文已达 ' + Math.round(messagesBytes / 1024) + 'KB(' + Math.round(messagesBytes / CTX_MAX * 100) + '%), 即将超限——建议点「取消任务」后重新布置' }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); }
      messages.push({ role: 'system', content: '⚠️ 上下文即将超限(' + Math.round(messagesBytes / 1024) + 'KB/' + Math.round(CTX_MAX / 1024) + 'KB)。请立即收尾: 总结已完成内容, 不要开始新步骤。' });
    } else if (messagesBytes > CTX_MAX * 0.6 && !ctxWarn60 && onProgress) {
      ctxWarn60 = true;
      try { onProgress({ text: 'ℹ️ 上下文 ' + Math.round(messagesBytes / 1024) + 'KB(' + Math.round(messagesBytes / CTX_MAX * 100) + '%), 若需布置新任务建议先取消当前任务' }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); }
      messages.push({ role: 'system', content: 'ℹ️ 上下文已用 ' + Math.round(messagesBytes / 1024) + 'KB(60%+)。若任务接近完成请收尾; 若用户有新任务需求, 引导用户先取消当前任务。' });
    }
    if (messagesBytes > CTX_MAX) {
      // 2026-10-13 P1: 触顶不再直接停——先抢救：(a) 外溢最大的 tool 结果(不丢内容) → (b) 压缩历史 → 仍超才停
      if (spillLargestToolMsg(messages, logFn)) messagesBytes = estimateMessagesBytes(messages);
      if (messagesBytes > CTX_MAX && !compacted) {
        const newMsgs = await compactMessages(cfg, messages, signal);
        if (newMsgs && newMsgs.length < messages.length) {
          messages.length = 0;
          persistCompactionCheckpoint(projectName, newMsgs, turns, messagesBytes, activePlan);
          messages.push(...newMsgs);
          compacted = true;
          imageMsgIndex = -1;
          messagesBytes = estimateMessagesBytes(messages);
          if (onProgress) { try { onProgress({ text: 'ℹ️ 上下文超限→已压缩早期对话，继续执行' }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); } }
        }
      }
      if (messagesBytes > CTX_MAX) {
        return { reply: '⚠️ 工具循环上下文已超限（' + Math.round(messagesBytes / 1024) + 'KB，上限 ' + Math.round(CTX_MAX / 1024) + 'KB），已停止。已尝试：外溢大结果 → 压缩历史（仍不足）。建议把大任务拆分成小步骤, 或取消后重新布置。' + (activePlan ? '\n\n⚠️ 当前计划进度：\n' + planToString(activePlan) : ''), turns, calls };
      }
    }
    // 2026-08-08: 无进展检测——连续 N 轮无成功工具调用 → 停（防空转烧轮次，替代撞线焦虑）；无限模式收紧到 4 轮
    if (turns > 2 && turns - lastSuccessTurn >= NO_PROGRESS_LIMIT) {
      // 2026-08-13: 停止时保留 AI 最后的实质汇报（不覆盖成纯停止消息）——用户能看到 AI 卡在哪/在做什么
      let lastAi = '';
      for (let i = messages.length - 1; i >= 0; i--) {
        const m = messages[i];
        if (m.role === 'assistant' && typeof m.content === 'string' && m.content.trim()) { lastAi = m.content.trim(); break; }
      }
      const tail = lastAi ? '\n\n--- AI 最后汇报 ---\n' : '';
      const noProgressPlan = activePlan ? '\n\n⚠️ 当前计划进度：\n' + planToString(activePlan) + '\n\n请基于计划状态决定继续或调整方式。' : '';
      return { reply: (lastAi ? lastAi + tail : '') + '⚠️ 连续 ' + (turns - lastSuccessTurn) + ' 轮无成功进展，已停止（避免空转）。请检查图纸/数据状态，或换一种方式重试。' + noProgressPlan, turns, calls };
    }
    // 2026-08-07: 取消检查（面板取消任务 → abort → 立即停）
    if (signal && signal.aborted) {
      return { reply: '', turns, calls, cancelled: true };
    }
    // 2026-08-07: 8 轮中途预警——若在逐个处理数据，强制改批量（不靠 AI 自觉）
    if (turns === 8) {
      messages.push({ role: 'system', content: '⚠️ 已 ' + turns + ' 轮。若仍在逐个处理数据（每次只处理少量对象），立即改用批量方法（复数方法/数组参数）或文件通道（如 addSurfacePointsFromFile）；数据量大优先文件通道。若接近完成则收尾。' });
    }
    // 2026-08-07: 剩 3 轮时注入预警，让 LLM 提前准备自然语言总结（撞线汇报不再是一串方法名）
    if (!warned && turns >= maxTurns - 3) {
      warned = true;
      messages.push({ role: 'system', content: '⚠️ 还剩 ' + (maxTurns - turns) + ' 轮。若任务未完成，本轮回复请用自然语言总结：已完成什么、还差什么、需要用户做什么（禁止列方法名）' });
    }
    // 2026-08-10: 无限模式每 15 轮兑底推送（LLM content 为空时用户也知道还在跑）
    if (unlimited && turns % 15 === 0 && onProgress) {
      try { onProgress({ text: '持续执行中（第 ' + turns + ' 轮）…' }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); }
    }
    let resp;
    try {
      resp = await callLLM(cfg, messages, cfg.timeoutMs || 120000, activeModel, signal, logFn);
    } catch (e) {
      // 2026-09-15: API 400（tool_calls 配对类）时把消息结构快照落日志——只记角色与 id，不记内容
      try {
        const trace = messages.map((m, k) => k + ":" + m.role +
          (m.tool_calls ? "{tc:" + m.tool_calls.map(t => t.id).join(",") + "}" : "") +
          (m.tool_call_id ? "{id:" + m.tool_call_id + "}" : "")).join(" | ");
        logFn("[CTX-TRACE] " + String(e.message).slice(0, 160) + " || " + trace);
      } catch (e2) {
        /* best-effort: the CTX-TRACE diagnostic must not hide the original error */
      }
      throw e;
    }
    const msg = resp.choices && resp.choices[0] && resp.choices[0].message;
    if (!msg) throw new Error('LLM 无返回消息: ' + JSON.stringify(resp).slice(0, 300));
    // 2026-08-08: progress 优先 LLM 的 content（真实意图叙述），工具名只兜底
    if (onProgress && msg.content && msg.content.trim()) {
      try { onProgress({ text: msg.content.trim().slice(0, 80) }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); }
    }
    // 2026-09-15 修复: 图片"用后即换"——本次 callLLM 已把图片交给模型, 拿到响应后立刻替换为文本占位
    // （旧实现放在 callLLM 之前 → 图片永远到不了模型; 且体积统计先于替换 → 撞 CTX_MAX 硬停。两坑同修）
    if (imageMsgIndex >= 0 && imageMsgIndex < messages.length && messages[imageMsgIndex] && Array.isArray(messages[imageMsgIndex].content)) {
      const imgPath = (messages[imageMsgIndex].content[0] && messages[imageMsgIndex].content[0].text || '').replace('（系统注入：以下图片为用户要求查看的文件 ', '').replace('，请基于图片内容继续任务）', '');
      messages[imageMsgIndex] = { role: 'user', content: '（图片已查看: ' + imgPath + '——为节省上下文, 后续轮次不再附图片数据, 请基于已获取的信息继续）' };
      imageMsgIndex = -1;
    }

    // 有工具调用 → 执行
    if (msg.tool_calls && msg.tool_calls.length > 0) {
      messages.push(msg); // assistant 的 tool_calls 消息
      // 2026-09-15: 图片 user 消息必须排在本次所有 tool 结果之后——插在工具组中间会被 API 判为
      // "An assistant message with 'tool_calls' must be followed by tool messages" → 整轮 400 失败（实测复现）
      let pendingImageMsg = null;
      for (const tc of msg.tool_calls) {
        if (tc.type !== 'function') {
          // 2026-09-15: 不能静默跳过——每个 tool_call 必须有对应 tool 消息，否则下一轮请求会被 API 400 拒绝
          //（"An assistant message with 'tool_calls' must be followed by tool messages..."）
          messages.push({ role: 'tool', tool_call_id: tc.id, content: '不支持的工具调用类型（type=' + String(tc.type) + '），已忽略，请改用标准 function 调用。' });
          logFn('[TOOLCALL] 非 function 类型已占位: ' + JSON.stringify(tc).slice(0, 200));
          continue;
        }
        const fn = tc.function;
        let resultText;
        if (fn.name === 'readImage') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: fn.name, params: args });
          try {
            if (args.resize || args.crop) {
              // 2026-10-13 P2: 压缩/裁剪 = 有损/局部处理，**由用户选择触发** → 走插件 GDI+（任意格式），彩色重编码
              const rp = { path: args.path };
              if (args.resize && args.resize.maxSide) rp.maxSide = args.resize.maxSide;
              if (args.crop) rp.crop = args.crop;
              if (args.quality) rp.quality = args.quality;
              if (args.format) rp.format = args.format;
              rp.maxResultBytes = 0;   // 2026-10-13: 图片 base64 必须原样返回——禁插件侧 ResultSummarizer 截断（否则图坏）
              const pr = await cadCall('exportImageView', rp, 30000, signal);
              const res = (pr && !pr.error && pr.result) ? pr.result : null;
              if (!res) throw new Error('exportImageView 无返回' + (pr && pr.error ? ('：' + (pr.error.message || pr.error.code)) : '（插件可能未加载新版本，需重启 CAD）'));
              const _L = getLimits();
              if (res.base64 && res.base64.length > _L.imageMaxB64) throw new Error('处理后的图片仍过大（' + (res.base64.length / 1024 / 1024).toFixed(1) + 'MB > ' + (_L.imageMaxB64 / 1024 / 1024).toFixed(1) + 'MB）：请缩小 crop 区域或加 resize:{maxSide:1600}');
              messages.push({ role: 'tool', tool_call_id: tc.id, content: JSON.stringify({ path: args.path, mime: res.mime, width: res.width, height: res.height, resized: !!res.scaled, cropped: !!res.cropped, note: '图片' + (res.cropped ? '（已裁剪）' : '') + (res.scaled ? '（已缩放，有损）' : '') + '，已附加到下一轮消息供查看' }) });
              pendingImageMsg = {
                role: 'user',
                content: [
                  { type: 'text', text: '（系统注入：以下为用户选择处理的图片 ' + args.path + (res.scaled ? '（已缩放到 ' + res.width + '×' + res.height + '，细节可能丢失）' : '') + '，请基于图片内容继续任务）' },
                  { type: 'image_url', image_url: { url: 'data:' + res.mime + ';base64,' + res.base64 } }
                ]
              };
            } else {
              const img = readImage(args);
              if (img && img.needsDecision) {
                // 超限且用户未选择 → 把选项/路径交给模型，由模型问用户（不自动降损）
                messages.push({ role: 'tool', tool_call_id: tc.id, content: JSON.stringify(img) });
              } else {
                messages.push({ role: 'tool', tool_call_id: tc.id, content: JSON.stringify({ path: img.path, size: img.size, mime: img.mime, note: '图片已读取，已附加到下一轮消息供查看' }) });
                // 2026-09-15: 先暂存，等本轮所有 tool 消息都入列后再追加（否则顺序错误 → API 400）
                pendingImageMsg = {
                  role: 'user',
                  content: [
                    { type: 'text', text: '（系统注入：以下图片为用户要求查看的文件 ' + img.path + '，请基于图片内容继续任务）' },
                    { type: 'image_url', image_url: { url: 'data:' + img.mime + ';base64,' + img.base64 } }
                  ]
                };
              }
            }
            lastSuccessTurn = turns;   // 2026-10-13: 读图成功（含裁剪/压缩）也算“有进展”
          } catch (e) {
            messages.push({ role: 'tool', tool_call_id: tc.id, content: '读取图片失败: ' + e.message });
          }
          continue;
        }
        if (fn.name === 'readFile' || fn.name === 'writeFile' || fn.name === 'listDir' || fn.name === 'deleteFile' || fn.name === 'queryFile' || fn.name === 'mkdir' || fn.name === 'copyFile' || fn.name === 'moveFile' || fn.name === 'convertPoints') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: fn.name, params: args });
          try {
            const r = fn.name === 'readFile' ? readFile(args)
              : fn.name === 'queryFile' ? queryFile(args)
              : fn.name === 'listDir' ? listDir(args)
              : fn.name === 'deleteFile' ? deleteFile(args)
              : fn.name === 'mkdir' ? mkdir(args)
              : fn.name === 'copyFile' ? copyFile(args)
              : fn.name === 'moveFile' ? moveFile(args)
              : fn.name === 'convertPoints' ? convertPoints(args)
              : writeFile(args);
            resultText = JSON.stringify(r);   // 2026-10-13 P0: 过大结果改由 spillIfLarge 外溢（原 4000 字静默截断已移除）
            lastSuccessTurn = turns;   // 2026-10-13: 文件类工具成功也算“有进展”（原只算 cadCall → 读图/读文件被误判无进展而停）
          } catch (e) {
            resultText = '文件操作被拒绝: ' + e.message;
          }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'traceImage') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: fn.name, params: args });
          try {
            const r = await traceImage(args);      // draw=true 时内部会循环落地（异步）
            resultText = JSON.stringify(r);
          } catch (e) {
            resultText = '描摹失败: ' + e.message + '（PNG/BMP/JPEG/GIF/TIFF/WEBP 都支持——按错误本身排查，不要默认改格式）';
          }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'createPlan' || fn.name === 'updatePlan' || fn.name === 'getPlan') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: fn.name, params: args });
          if (fn.name === 'createPlan') {
            const steps = Array.isArray(args.steps) ? args.steps.map(s => String(s).slice(0, 80)).slice(0, 10) : [];
            if (steps.length === 0) resultText = '计划步骤为空，请提供 steps 数组（≤10 步）';
            else {
              const prev = activePlan;
              const prevFinished = !!prev && prev.steps.every(x => x.status === 'done' || x.status === 'failed');
              activePlan = { goal: String(args.goal || '').slice(0, 120), steps: steps.map(t => ({ text: t, status: 'pending' })), updatedAt: new Date().toISOString() };
              if (prev && prevFinished) { pendingNewTask = true; clearCheckpoint(projectName); }   // 2026-11-13: 新任务边界 → 旧检查点作废
              savePlanFile(projectName);   // 2026-10-13 M4: 持久化（按项目）
              resultText = '计划已创建（' + steps.length + ' 步）。每完成一步用 updatePlan 更新状态。\n' + planToString(activePlan);
            }
          } else if (fn.name === 'updatePlan') {
            if (!activePlan) resultText = '当前无计划，请先 createPlan';
            else {
              const idx = Number(args.index);
              const st = String(args.status || '');
              if (!Number.isInteger(idx) || idx < 0 || idx >= activePlan.steps.length) resultText = 'index 越界（0~' + (activePlan.steps.length - 1) + '）';
              else if (!['pending', 'doing', 'done', 'failed'].includes(st)) resultText = 'status 必须是 pending/doing/done/failed';
              else {
                activePlan.steps[idx].status = st;
                if (args.note) activePlan.steps[idx].note = String(args.note).slice(0, 100);
                activePlan.updatedAt = new Date().toISOString();
                savePlanFile(projectName);   // 2026-10-13 M4
                resultText = '已更新：\n' + planToString(activePlan);
              }
            }
          } else {
            resultText = activePlan ? planToString(activePlan) : '当前无计划（简单任务可不建计划）';
          }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'readMemory' || fn.name === 'writeMemory' || fn.name === 'revertMemory' || fn.name === 'readKnowledge') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: fn.name, params: args });
          if (fn.name === 'readMemory') {
            resultText = JSON.stringify({ memory: loadMemory() || '（空）' });
          } else if (fn.name === 'writeMemory') {
            resultText = JSON.stringify(saveMemory(args.content || ''));
          } else if (fn.name === 'revertMemory') {
            resultText = JSON.stringify(revertMemory());
          } else {
            resultText = JSON.stringify({ knowledge: loadKnowledge() || '（空）' });
          }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'ingestKnowledge' || fn.name === 'searchKnowledge') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: fn.name, params: args });
          try {
            if (fn.name === 'ingestKnowledge') resultText = JSON.stringify(await ingestUserKnowledge(signal));
            else resultText = JSON.stringify(searchUserKnowledge(args));
          } catch (e) { resultText = '知识库操作失败: ' + e.message; }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'projectMemory') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: 'projectMemory:' + (args.action || ''), params: args });
          try {
            if (!projectName) throw new Error('当前未声明项目（config.json 无 project 字段），项目记忆不可用');
            if (args.action === 'list') {
              resultText = JSON.stringify({ entries: projectMemory.live(projectName) });
            } else if (args.action === 'search') {
              resultText = JSON.stringify({ hits: projectMemory.search(projectName, args.query || "", { limit: 10 }) });
            } else if (args.action === 'add') {
              resultText = JSON.stringify({ added: projectMemory.add(projectName, args) });
            } else if (args.action === 'supersede') {
              resultText = JSON.stringify(projectMemory.supersede(projectName, args.id, args));
            } else {
              throw new Error('未知 action: ' + args.action);
            }
          } catch (e) { resultText = '项目记忆操作失败: ' + e.message; }
          if (!/操作失败/.test(resultText)) lastSuccessTurn = turns;
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'findRecipes') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: 'findRecipes', params: { query: String(args.query || '').slice(0, 80), limit: args.limit || null } });
          try {
            const res = recipeIndex.search(projectName, args.query || '', { limit: args.limit });
            resultText = JSON.stringify(res);
            if (res.hits && res.hits.length) lastSuccessTurn = turns;
          } catch (e) { resultText = '配方检索失败: ' + e.message; }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'mcpCall') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          const tool = args.tool || '';
          // 2026-08-14 P1-3: mcpCall 白名单硬拦截（不经 HTTP）
          if (!MCPCALL_ALLOW.has(tool)) {
            calls.push({ method: 'mcpCall:' + tool, blocked: true });
            const bm = '?? 工具 ' + tool + ' 不在 mcpCall 白名单，已拒绝。mcpCall 仅限只读/文档/标准/工作流向导类（' + [...MCPCALL_ALLOW].slice(0, 6).join('/') + ' 等）。原子操作请用 cadCall。';
            messages.push({ role: 'tool', tool_call_id: tc.id, content: bm });
            continue;
          }
          const params = args.parameters || {};
          calls.push({ method: 'mcpCall:' + tool, params });
          const mcpT0 = Date.now();
          let mcpOk = true;
          let mcpErr = '';
          emitToolEvent(onProgress, { phase: 'start', id: tc.id, method: tool, via: 'mcp', paramsKeys: Object.keys(params || {}).slice(0, 8) });
          try {
            const mr = await mcpCall(tool, params, 30000, signal);
            resultText = formatResult(mr);
            if (mr && mr.error) { mcpOk = false; mcpErr = String(mr.error.code || mr.error); }
            // 2026-11-13: 查文档/能力清单成功也算「有进展」——原来只算 readImage/文件/cadCall，
            // 于是 AI 连续 5 轮研究（civil3d_docs→help→list_capabilities）就被无进展检测杀掉。
            else lastSuccessTurn = turns;
          } catch (e) {
            resultText = 'MCP 调用异常: ' + e.message + '（如 MCP 服务器未运行或工具需插件在线。原子操作应走 cadCall）';
            mcpOk = false;
            mcpErr = 'BRIDGE_EXCEPTION';
          }
          emitToolEvent(onProgress, { phase: 'end', id: tc.id, method: tool, via: 'mcp', ms: Date.now() - mcpT0, ok: mcpOk, errCode: mcpErr, bytes: resultText.length });
          {
            const c = calls[calls.length - 1];
            if (c) Object.assign(c, { ok: mcpOk, errCode: mcpErr, errMsg: mcpOk ? '' : String(resultText || '').slice(0, 400), ms: Date.now() - mcpT0, bytes: resultText.length });
          }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'calc') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = {}; }
          calls.push({ method: 'calc', params: { codeChars: String(args.code || '').length, timeoutMs: args.timeoutMs || null } });
          const _t0 = Date.now();
          const projRootAbs = projectName ? projRoot : path.join(__dirname, "..");
          const workAbs = projectName ? projWork : path.join(__dirname, "..", "exchange", "agent-work");
          let calcRes;
          try {
            calcRes = await runCalc({ code: args.code, projectRoot: projRootAbs, workDir: workAbs, timeoutMs: args.timeoutMs, maxOutputChars: args.maxOutputChars });
          } catch (e) { calcRes = { ok: false, error: e.message, result: "", logs: [], writes: [], ms: Date.now() - _t0 }; }
          const lines = [];
          if (calcRes.ok) lines.push("✅ calc 完成（" + calcRes.ms + " ms）：");
          else lines.push("❌ calc 失败（" + calcRes.ms + " ms）：" + (calcRes.error || "未知错误"));
          if (calcRes.result) lines.push(calcRes.result);
          if (calcRes.logs && calcRes.logs.length) lines.push("— 输出 —\n" + calcRes.logs.join("\n"));
          if (calcRes.writes && calcRes.writes.length) lines.push("— 写盘 —\n" + calcRes.writes.join("\n"));
          if (calcRes.softLimit) lines.push("（提示：" + calcRes.softLimit + "，文件隔离由沙箱上下文兜底）");
          resultText = lines.join("\n");
          // 2026-11-14: calc 成功 = 有进展。原来只有 cadCall/mcpCall 更新 lastSuccessTurn，
          //   连着算几轮就被「连续 5 轮无成功进展」误杀 —— 与 11-13 的 mcpCall bug 同款。
          if (calcRes.ok) lastSuccessTurn = turns;
          { const c = calls[calls.length - 1]; if (c) Object.assign(c, { ok: !!calcRes.ok, errCode: calcRes.ok ? "" : "CALC_ERROR", errMsg: calcRes.ok ? "" : String(calcRes.error || "").slice(0, 300), ms: calcRes.ms, bytes: resultText.length }); }
          messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
          continue;
        }
        if (fn.name === 'cadCall') {
          let args = {};
          try { args = JSON.parse(fn.arguments || '{}'); } catch (_) { args = { method: String(fn.arguments || '').slice(0, 100) }; }
          const method = args.method || '';
          const params = args.params || {};
          if (failTracker.isBlocked(method)) {
            calls.push({ method, params, blocked: true });
            messages.push({ role: 'tool', tool_call_id: tc.id, content: failTracker.blockedMessage(method) });
            continue;
          }
          calls.push({ method, params });
          const toolT0 = Date.now();
          let toolOk = true;
          let toolErr = '';
          let resFp = '';            // 结果指纹在 try 里算（pluginResp 是块级变量）
          let resHandles = [];       // P2.3: 本步产出的句柄（回放重映射靠它）
          let pluginResp = null;     // 2026-12-09: evidenceOut 在 try 之后要用它 —— 原来只在 try 里 let，出来就 ReferenceError
          emitToolEvent(onProgress, { phase: 'start', id: tc.id, method, via: 'tcp', paramsKeys: Object.keys(params || {}).slice(0, 8) });
          if (onProgress) { try { onProgress({ text: describeCall({ method }) }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); } }
          try {
            // 2026-12-04: 大图 open/save 实测 40~60s（52 MB / 31 段廊道），30s 上限会把"做成了"报成失败
            const LONG_METHODS = new Set(['openDrawing', 'newDrawing', 'saveDrawing', 'createSurfaceFromDem', 'publishSheetPdf', 'exportToDwg']);
            const callTimeoutMs = LONG_METHODS.has(method) ? 300000 : 30000;
            pluginResp = await cadCall(method, params, callTimeoutMs, signal);
            // 2026-08-19 方案3④: job 自动轮询——插件返回 jobId 且 state=running → relay 代 AI 轮询到完成，AI 无感
            // 2026-08-19 方案3④: JOB_RUNNING（后台任务占用命令上下文）→ 自动等待 8s 重试一次（不烧 AI 轮次）
            if (pluginResp && !pluginResp.error && pluginResp.result && pluginResp.result.jobId) {
              const jid = pluginResp.result.jobId;
              const jobTimeoutMs = 300000; // 最多等 5 分钟
              const pollStart = Date.now();
              if (onProgress) { try { onProgress({ text: '⏳ 后台任务已排队(jobId=' + String(jid).slice(0, 8) + ')，自动等待完成…' }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); } }
              let pollFailures = 0;
              while (Date.now() - pollStart < jobTimeoutMs) {
                if (signal && signal.aborted) break;
                await new Promise(r => setTimeout(r, 5000));
                const st = await cadCall('getJobStatus', { jobId: jid }, 30000, signal);
                const stRes = st && !st.error && st.result ? st.result : null;
                if (!stRes) {
                  // 2026-12-04: 单次查不到 ≠ 任务失败。Rebuild 占着 CAD UI 线程时，连 getCivil3DHealth
                  //   都要等 12.4s（实测），15s 超时会误判；原来直接 break，AI 拿到 "running" 容易当成没做而重发。
                  pollFailures++;
                  if (pollFailures >= 3) break;
                  continue;
                }
                pollFailures = 0;
                if (stRes.state === 'completed') {
                  pluginResp = { jsonrpc: '2.0', id: 1, result: stRes.result ?? { jobId: jid, state: 'completed' } };
                  break;
                }
                if (stRes.state === 'failed' || stRes.state === 'cancelled') {
                  pluginResp = { jsonrpc: '2.0', id: 1, error: { code: 'CIVIL3D.JOB_' + String(stRes.state).toUpperCase(), message: '后台任务 ' + stRes.state + ': ' + (stRes.result && stRes.result.error ? stRes.result.error : '') } };
                  break;
                }
                if (stRes.progressPercent !== undefined) {
                  if (onProgress) { try { onProgress({ text: '⏳ 后台任务 ' + stRes.progressPercent + '%' + (stRes.currentPhase ? '（' + stRes.currentPhase + '）' : '') }); } catch (e) { logFn('[PROG] onProgress failed: ' + e.message); } }
                }
              }
              if (pluginResp && !pluginResp.error && pluginResp.result && pluginResp.result.state === 'running') {
                pluginResp.result.note = '后台任务仍在运行（已等 ' + Math.round((Date.now() - pollStart) / 1000) + 's）。不要重发同一调用（会重复建对象）：用 listCorridors / getCorridor 回读状态，或稍后再对同一 jobId 查 getJobStatus。';
              }
            } else if (pluginResp && pluginResp.error && pluginResp.error.code === 'CIVIL3D.JOB_RUNNING') {
              await new Promise(r => setTimeout(r, 8000));
              pluginResp = await cadCall(method, params, 30000, signal);
            }
            // 2026-11-14: 插件 64KB 摘要降级会**静默砍掉半个数组**（实测 106 条线只回 53 条）。
            //   批量读类方法一旦发现 _summarized，自动带 fullResult:true 重取一次，别让 AI 拿着半份数据往下算。
            const BULK_READ = new Set(['getEntitiesInfo', 'getCivilObjectsInfo', 'getSelectionDetail', 'getEntitiesByLayer', 'getBlocksByLayer', 'listTexts', 'getEntitiesByBlock']);
            if (pluginResp && !pluginResp.error && pluginResp.result && pluginResp.result._summarized
                && BULK_READ.has(method) && !(params && params.fullResult)) {
              try {
                const retry = await cadCall(method, Object.assign({}, params, { fullResult: true }), 60000, signal);
                if (retry && !retry.error && retry.result && !retry.result._summarized) pluginResp = retry;
              } catch (_) { /* 重取失败就沿用摘要结果，下面 formatResult 会明确标注 */ }
            }
            resultText = formatResult(pluginResp, method, params);
            resFp = pluginResp && !pluginResp.error ? safeFp(pluginResp.result) : '';
            resHandles = pluginResp && !pluginResp.error ? collectHandles(pluginResp.result) : [];
            if (pluginResp && pluginResp.error) { toolOk = false; toolErr = String(pluginResp.error.code || 'PLUGIN_ERROR'); }
            // 插件返回 error → 记失败（不计成功）
            if (pluginResp && !pluginResp.error) lastSuccessTurn = turns;
            if (pluginResp && pluginResp.error) {
              // 2026-11-14: 封锁判定交给 block-policy —— 参数类错误（INVALID_INPUT/-32602）不封锁，只提示改参数
              // 2026-11-14 v1.17 L2: 失败即召回项目坑表（"记忆要在需要的时机自己跳出来"）
              try {
                const lessons = projectMemory.recall(projectName || "", { method, errCode: toolErr }, { limit: 3 });
                if (lessons.length) {
                  resultText += "\n🧯 本项目坑表（历史实测，先看再改参数）：" + lessons.map((e) => "\n- [" + e.id + "] " + e.text).join("");
                }
              } catch (e) { /* 召回失败不影响主流程 */ }
              const verdict = failTracker.note({ method, errCode: toolErr, params });
              resultText += '\n' + verdict.note;
              if (verdict.block) resultText += "\n" + failTracker.blockedMessage(method);
            }
          } catch (e) {
            resultText = '桥接执行异常: ' + e.message;
            toolOk = false;
            toolErr = 'BRIDGE_EXCEPTION';
            // 2026-11-14: 桥接/超时属 transient，同样交给 block-policy（不按"错 2 次就封"处理）
            const verdict2 = failTracker.note({ method, errCode: toolErr, params });
            resultText += '\n' + verdict2.note;
            if (verdict2.block) resultText += "\n" + failTracker.blockedMessage(method);
          }
          emitToolEvent(onProgress, { phase: 'end', id: tc.id, method, via: 'tcp', ms: Date.now() - toolT0, ok: toolOk, errCode: toolErr, bytes: resultText.length });
          // 2026-10-21 P2: 把结果写回 calls[]，供 workflow-store 生成可复用记录（不丢结果体，只留长度）
          {
            const c = calls[calls.length - 1];
            if (c && c.method === method) Object.assign(c, {
              ok: toolOk, errCode: toolErr, errMsg: toolOk ? '' : String(resultText || '').slice(0, 400),
              ms: Date.now() - toolT0, bytes: resultText.length,
              fp: toolOk ? resFp : '', handlesOut: toolOk ? resHandles : [],
              // 2026-12-05: 验证证据（结果自证字段）——评分用它替代"方法名猜"
              evidenceOut: toolOk && pluginResp && pluginResp.result ? hasEvidenceFields(pluginResp.result, 0) : false,
            });
          }
        } else {
          resultText = '未知工具: ' + fn.name;
        }
        messages.push({ role: 'tool', tool_call_id: tc.id, content: spillIfLarge(fn.name, resultText) });
      }
      // 2026-09-15: 配对兜底——任何 tool_call 缺对应 tool 消息就补占位（防整轮 400 失败）
      {
        const answered = new Set();
        for (let k = messages.length - 1; k >= 0; k--) {
          const mm = messages[k];
          if (mm === msg) break;
          if (mm && mm.role === 'tool' && mm.tool_call_id) answered.add(mm.tool_call_id);
        }
        for (const tc of msg.tool_calls) {
          if (!answered.has(tc.id)) {
            messages.push({ role: 'tool', tool_call_id: tc.id, content: '（本工具调用未产生结果，已补占位）' });
            logFn('[TOOLCALL] 补齐缺失的 tool 消息: id=' + tc.id + ' name=' + ((tc.function && tc.function.name) || '?') + ' answered=' + answered.size);
          }
        }
      }
      // 2026-09-15: 工具组就位后再追加图片消息（用后即换的逻辑仍在 callLLM 之后）
      if (pendingImageMsg) {
        messages.push(pendingImageMsg);
        imageMsgIndex = messages.length - 1;
        logFn('[IMAGE] 图片消息已追加到工具组之后: ' + String(pendingImageMsg.content[0].text).slice(0, 60));
      }
      continue; // 把工具结果喂回 LLM
    }

    // 无工具调用 → 最终回复
    const finalText = String(msg.content || '').trim();
    if (!finalText) {
      // 2026-09-15: 空正文且无工具调用——先记 finish_reason 判断是否模型端问题，再给模型一次补答机会
      //（原来直接返回空 → relay 兜底成"AI 未返回内容，请重试"，且该轮动作不进历史 → 模型下一轮记忆错位）
      logFn('[EMPTY] 模型返回空正文: finish_reason=' + ((resp.choices && resp.choices[0] && resp.choices[0].finish_reason) || '?') +
        ' tool_calls=' + ((msg.tool_calls && msg.tool_calls.length) || 0) + ' calls=' + calls.length + ' turns=' + turns);
      if (!emptyRetried && turns < maxTurns && !(signal && signal.aborted)) {
        emptyRetried = true;
        messages.push({ role: 'system', content: '你上一条回复是空的（既无正文也无工具调用）。请立刻用自然语言说明：当前进度、刚完成了什么、下一步做什么。不要重复早先的结论，尤其不要声称仍卡在旧阻塞上——以最近的工具返回为准。' });
        continue;
      }
      const acts = calls.length > 0 ? calls.map((c, k) => (k + 1) + '. ' + describeCall(c)).join('\n') : '';
      return { reply: '⚠️ 模型本轮未返回内容' + (acts ? '（本轮已执行 ' + calls.length + ' 个操作）' : '') + '。回复「继续」我接着做。' + (acts ? '\n\n📋 本轮操作：\n' + acts : ''), turns, calls, toolSummary: summarizeCalls(calls) };
    }
    return { reply: finalText, turns, calls, toolSummary: summarizeCalls(calls) };
  }

  // 到顶: 汇总已调用动作作为"进展"，提示可续做（2026-08-07: 改为自然语言动作描述）
  const doneSteps = calls.length > 0 ? calls.map((c, i) => (i + 1) + '. ' + describeCall(c)).join('\n') : '（尚无成功调用）';
  const planSummary = activePlan ? '\n\n?? 当前计划进度：\n' + planToString(activePlan) : '';
  return {
    reply: '⚠️ 已达到工具调用上限 (' + maxTurns + ' 轮)，已停止。\n\n📋 已完成的步骤：\n' + doneSteps + planSummary + '\n\n📋 剩余工作流：请回复"继续"或补充指令，我会基于已完成部分接着做（会话历史已保留）。',
    turns,
    calls,
    toolSummary: summarizeCalls(calls)
  };
}

// 2026-09-15: 工具组不变式校验（OpenAI 兼容）——assistant(tool_calls) 之后必须紧跟其全部 tool 响应；
// 中间插入任何非 tool 消息（例如把图片 user 消息塞进工具组中间）会被 API 判为
// "insufficient tool messages following tool_calls message" → 整轮 400（2026-09-15 实测复现并已修）。
function validateToolGroups(messages) {
  const problems = [];
  for (let i = 0; i < messages.length; i++) {
    const m = messages[i];
    if (!m || m.role !== 'assistant' || !m.tool_calls || m.tool_calls.length === 0) continue;
    const need = new Set(m.tool_calls.map(t => t.id));
    for (let k = i + 1; k < messages.length; k++) {
      const n = messages[k];
      if (n && n.role === 'tool') { if (n.tool_call_id) need.delete(n.tool_call_id); continue; }
      break;   // 工具组被非 tool 消息打断 → 之后的响应不再算“紧跟”
    }
    if (need.size > 0) problems.push({ index: i, missing: [...need] });
  }
  return problems;
}

module.exports = { handleMessage, SYSTEM_PROMPT, callLLM, probeModel, parseSseChatCompletion, diagnoseLlmError, loadMemory, saveMemory, revertMemory, loadKnowledge, loadKnowledgeIndex, loadMemoryIndex, loadUserKbIndex, summarizeCalls, renderHistory, loadCheckpoint, saveCheckpoint, clearCheckpoint, checkpointFileFor, persistCompactionCheckpoint, ingestUserKnowledge, searchUserKnowledge, MEMORY_FILE, KNOWLEDGE_FILE, clearActivePlan, hasActivePlan, loadPlanFile, planFileFor, PLAN_MAX_AGE_MS, consumeNewTask, estimateMessagesBytes, validateToolGroups, spillIfLarge, spillLargestToolMsg };

// 2026-08-11: 供 relay 外部调用（/plan/clear 端点 + /clear all 联动）
function clearActivePlan(project) { activePlan = null; try { savePlanFile(project); } catch (_) { /* best-effort: 删计划文件失败不阻塞 */ } clearCheckpoint(project); }   // 2026-11-13: 计划清了=任务结束，检查点一并清（防下次误当续接）
function hasActivePlan() { return activePlan !== null; }
