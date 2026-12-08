#!/usr/bin/env node
// verify-typical-section.js — 真机验收 createTypicalSection（需要 C3D + 插件在线 :8080）
//
// 用法：node tools/verify-typical-section.js [--keep]
//   --keep  验证完不清理（排障用；默认清理：删子部件+装配、关掉测试图纸）
//
// 判据（任何一条不满足即非零退出）：
//   1) side:"Both" 一次调用出左右两个子部件（side=left / right）
//   2) 每侧 verifyAssemblyGeometry：pointCount=22、shapeCount=5、width=半宽、height=沟底深
//   3) 造型面积 == 参数推导期望（层 = 半宽+路肩 乘厚度；沟 = 外宽×(净深+底厚) − 内宽×净深），容差 1e-6
//   4) 方法自报的 section.shapeAreas 每条 deviation 为 0 且 closed=true
//
// 为什么要有：createTypicalSection 的换算全在 C# 里，离线单测测不到编译/导入链路；
//   这条同时充当 check-coverage-contract 要求的验证资产。

const net = require('net');
const path = require('path');
const fs = require('fs');

const ROOT = path.join(__dirname, '..');
const CFG = (() => { try { return JSON.parse(fs.readFileSync(path.join(ROOT, 'config.json'), 'utf8').replace(/^\uFEFF/, '')); } catch { return {}; } })();
const PORT = CFG.bridgePort || 8080;
const KEEP = process.argv.includes('--keep');

const SECTION = {
  halfCarriage: 2.5,
  driveFall: -0.03,
  shoulderWidth: 1.0,
  shoulderFall: -0.04,
  layers: [
    { name: 'HRS-WC', thickness: 0.03 },
    { name: 'HRS-BASE', thickness: 0.035 },
    { name: 'BASE', thickness: 0.2 },
    { name: 'SUBBASE', thickness: 0.3 },
  ],
  ditch: { outerWidth: 1.4, innerWidth: 0.8, netDepth: 1.0, bottomThickness: 0.3 },
};
const EXPECTED_AREAS = [
  (SECTION.halfCarriage + SECTION.shoulderWidth) * SECTION.layers[0].thickness,
  (SECTION.halfCarriage + SECTION.shoulderWidth) * SECTION.layers[1].thickness,
  (SECTION.halfCarriage + SECTION.shoulderWidth) * SECTION.layers[2].thickness,
  (SECTION.halfCarriage + SECTION.shoulderWidth) * SECTION.layers[3].thickness,
  SECTION.ditch.outerWidth * (SECTION.ditch.netDepth + SECTION.ditch.bottomThickness) - SECTION.ditch.innerWidth * SECTION.ditch.netDepth,
];
const EXPECTED_HALF_WIDTH = SECTION.halfCarriage + SECTION.shoulderWidth + SECTION.ditch.outerWidth;
const EXPECTED_HEIGHT = SECTION.ditch.netDepth + SECTION.ditch.bottomThickness - (SECTION.halfCarriage * SECTION.driveFall + SECTION.shoulderWidth * SECTION.shoulderFall);

