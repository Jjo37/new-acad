'use strict';
// method-contracts.js — 高频方法参数契约，注入 system prompt（2026-11-06）
//
// 为什么放在这里（而不是 listMethods 的返回里）：
//   实测（A/B，2026-11-06）：同一段注解
//     · 放在 listMethods 的 tool 返回里 → 模型照旧传 centerX/centerY/radius，0/3 正确
//     · 放进 system prompt             → 3/3 正确
//   模型的信任层级：system/user/tool-schema 是权威，tool 返回的文本只是参考资料，基本不遵循。
//   所以"提升注解"必须换位置，不是把描述写得更漂亮。
//
// 成本：整段约 1.5K 字符 ≈ 500 token/轮（system prompt 每轮都发）。
//   对照：28 个"真工具"要 +2,287 token/轮 —— 这条路便宜 4 倍，且不改接口、不用编译 C#。
//
// 维护纪律：
//   1. 这里只是**注解**，真相永远是 C# 实现。参数名漂移由 tools/check-method-contracts.js 拦截。
//   2. 只放"高频且模型容易错"的方法；不是全量清单（全量说明走 listMethods）。
//   3. 每条必须能说清：必填什么、可选什么、最容易错在哪、一个可照抄的例子。

// 选点依据：真实 trace（剔除探测数据后 884 次调用）里覆盖率最高的方法，
//   Top6 = 50%、Top16 = 80%。取 Top16。
const CONTRACTS = [
  { name: 'getDrawingInfo', req: [], opt: [], note: '' },
  { name: 'getEntityInfo', req: [['handle', '字符串']], opt: [], note: '' },
  {
    name: 'createCircle',
    req: [['center', '数组 [x, y]'], ['diameter', '数字']],
    opt: [],
    note: 'center 必须是数组（不是 centerX/centerY 两个字段）；diameter 是**直径**，用户说半径 R 时传 R*2',
    ex: { center: [0, 0], diameter: 100 },
  },
  {
    name: 'getEntitiesByLayer',
    req: [['layer', '字符串']],
    opt: [['maxCount', '数字'], ['offset', '数字'], ['minZ', '数字'], ['maxZ', '数字']],
    note: 'layer 为图层名精确匹配',
    ex: { layer: '道路' },
  },
  { name: 'revertEntry', req: [['seq', '数字']], opt: [['through', '布尔']], note: 'through=true 表示该条及其之后一起按逆序撤回' },
  { name: 'getSelectionDetail', req: [], opt: [], note: '' },
  { name: 'journalList', req: [], opt: [['limit', '数字']], note: '' },
  {
    name: 'auditFonts',
    req: [],
    opt: [['path', '字符串（绝对路径）'], ['deep', '布尔'], ['maxEntities', '数字'], ['refresh', '布尔']],
    note: '字体体检：列出本机找不到的 SHX/TrueType 字体（角色 primary|bigfont、受影响文字数、是否含中文、建议替代）。不给 path 就查当前图纸；只读',
    ex: {},
  },
  {
    name: 'openDrawing',
    req: [['path', '字符串（绝对路径）']],
    opt: [['readOnly', '布尔'], ['auditFonts', '布尔'], ['fontFallback', '字符串 auto|none|某个.shx']],
    note: '返回 fontAudit.missingCount>0 = 本机缺字体：图纸数据没丢，但屏幕显示和文字外框(bbox)会按替代字体变化 —— 必须把 missing 里的字体名如实告诉用户',
    ex: { path: 'D:\\proj\\plan.dwg' },
  },
  { name: 'closeDrawing', req: [], opt: [['name', '字符串'], ['force', '布尔']], note: '有未保存路径的图默认拒绝；force=true 先存盘再关' },
  { name: 'getCivil3DHealth', req: [], opt: [], note: '' },
  { name: 'newDrawing', req: [], opt: [['templatePath', '字符串']], note: '' },
  { name: 'listTexts', req: [], opt: [['layer', '字符串'], ['maxCount', '数字'], ['offset', '数字']], note: '' },
  { name: 'setEntityLayer', req: [['layer', '字符串']], opt: [], note: '需要 handle 参数时用 handles 或 handle，见方法描述' },
  { name: 'analyzeLayer', req: [['layer', '字符串']], opt: [], note: '' },
  { name: 'createLayer', req: [['name', '字符串']], opt: [['color', '数字']], note: '' },
  {
    name: 'offsetEntity',
    req: [['handle', '字符串'], ['distance', '数字']],
    opt: [['layer', '字符串']],
    note: '',
    ex: { handle: '1A2B', distance: 20 },
  },
  { name: 'getLayers', req: [], opt: [], note: '' },
  {
    name: 'profileAddCurve',
    req: [['alignmentName', '字符串'], ['profileName', '字符串'], ['pviStation', '数字'], ['length', '数字']],
    opt: [['curveType', '字符串（默认 symmetric_parabola）']],
    note: '竖曲线作用在已有 PVI 上：pviStation 是该 PVI 的桩号，曲线长度参数叫 length（**不是 radius**）；**没有 passThroughX/passThroughY 这回事**（老描述写错了）',
    ex: { alignmentName: 'MAIN', profileName: 'FG-DESIGN', pviStation: 611.65, length: 247.69 },
  },
  {
    name: 'profileAddPvis',
    req: [['alignmentName', '字符串'], ['profileName', '字符串'], ['items', '数组 [{station, elevation, curveLength?}]']],
    opt: [],
    note: '批量加变坡点；curveLength>0 时同时建对称抛物线竖曲线。profileName 必须**已存在**（本方法不新建 profile），先用 createProfileFromSurface 或复用现有 profile',
    ex: { alignmentName: 'MAIN', profileName: 'FG-DESIGN', items: [{ station: 0, elevation: 1161.077, curveLength: 0 }] },
  },
  {
    name: 'createTypicalSection',
    req: [
      ['halfCarriage', '数字（米，中心线→ETW）'],
      ['layers', '数组 [{name?, thickness}]，自上而下 1–4 层'],
    ],
    opt: [
      ['assemblyName', '字符串（给了就直接挂到该装配）'],
      ['subassemblyName', '字符串'],
      ['shoulderWidth', '数字（默认 1.0）'],
      ['driveFall', '数字（默认 -0.03，向外为负）'],
      ['shoulderFall', '数字（默认 -0.04）'],
      ['ditch', '对象 {outerWidth, innerWidth, netDepth, bottomThickness?}；省略/null = 无沟'],
      ['daylight', '对象 {side:"cut"|"fill", ratio, height}；固定坡率坡面（不跟曲面）'],
      ['side', 'Left|Right|Both（默认 Both）'],
      ['insertX', '数字'],
      ['insertY', '数字'],
    ],
    note: '典型横断面→一个 SAC 部件（标准子部件挂不成链，**不要**用 createSubassembly 逐个拼）。建前自证环闭合+面积，不过就拒；返回 section.shapeAreas（area/expected/deviation）与 section.totalHalfWidth。左右不对称就调两次：先 side:"Right" 带沟，再 side:"Left" 不带沟。daylight 是固定坡率（割/填），要跟曲面的动态放坡只能 buildSACSubassembly 写 LinkSlopeToSurface',
    ex: {
      assemblyName: 'ASM-TYPICAL', side: 'Both', halfCarriage: 2.5, shoulderWidth: 1.0, driveFall: -0.03, shoulderFall: -0.04,
      layers: [{ name: 'HRS-WC', thickness: 0.03 }, { name: 'BASE', thickness: 0.2 }],
      ditch: { outerWidth: 1.4, innerWidth: 0.8, netDepth: 1.0, bottomThickness: 0.3 },
    },
  },
];

function fmt(rows) {
  return rows.map(([n, t]) => n + '=' + t).join(', ');
}

/** 渲染成注入 system prompt 的文本块 */
function renderContracts() {
  const lines = ['', '=== 常用方法参数契约（params 严格按此填；参数名自创会直接调用失败）==='];
  for (const c of CONTRACTS) {
    const parts = [];
    if (c.req.length) parts.push('必填 ' + fmt(c.req));
    if (c.opt.length) parts.push('可选 ' + fmt(c.opt));
    if (!parts.length) parts.push('无参数（params 传 {}）');
    lines.push(c.name.padEnd(20) + parts.join('；') + (c.note ? '｜' + c.note : ''));
    if (c.ex) lines.push(' '.repeat(20) + '例：' + JSON.stringify(c.ex));
  }
  lines.push('注意：以上方法契约已在此列明，调用它们前不必再调 listMethods 确认。');
  return lines.join('\n');
}

/** 只有名字的集合，供门禁比对 */
function contractNames() {
  return CONTRACTS.map((c) => c.name);
}

module.exports = { CONTRACTS, renderContracts, contractNames };
