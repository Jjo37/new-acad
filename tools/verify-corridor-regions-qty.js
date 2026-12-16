#!/usr/bin/env node
// verify-corridor-regions-qty.js — 真机验收 addCorridorRegions + qtySectionByRange（需要 C3D + 插件在线 :8080）
//
// 用法：node tools/verify-corridor-regions-qty.js [--keep]
//
// 流程（全部用插件自己建，不依赖任何外部图纸）：
//   曲面 -> 路线 -> 纵断面 -> 两套装配(不同断面) -> 廊道 -> 批量加 3 个 region -> 断面法算量出 CSV
//
// 判据：
//   1) 批量加 region：createdCount=3 / failedCount=0 / totalLength=200 / rebuilt=true
//   2) 重叠区间 -> CONFLICT，且同批里合法的那条照样建出来（单条失败不中断）
//   3) 算量：regionCount=3、totalLength=200，每行 volume == sectionArea × length（1e-6）
//   4) CSV 落盘且行数对得上（1 表头 + 3 行）
const net = require('net');
const fs = require('fs');
const path = require('path');

const ROOT = path.join(__dirname, '..');
const CFG = (() => { try { return JSON.parse(fs.readFileSync(path.join(ROOT, 'config.json'), 'utf8').replace(/^\uFEFF/, '')); } catch { return {}; } })();
const PORT = CFG.bridgePort || 8080;
const KEEP = process.argv.includes('--keep');
const OUT = path.join(ROOT, 'exchange', 'verify-corridor-qty-' + Date.now() + '.csv');

function rpc(method, params = {}, timeoutMs = 120000) {
  return new Promise((resolve) => {
    const s = net.connect(PORT, '127.0.0.1');
    let b = '', done = false;
    const fin = (v) => { if (!done) { done = true; try { s.destroy(); } catch { } resolve(v); } };
    s.setEncoding('utf8');
    s.on('connect', () => s.write(JSON.stringify({ jsonrpc: '2.0', id: Date.now(), method, params }) + '\n'));
    s.on('data', (d) => { b += d; });
    s.on('close', () => { try { const r = JSON.parse(b); fin(r.error ? { ok: false, error: r.error } : { ok: true, result: r.result }); } catch { fin({ ok: false, error: { message: 'bad json: ' + b.slice(0, 120) } }); } });
    s.on('error', (e) => fin({ ok: false, error: { message: e.message } }));
    setTimeout(() => fin({ ok: false, error: { message: 'timeout' } }), timeoutMs);
  });
}
const sleep = (ms) => new Promise(r => setTimeout(r, ms));

let pass = 0, fail = 0;
const ok = (n, d) => { pass++; console.log('  PASS  ' + n + (d ? '  (' + d + ')' : '')); };
const bad = (n, w) => { fail++; console.log('  FAIL  ' + n + '  ' + w); };

const TS = Date.now().toString(36);
const SURF = 'QS-SURF-' + TS, ALIGN = 'QS-ALN-' + TS, PROF = 'QS-PROF-' + TS, CORR = 'QS-CORR-' + TS;

const SECTION_A = {
  halfCarriage: 2.5, shoulderWidth: 1.0, driveFall: -0.03, shoulderFall: -0.04,
  layers: [{ name: 'HRS-WC', thickness: 0.03 }, { name: 'BASE', thickness: 0.2 }],
  ditch: { outerWidth: 1.4, innerWidth: 0.8, netDepth: 1.0, bottomThickness: 0.3 },
};
const SECTION_B = {
  halfCarriage: 2.5, shoulderWidth: 1.0, driveFall: -0.03, shoulderFall: -0.04,
  layers: [{ name: 'HRS-WC', thickness: 0.03 }, { name: 'BASE', thickness: 0.2 }],
  ditch: null,
};

