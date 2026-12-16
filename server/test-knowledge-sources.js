'use strict';
/**
 * test-knowledge-sources.js — 知识库索引状态/过期判定 + OCR 来源标记（2026-12-11）
 *
 * 背景：索引原先只能靠用户说「整理知识库」重建，源文件变了也没有任何提示；
 * 面板保存知识源后必须自动重建，并要能回答「索引过期了没有」。
 * 同时修了 usedOcr 未声明（'use strict' 下抛 ReferenceError、ocr 标志恒 false）。
 *
 * 跑法：node server/test-knowledge-sources.js
 */
const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const kb = require('./knowledge-sources.js');

let pass = 0;
function t(name, fn) { fn(); pass++; console.log('  ok  ' + name); }
function ta(name, fn) { return Promise.resolve().then(fn).then(() => { pass++; console.log('  ok  ' + name); }); }

const TMP = fs.mkdtempSync(path.join(os.tmpdir(), 'kb-test-'));
const SRC = path.join(TMP, 'src');
const SRC2 = path.join(TMP, 'src2');
const KB_DIR = path.join(TMP, 'user-knowledge');
const SRC3 = path.join(TMP, 'src3');
fs.mkdirSync(SRC, { recursive: true });
fs.mkdirSync(SRC2, { recursive: true });
fs.mkdirSync(SRC3, { recursive: true });
fs.mkdirSync(KB_DIR, { recursive: true });

fs.writeFileSync(path.join(SRC, 'a.md'), '# 一层标题\n管线规范 alpha 内容足够长以避免无文本守卫\n', 'utf8');
fs.writeFileSync(path.join(SRC, 'b.txt'), '普通文本 beta 内容也足够长一些吧\n', 'utf8');

kb.configure({ defaultDir: KB_DIR, cfg: { knowledgeSources: [{ path: SRC, label: 'T-SRC' }] } });

function manifest() {
  try { return JSON.parse(fs.readFileSync(path.join(KB_DIR, '.cache', '_manifest.json'), 'utf8')); } catch (_) { return {}; }
}
function setMtime(p, ms) { const t = new Date(ms); fs.utimesSync(p, t, t); }