function rpc(method, params = {}, timeoutMs = 90000) {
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

let pass = 0, fail = 0;
const ok = (name, detail) => { pass++; console.log('  PASS  ' + name + (detail ? '  (' + detail + ')' : '')); };
const bad = (name, why) => { fail++; console.log('  FAIL  ' + name + '  ' + why); };

(async () => {
  // CAD 启动到插件上线要几十秒 —— 轮询等，而不是一次判定就退（否则门禁一开就是假红）
  let health = null;
  for (let i = 0; i < 60; i++) {
    const h = await rpc('getCivil3DHealth', {}, 6000);
    if (h.ok && h.result && h.result.connected) { health = h; break; }
    if (i === 0) console.log('waiting for the plugin on :' + PORT + ' ...');
    await new Promise(r => setTimeout(r, 2000));
  }
  if (!health) {
    console.error('plugin still offline on :' + PORT + ' after 120s — start Civil 3D and make sure the bridge is up');
    process.exit(2);
  }
  console.log('plugin ' + health.result.pluginVersion + ' build=' + String(health.result.buildStamp || '').slice(0, 24));

  const nd = await rpc('newDrawing', {}, 120000);
  ok('newDrawing', nd.ok ? 'ok' : JSON.stringify(nd.error).slice(0, 160));
  if (!nd.ok) { console.log('\n0 passed, 1 failed'); process.exit(1); }

  const asmName = 'VTS-' + Date.now().toString(36);
  const ca = await rpc('createAssembly', { name: asmName, insertX: 0, insertY: 0, assemblyType: 'UndividedPlanarRoad' });
  ok('createAssembly', ca.ok ? 'handle=' + ca.result.handle : JSON.stringify(ca.error).slice(0, 160));

  const ts = await rpc('createTypicalSection', Object.assign({ assemblyName: asmName, subassemblyName: 'VTS-TYPICAL', side: 'Both' }, SECTION), 300000);
  if (!ts.ok) {
    bad('createTypicalSection', JSON.stringify(ts.error).slice(0, 400));
    console.log('\n' + pass + ' passed, ' + fail + ' failed');
    process.exit(1);
  }
  const subs = ts.result.subassemblies || [];
  const sides = subs.map(s => String(s.side).toLowerCase()).sort().join(',');
  sides === 'left,right' ? ok('side:Both -> left+right', subs.map(s => s.name).join(' / ')) : bad('side:Both -> left+right', 'got ' + JSON.stringify(sides));

  const shapeAreas = (ts.result.section && ts.result.section.shapeAreas) || [];
  const maxDev = shapeAreas.reduce((m, s) => Math.max(m, Math.abs(s.deviation || 0)), 0);
  shapeAreas.length === EXPECTED_AREAS.length && maxDev < 1e-6 && shapeAreas.every(s => s.closed)
    ? ok('section.shapeAreas 自证', shapeAreas.map(s => s.code + '=' + s.area).join(', '))
    : bad('section.shapeAreas 自证', 'n=' + shapeAreas.length + ' maxDev=' + maxDev + ' closed=' + JSON.stringify(shapeAreas.map(s => s.closed)));

  const vg = await rpc('verifyAssemblyGeometry', { assemblyName: asmName }, 180000);
  if (!vg.ok) bad('verifyAssemblyGeometry', JSON.stringify(vg.error).slice(0, 300));
  else {
    const list = vg.result.subassemblies || [];
    if (list.length !== 2) bad('verify: 两侧子部件', 'got ' + list.length);
    for (const sub of list) {
      const ptOk = sub.pointCount === 22;
      const shOk = sub.shapeCount === 5;
      const wOk = Math.abs(sub.width - EXPECTED_HALF_WIDTH) < 1e-3;
      const hOk = Math.abs(sub.height - EXPECTED_HEIGHT) < 1e-3;
      const areas = sub.hatchAreas || [];
      const areaOk = areas.length === EXPECTED_AREAS.length && areas.every((a, i) => Math.abs(a - EXPECTED_AREAS[i]) < 1e-6);
      ptOk && shOk && wOk && hOk && areaOk
        ? ok('verify ' + sub.name + ' (' + sub.side + ')', `points=${sub.pointCount} shapes=${sub.shapeCount} w=${sub.width} h=${sub.height} areas=${JSON.stringify(areas)}`)
        : bad('verify ' + sub.name + ' (' + sub.side + ')', `points=${sub.pointCount} shapes=${sub.shapeCount} w=${sub.width} h=${sub.height} areas=${JSON.stringify(areas)}`);
    }
  }

  // ---- 负向契约：参数错必须 INVALID_INPUT，且不能建出东西 ----
  const noLayers = await rpc('createTypicalSection', { assemblyName: asmName, side: 'Right', halfCarriage: 2.5, layers: [] }, 60000);
  (!noLayers.ok && noLayers.error && noLayers.error.data && noLayers.error.data.code === 'CIVIL3D.INVALID_INPUT')
    ? ok('layers 为空 -> INVALID_INPUT', String(noLayers.error.message).slice(0, 90))
    : bad('layers 为空 -> INVALID_INPUT', JSON.stringify(noLayers).slice(0, 200));

  const tooMany = await rpc('createTypicalSection', { assemblyName: asmName, side: 'Right', halfCarriage: 2.5, layers: [{ thickness: 0.1 }, { thickness: 0.1 }, { thickness: 0.1 }, { thickness: 0.1 }, { thickness: 0.1 }] }, 60000);
  (!tooMany.ok && tooMany.error && tooMany.error.data && tooMany.error.data.code === 'CIVIL3D.INVALID_INPUT')
    ? ok('layers 超过 4 层 -> INVALID_INPUT', String(tooMany.error.message).slice(0, 90))
    : bad('layers 超过 4 层 -> INVALID_INPUT', JSON.stringify(tooMany).slice(0, 200));

  const badDitch = await rpc('createTypicalSection', { assemblyName: asmName, side: 'Right', halfCarriage: 2.5, layers: [{ thickness: 0.1 }], ditch: { outerWidth: 0.5, innerWidth: 0.8, netDepth: 1 } }, 60000);
  (!badDitch.ok && badDitch.error && badDitch.error.data && badDitch.error.data.code === 'CIVIL3D.INVALID_INPUT')
    ? ok('ditch 外宽<内宽 -> INVALID_INPUT', String(badDitch.error.message).slice(0, 90))
    : bad('ditch 外宽<内宽 -> INVALID_INPUT', JSON.stringify(badDitch).slice(0, 200));

  // ---- 左右不对称：调两次（右带沟 / 左无沟）----
  const asymR = await rpc('createTypicalSection', Object.assign({ assemblyName: asmName, subassemblyName: 'ASYM-R', side: 'Right' }, SECTION), 240000);
  ok('asym 右侧（带沟）', asymR.ok ? 'handle=' + asymR.result.handle : JSON.stringify(asymR.error).slice(0, 200));
  const noDitch = Object.assign({}, SECTION, { ditch: null });
  const asymL = await rpc('createTypicalSection', Object.assign({ assemblyName: asmName, subassemblyName: 'ASYM-L', side: 'Left' }, noDitch), 240000);
  ok('asym 左侧（无沟）', asymL.ok ? 'handle=' + asymL.result.handle : JSON.stringify(asymL.error).slice(0, 200));

  const vg2 = await rpc('verifyAssemblyGeometry', { assemblyName: asmName }, 180000);
  if (!vg2.ok) bad('verify asym', JSON.stringify(vg2.error).slice(0, 200));
  else {
    const find = (n) => (vg2.result.subassemblies || []).find(s => s.name === n) || {};
    const r = find('ASYM-R');
    const l = find('ASYM-L');
    const expNoDitchWidth = SECTION.halfCarriage + SECTION.shoulderWidth;
    Math.abs((r.width || 0) - EXPECTED_HALF_WIDTH) < 1e-3 && (r.shapeCount === 5)
      ? ok('asym 右侧核对', 'w=' + r.width + ' shapes=' + r.shapeCount)
      : bad('asym 右侧核对', JSON.stringify({ w: r.width, shapes: r.shapeCount }));
    Math.abs((l.width || 0) - expNoDitchWidth) < 1e-3 && (l.shapeCount === 4)
      ? ok('asym 左侧核对', 'w=' + l.width + ' shapes=' + l.shapeCount)
      : bad('asym 左侧核对', JSON.stringify({ w: l.width, shapes: l.shapeCount }));
  }

  // ---- 挖/填边坡（daylight，固定坡率）----
  const dlParams = Object.assign({ assemblyName: asmName, subassemblyName: 'DSL-CUT', side: 'Right' }, SECTION, {
    daylight: { side: 'cut', ratio: 1.5, height: 3.0 },
  });
  const dsl = await rpc('createTypicalSection', dlParams, 240000);
  if (!dsl.ok) bad('daylight cut', JSON.stringify(dsl.error).slice(0, 300));
  else {
    const dl = dsl.result.section && dsl.result.section.daylight;
    const expHoriz = 1.5 * 3.0;
    const expSlope = Math.sqrt(expHoriz * expHoriz + 9);
    const halfOk = Math.abs(dsl.result.section.totalHalfWidth - (EXPECTED_HALF_WIDTH + expHoriz)) < 1e-6;
    dl && Math.abs(dl.horizontal - expHoriz) < 1e-6 && Math.abs(dl.slopeLength - expSlope) < 1e-6 && halfOk && dl.dynamic === false
      ? ok('daylight cut 参数自报', `horizontal=${dl.horizontal} slopeLength=${dl.slopeLength} totalHalfWidth=${dsl.result.section.totalHalfWidth}`)
      : bad('daylight cut 参数自报', JSON.stringify({ dl, total: dsl.result.section && dsl.result.section.totalHalfWidth }));
  }

  const vgDl = await rpc('verifyAssemblyGeometry', { assemblyName: asmName }, 180000);
  if (!vgDl.ok) bad('verify daylight', JSON.stringify(vgDl.error).slice(0, 200));
  else {
    const sub = (vgDl.result.subassemblies || []).find(s => s.name === 'DSL-CUT') || {};
    const expWidth = EXPECTED_HALF_WIDTH + 4.5;
    // 高度 = 坡顶到沟底 = (净深 + 底厚) + 坡高；不要用 EXPECTED_HEIGHT（那个含 yTop 偏移）
    const expHeight = SECTION.ditch.netDepth + SECTION.ditch.bottomThickness + 3.0;
    Math.abs((sub.width || 0) - expWidth) < 1e-3 && Math.abs((sub.height || 0) - expHeight) < 1e-3 && sub.pointCount === 23
      ? ok('daylight 几何核对', `points=${sub.pointCount} w=${sub.width} h=${sub.height} linkCountSource="${sub.linkCountSource}"`)
      : bad('daylight 几何核对', JSON.stringify({ points: sub.pointCount, w: sub.width, h: sub.height }));
  }

  const badDl = await rpc('createTypicalSection', Object.assign({ assemblyName: asmName, side: 'Right' }, SECTION, { daylight: { ratio: -1, height: 2 } }), 60000);
  (!badDl.ok && badDl.error && badDl.error.data && badDl.error.data.code === 'CIVIL3D.INVALID_INPUT')
    ? ok('daylight ratio<0 -> INVALID_INPUT', String(badDl.error.message).slice(0, 80))
    : bad('daylight ratio<0 -> INVALID_INPUT', JSON.stringify(badDl).slice(0, 200));

  if (KEEP) {
    console.log('KEEP: test assembly ' + asmName + ' left in the drawing (delete it manually)');
  } else {
    const handles = subs.map(s => s.handle).filter(Boolean);
    for (const r of [asymR, asymL, dsl]) if (r.ok) (r.result.subassemblies || []).forEach(s => s.handle && handles.push(s.handle));
    if (ca.ok) handles.push(ca.result.handle);
    const del = await rpc('deleteEntities', { handles });
    (del.ok && del.result.ok === handles.length) ? ok('cleanup deleteEntities', JSON.stringify(del.result)) : bad('cleanup deleteEntities', JSON.stringify(del.ok ? del.result : del.error).slice(0, 200));
    const cl = await rpc('closeDrawing', {});
    ok('cleanup closeDrawing', cl.ok ? 'closed ' + cl.result.closed : JSON.stringify(cl.error).slice(0, 160));
  }

  console.log('\n' + pass + ' passed, ' + fail + ' failed');
  process.exit(fail === 0 ? 0 : 1);
})().catch(e => { console.error('ERR ' + e.message); process.exit(1); });