(async () => {
  let health = null;
  for (let i = 0; i < 60; i++) {
    const h = await rpc('getCivil3DHealth', {}, 6000);
    if (h.ok && h.result && h.result.connected) { health = h; break; }
    if (i === 0) console.log('waiting for the plugin on :' + PORT + ' ...');
    await sleep(2000);
  }
  if (!health) { console.error('plugin offline'); process.exit(2); }
  console.log('plugin ' + health.result.pluginVersion + ' build=' + String(health.result.buildStamp || '').slice(0, 24));

  const nd = await rpc('newDrawing', {}, 180000);
  if (!nd.ok) { bad('newDrawing', JSON.stringify(nd.error).slice(0, 160)); console.log('\n' + pass + ' passed, ' + fail + ' failed'); process.exit(1); }
  ok('newDrawing');

  // 曲面：0..200 m 一条带，每 20 m 一个点（微起伏，避免全平面退化）
  const pts = [];
  for (let x = -20; x <= 220; x += 20) {
    for (let y = -20; y <= 20; y += 20) pts.push({ x, y, z: 100 + 0.02 * x });
  }
  const cs = await rpc('createSurface', { name: SURF });
  ok('createSurface', cs.ok ? 'ok' : JSON.stringify(cs.error).slice(0, 160));
  const as = await rpc('addSurfacePoints', { name: SURF, points: pts });
  ok('addSurfacePoints', as.ok ? 'n=' + pts.length : JSON.stringify(as.error).slice(0, 160));

  const al = await rpc('createAlignment', { name: ALIGN, points: [{ x: 0, y: 0 }, { x: 200, y: 0 }] });
  ok('createAlignment', al.ok ? 'ok' : JSON.stringify(al.error).slice(0, 160));

  const pr = await rpc('createProfileFromSurface', { alignmentName: ALIGN, surfaceName: SURF, profileName: PROF });
  ok('createProfileFromSurface', pr.ok ? 'ok' : JSON.stringify(pr.error).slice(0, 200));

  const ASM_A = 'QS-ASM-A-' + TS, ASM_B = 'QS-ASM-B-' + TS;
  const a1 = await rpc('createAssembly', { name: ASM_A, insertX: 0, insertY: 0, assemblyType: 'UndividedPlanarRoad' });
  const t1 = await rpc('createTypicalSection', Object.assign({ assemblyName: ASM_A, subassemblyName: 'QS-A', side: 'Both' }, SECTION_A), 300000);
  ok('assembly A（带沟）', a1.ok && t1.ok ? 'shapes=' + (t1.result.section.shapeAreas || []).length : JSON.stringify({ a1: a1.error, t1: t1.error }).slice(0, 240));
  const a2 = await rpc('createAssembly', { name: ASM_B, insertX: 300, insertY: 0, assemblyType: 'UndividedPlanarRoad' });
  const t2 = await rpc('createTypicalSection', Object.assign({ assemblyName: ASM_B, subassemblyName: 'QS-B', side: 'Both' }, SECTION_B), 300000);
  ok('assembly B（无沟）', a2.ok && t2.ok ? 'shapes=' + (t2.result.section.shapeAreas || []).length : JSON.stringify({ a2: a2.error, t2: t2.error }).slice(0, 240));

  const cor = await rpc('createCorridor', { corridorName: CORR, alignmentName: ALIGN, assemblyName: ASM_A, profileName: PROF }, 300000);
  ok('createCorridor', cor.ok ? 'ok' : JSON.stringify(cor.error).slice(0, 300));
  if (!cor.ok) { console.log('\n' + pass + ' passed, ' + fail + ' failed'); process.exit(1); }

  // 批量：3 个 region（80/70/50）——createCorridor 已经留了个 0-200 的默认 region，
  //   所以这步同时验证 replaceOverlapping（否则永远撞重叠）
  const mainTable = [
    { assemblyName: ASM_A, startStation: 0, endStation: 80, regionName: 'R1' },
    { assemblyName: ASM_B, startStation: 80, endStation: 150, regionName: 'R2' },
    { assemblyName: ASM_A, startStation: 150, endStation: 200, regionName: 'R3' },
  ];
  const batch = await rpc('addCorridorRegions', { corridorName: CORR, replaceOverlapping: true, regions: mainTable }, 600000);
  if (!batch.ok) bad('addCorridorRegions', JSON.stringify(batch.error).slice(0, 300));
  else {
    const r = batch.result;
    (r.createdCount === 3 && r.failedCount === 0 && Math.abs(r.totalLength - 200) < 1e-6 && r.rebuilt === true && (r.replacedRegions || []).length >= 1)
      ? ok('addCorridorRegions 批量（替换默认 region）', `created=${r.createdCount} failed=${r.failedCount} totalLength=${r.totalLength} replaced=${JSON.stringify(r.replacedRegions)}`)
      : bad('addCorridorRegions 批量（替换默认 region）', JSON.stringify({ c: r.createdCount, f: r.failedCount, t: r.totalLength, rebuilt: r.rebuilt, replaced: r.replacedRegions }));
  }

  // 负向：同一批内部就重叠 -> 一条建、一条 CONFLICT
  const overlap = await rpc('addCorridorRegions', {
    corridorName: CORR, replaceOverlapping: true,
    regions: [
      { assemblyName: ASM_B, startStation: 10, endStation: 40, regionName: 'NEG-1' },
      { assemblyName: ASM_B, startStation: 20, endStation: 50, regionName: 'NEG-2' },
    ],
  }, 600000);
  if (!overlap.ok) bad('批内重叠', JSON.stringify(overlap.error).slice(0, 200));
  else {
    const r = overlap.result;
    const conflict = (r.failed || []).find(f => /overlap/i.test(String(f.error)));
    (r.createdCount === 1 && r.failedCount === 1 && conflict)
      ? ok('批内重叠 -> 一条 CONFLICT，其余照建', `created=${r.createdCount} failed=${r.failedCount}`)
      : bad('批内重叠 -> 一条 CONFLICT，其余照建', JSON.stringify({ c: r.createdCount, f: r.failed }));
  }

  // 重放同一张表：应该幂等（替换调上一轮留下的区间，结果回到 3 段 / 200 m）
  const batch2 = await rpc('addCorridorRegions', { corridorName: CORR, replaceOverlapping: true, regions: mainTable }, 600000);
  batch2.ok && batch2.result.createdCount === 3 && Math.abs(batch2.result.totalLength - 200) < 1e-6
    ? ok('同一张表重放幂等', `created=${batch2.result.createdCount} replaced=${JSON.stringify(batch2.result.replacedRegions)}`)
    : bad('同一张表重放幂等', JSON.stringify(batch2.ok ? batch2.result : batch2.error).slice(0, 240));

  // 算量
  const qty = await rpc('qtySectionByRange', { corridorName: CORR, outputPath: OUT }, 600000);
  if (!qty.ok) bad('qtySectionByRange', JSON.stringify(qty.error).slice(0, 300));
  else {
    const r = qty.result;
    const rows = r.rows || [];
    const consistent = rows.every(x => Math.abs(x.volume - x.sectionArea * x.length) < 1e-6);
    (r.regionCount === 3 && Math.abs(r.totalLength - 200) < 1e-6 && consistent && rows.length === 3)
      ? ok('qty 行数与体积自洽', `regions=${r.regionCount} totalLength=${r.totalLength} totalVolume=${r.totalVolume}`)
      : bad('qty 行数与体积自洽', JSON.stringify({ n: r.regionCount, t: r.totalLength, consistent, rows: rows.length }));
    const csvOk = r.outputPath && fs.existsSync(r.outputPath);
    csvOk
      ? ok('CSV 落盘', path.basename(r.outputPath) + ' lines=' + fs.readFileSync(r.outputPath, 'utf8').trim().split(/\r?\n/).length)
      : bad('CSV 落盘', String(r.outputPath));
    const byAsm = {};
    for (const x of rows) byAsm[x.assemblyName] = x.sectionArea;
    const names = Object.keys(byAsm);
    (names.length === 2 && Math.abs(byAsm[ASM_A] - byAsm[ASM_B]) > 0.5)
      ? ok('不同装配断面面积不同', names.map(n => n.slice(-12) + '=' + byAsm[n]).join(' / '))
      : bad('不同装配断面面积不同', JSON.stringify(byAsm));
  }

  // ---- 原生 QTO 通道：托管 API 够不到 section source，必须如实 NOT_SUPPORTED ----
  const qtoNoHandle = await rpc('computeCorridorMaterials', { corridorName: CORR, materials: [{ name: 'BASE', shapeCodes: ['BASE'] }] }, 120000);
  (!qtoNoHandle.ok && qtoNoHandle.error && qtoNoHandle.error.data && qtoNoHandle.error.data.code === 'CIVIL3D.NOT_SUPPORTED' && /Section Sources/i.test(String(qtoNoHandle.error.message)))
    ? ok('QTO 无 handle -> NOT_SUPPORTED（指明界面步骤）', String(qtoNoHandle.error.message).slice(0, 80))
    : bad('QTO 无 handle -> NOT_SUPPORTED', JSON.stringify(qtoNoHandle).slice(0, 300));

  const qtoBadHandle = await rpc('computeCorridorMaterials', { corridorName: CORR, sampleLineGroupHandle: 'FFFF', materials: [{ name: 'BASE', shapeCodes: ['BASE'] }] }, 120000);
  (!qtoBadHandle.ok && qtoBadHandle.error && qtoBadHandle.error.data && qtoBadHandle.error.data.code === 'CIVIL3D.OBJECT_NOT_FOUND')
    ? ok('QTO 假 handle -> OBJECT_NOT_FOUND', String(qtoBadHandle.error.message).slice(0, 80))
    : bad('QTO 假 handle -> OBJECT_NOT_FOUND', JSON.stringify(qtoBadHandle).slice(0, 300));

  if (KEEP) {
    console.log('KEEP: 保留图纸（廊道 ' + CORR + '），人工检查后再删');
  } else {
    const del = await rpc('deleteEntities', { handles: [cor.result.handle].filter(Boolean) }, 120000);
    ok('cleanup corridor', JSON.stringify(del.ok ? del.result : del.error).slice(0, 120));
    try { if (fs.existsSync(OUT)) fs.unlinkSync(OUT); } catch (_) { }
    const cl = await rpc('closeDrawing', {});
    ok('cleanup closeDrawing', cl.ok ? 'closed ' + cl.result.closed : JSON.stringify(cl.error).slice(0, 160));
  }

  console.log('\n' + pass + ' passed, ' + fail + ' failed');
  process.exit(fail === 0 ? 0 : 1);
})().catch(e => { console.error('ERR ' + e.message); process.exit(1); });