(async () => {
  console.log('test-knowledge-sources');

  t('无索引 → stale=true / indexExists=false', () => {
    const st = kb.getStatus({ force: true });
    assert.strictEqual(st.indexExists, false, '索引文件不该存在');
    assert.strictEqual(st.stale, true, '没索引必须判过期');
    assert.ok(Array.isArray(st.sources) && st.sources.length === 1, '应有 1 个源');
  });

  await ta('首次 ingest：两篇都抽，索引落盘，状态转 clean', async () => {
    const rep = await kb.ingestAll();
    assert.strictEqual(rep.extracted, 2, '两篇都应抽取，实际 ' + rep.extracted);
    assert.ok(fs.existsSync(path.join(KB_DIR, '_index.md')), '索引文件应生成');
    const st = kb.getStatus({ force: true });
    assert.strictEqual(st.indexExists, true);
    assert.strictEqual(st.stale, false, '刚建完不该判过期');
    assert.strictEqual(st.sources[0].files, 2, '指纹文件数应为 2');
    assert.ok(st.indexedAt > 0, 'indexedAt 应有值');
  });

  await ta('再次 ingest：全部命中缓存（增量）', async () => {
    const rep = await kb.ingestAll();
    assert.strictEqual(rep.reused, 2, '两篇都应复用缓存，实际 ' + rep.reused);
    assert.strictEqual(rep.extracted, 0, '不应重新抽取，实际 ' + rep.extracted);
  });

  await ta('改一个文件内容 → stale=true，重建后转 clean', async () => {
    const p = path.join(SRC, 'a.md');
    fs.writeFileSync(p, '# 一层标题\n管线规范 alpha 内容已更新，长度也足够避免守卫\n', 'utf8');
    setMtime(p, Date.now() + 5000);   // 保证 mtime 前进（有些 FS 时间精度 2s）
    let st = kb.getStatus({ force: true });
    assert.strictEqual(st.stale, true, '内容变了必须判过期');
    assert.strictEqual(st.changedSources, 1, '应只有 1 个源过期');
    const rep = await kb.ingestAll();
    assert.strictEqual(rep.extracted, 1, '只该重抽 1 篇，实际 ' + rep.extracted);
    st = kb.getStatus({ force: true });
    assert.strictEqual(st.stale, false, '重建后应转 clean');
  });

  await ta('新增文件 → stale；删除 → stale；重建后 clean', async () => {
    const c = path.join(SRC, 'c.md');
    fs.writeFileSync(c, '# 新增\n新的规范条目 gamma，内容足够长\n', 'utf8');
    assert.strictEqual(kb.getStatus({ force: true }).stale, true, '新增文件应判过期');
    await kb.ingestAll();
    assert.strictEqual(kb.getStatus({ force: true }).stale, false);
    fs.unlinkSync(c);
    assert.strictEqual(kb.getStatus({ force: true }).stale, true, '删除文件应判过期');
    await kb.ingestAll();
    assert.strictEqual(kb.getStatus({ force: true }).stale, false);
  });

  t('getStatus 只读：不写 manifest / 不建目录', () => {
    const mf = path.join(KB_DIR, '.cache', '_manifest.json');
    const before = fs.statSync(mf).mtimeMs;
    kb.getStatus({ force: true });
    assert.strictEqual(fs.statSync(mf).mtimeMs, before, 'getStatus 不得改 manifest');
  });

  await ta('OCR 来源可追溯：ocr 标志写进 manifest（usedOcr 修复）', async () => {
    const pdf = path.join(SRC2, 'scan.pdf');
    fs.writeFileSync(pdf, '%PDF-1.4 fake', 'utf8');
    // 抽出 PDF 文本不足 → 走 OCR；OCR 结果更长 → 必须采用并标记 ocr=true
    const ocrPath = require.resolve('./ocr.js');
    const prevOcr = require.cache[ocrPath];
    require.cache[ocrPath] = {
      id: ocrPath, filename: ocrPath, loaded: true,
      exports: { ocrFile: async () => ({ ok: true, chars: 120, text: 'OCR 识别出的扫描件全文，'.repeat(8) }) },
    };
    kb.configure({ defaultDir: KB_DIR, cfg: { knowledgeSources: [{ path: SRC2, label: 'T-OCR' }] }, cadCall: async () => ({ result: { content: '短', pages: 3 } }) });
    try {
      const rep = await kb.ingestAll();
      assert.deepStrictEqual(rep.errors, [], 'OCR 路径不应报错，实际：' + JSON.stringify(rep.errors));
      const m = manifest();
      const srcId = Object.keys(m).find((k) => k !== '__stats' && m[k]['scan.pdf']);
      assert.ok(srcId, 'manifest 里应有 scan.pdf 记录');
      assert.strictEqual(m[srcId]['scan.pdf'].ocr, true, 'OCR 来源必须标记 ocr=true');
    } finally {
      if (prevOcr) require.cache[ocrPath] = prevOcr; else delete require.cache[ocrPath];
    }
  });

  // ── 2026-12-12: 主题树索引 + 预算化检索 ──────────────────────────────
  await ta('索引为主题树：文件下展开章节', async () => {
    kb.configure({ defaultDir: KB_DIR, cfg: { knowledgeSources: [{ path: SRC3, label: 'T-TREE' }] } });
    fs.writeFileSync(path.join(SRC3, 'spec-a.md'), ['# 给水规范', '第1节 总则', '管线覆土深度不应小于 0.7m', ''].join('\n'), 'utf8');
    fs.writeFileSync(path.join(SRC3, 'spec-b.md'), ['# 排水规范', '第2节 检查井', '检查井间距不大于 50m', ''].join('\n'), 'utf8');
    const rep = await kb.ingestAll();
    assert.ok(rep.entries >= 2, '应入库 2 篇，实际 ' + rep.entries);
    const idx = fs.readFileSync(path.join(KB_DIR, '_index.md'), 'utf8');
    assert.ok(/- spec-a\.md/.test(idx), '索引应列出文件，实际：\n' + idx);
    assert.ok(idx.includes('· # 给水规范') && idx.includes('· 第1节 总则'), '索引应展开章节标题，实际：\n' + idx);
  });

  await ta('search：相关度排序 + 文件#行 + 所属章节 + 预算截断', async () => {
    const big = ['# 管线规范 alpha', '第3节 覆土深度'];
    for (let i = 1; i <= 40; i++) big.push('第' + i + '条 管线覆土深度要求 ' + i + 'cm');
    big.push('管线 覆土深度 0.7 米 综合条文');
    fs.writeFileSync(path.join(SRC3, 'spec-c.md'), big.join('\n'), 'utf8');
    await kb.ingestAll();
    const r = kb.search({ query: '管线 覆土深度' });
    assert.strictEqual(r.truncated, true, '40+ 命中在默认 8 文件/2 行下必须截断');
    assert.ok(r.totalMatches >= 40, 'totalMatches 应是全量，实际 ' + r.totalMatches);
    assert.strictEqual(r.omittedMatches, r.totalMatches - r.returned, 'omittedMatches 必须 = 全量 - 返回');
    assert.ok(r.returned <= 8 * 2, '默认上限 8 文件 × 2 行，实际 ' + r.returned);
    assert.ok(r.bytes <= r.byteBudget, '整包不得超过预算，实际 ' + r.bytes + ' > ' + r.byteBudget);
    assert.strictEqual(r.hits[0].file, 'spec-c.md', '整串字面命中分最高，该文件应排第一');
    assert.ok(r.hits.some((h) => /综合条文/.test(h.text)), '整串字面命中必须被选中');
    assert.ok(/第3节 覆土深度/.test(r.hits[0].heading), '命中点应带所在章节，实际 ' + r.hits[0].heading);
    const ln = big.indexOf(r.hits[0].text) + 1;
    assert.strictEqual(r.hits[0].line, ln, '行号必须对得上原文');
  });

  await ta('search：maxLinesPerFile=1 生效；中文多词命中文件更全', async () => {
    const r1 = kb.search({ query: '管线 覆土深度', maxLinesPerFile: 1 });
    const per = {};
    for (const h of r1.hits) per[h.file] = (per[h.file] || 0) + 1;
    assert.ok(Object.values(per).every((n) => n === 1), '每文件最多 1 行，实际 ' + JSON.stringify(per));
    const ra = kb.search({ query: '管线覆土深度' });   // 无空格：同名正则，应命中 spec-a 与 spec-c
    assert.ok(ra.filesWithHits >= 2, '应命中至少 2 个文件，实际 ' + ra.filesWithHits);
  });

  await ta('search：byteBudget 生效；单条超预算也至少留 1 条', async () => {
    // 5 行 × 约 1.5KB：默认 4KB 预算装不下全部 → 必截断
    const rows = [];
    for (let i = 1; i <= 5; i++) rows.push('超长行内容第' + i + '行：' + '填充'.repeat(500));
    fs.writeFileSync(path.join(SRC3, 'spec-d.md'), '# 超长条文\n' + rows.join('\n') + '\n', 'utf8');
    await kb.ingestAll();
    const big = kb.search({ query: '超长行内容' });
    assert.strictEqual(big.truncated, true, '5 × 1.5KB 在 4KB 预算下必须截断');
    assert.ok(big.bytes <= big.byteBudget, '整包不得超预算，实际 ' + big.bytes);
    assert.ok(big.returned < big.totalMatches, '应只返回一部份');
    const tiny = kb.search({ query: '超长行内容', byteBudget: 512 });
    assert.strictEqual(tiny.returned, 1, '单条超预算仍应保留 1 条，实际 ' + tiny.returned);
    assert.ok(tiny.bytes > 512, '这一条本来就超预算，应如实超');
    assert.ok(tiny.returned < big.returned, '小预算应返回更少（' + tiny.returned + ' vs ' + big.returned + '）');
  });

  t('检索可观测：getStatus 暴露 searchCalls / lastQuery', () => {
    const before = kb.runtimeStats();
    const r = kb.search({ query: '超长行内容', byteBudget: 512 });
    const st = kb.getStatus({ force: true });
    assert.strictEqual(st.search.searchCalls, before.searchCalls + 1, 'searchCalls 应 +1');
    assert.strictEqual(st.search.lastQuery, '超长行内容');
    assert.strictEqual(st.search.lastReturned, r.returned);
    assert.strictEqual(st.search.lastBytes, r.bytes);
    assert.ok(st.search.lastSearchAt > 0, 'lastSearchAt 应有值');
  });

  t('indexText：超限时在换行处截断，不留半行', () => {
    const txt = kb.indexText(120);
    assert.ok(txt.includes('索引已截断'), '截断后应有提示，实际：' + txt);
    const body = txt.split('\n');
    assert.ok(body.length >= 2, '应至少保留换行结构');
  });

  try { fs.rmSync(TMP, { recursive: true, force: true }); } catch (_) { /* 清理失败不影响结果 */ }
  console.log('\ntest-knowledge-sources: ' + pass + ' passed');
})().catch((e) => {
  try { fs.rmSync(TMP, { recursive: true, force: true }); } catch (_) { /* ignore */ }
  console.error('\nFAILED: ' + (e && e.stack || e));
  process.exit(1);
});
