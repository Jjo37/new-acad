#!/usr/bin/env node
'use strict';
/**
 * test-llm-sse.js — 2026-11-30
 *
 * 为什么需要这个测试：
 *   有的自建网关（vLLM / 校内 aigw 等）即使请求里写 stream:false，也照样回 SSE
 *   （`data: {...}\n\n`）。llm-agent.js 的 postJson 本来是「收完整个 body 再 JSON.parse」，
 *   遇到这种服务就报 `LLM 响应解析失败: data: {...}`。
 *
 * 修法是在 postJson 里加一层 SSE 兜底，而**成功路径必须一个字节都不变**。
 * 所以这里同时钉住两件事：
 *   A. 正常 JSON 响应：改前改后返回体必须逐字节一致（回归）
 *   B. SSE 响应：能聚合出与「非流式等价响应」相同的结果（含分片 tool_calls）
 *
 * 跑法：node server/test-llm-sse.js
 */

const http = require('http');
const assert = require('assert');
const path = require('path');

const AGENT = path.join(__dirname, 'llm-agent.js');
const { parseSseChatCompletion, callLLM } = require(AGENT);

let pass = 0, fail = 0;
function ok(name, fn) {
  try { fn(); pass++; console.log('PASS  ' + name); }
  catch (e) { fail++; console.log('FAIL  ' + name + '\n        ' + (e && e.message)); }
}
async function okAsync(name, fn) {
  try { await fn(); pass++; console.log('PASS  ' + name); }
  catch (e) { fail++; console.log('FAIL  ' + name + '\n        ' + (e && e.message)); }
}

// ---------- A. 纯函数：SSE 聚合 ----------

ok('A1 纯文本流：delta.content 逐块累加', () => {
  const raw = [
    'data: {"id":"c1","object":"chat.completion.chunk","model":"m","choices":[{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":null}]}',
    '',
    'data: {"choices":[{"index":0,"delta":{"content":"你好"},"finish_reason":null}]}',
    '',
    'data: {"choices":[{"index":0,"delta":{"content":"，世界"},"finish_reason":"stop"}]}',
    '',
    'data: [DONE]',
    '',
  ].join('\n');
  const out = parseSseChatCompletion(raw);
  assert.strictEqual(out.choices.length, 1);
  assert.strictEqual(out.choices[0].message.role, 'assistant');
  assert.strictEqual(out.choices[0].message.content, '你好，世界');
  assert.strictEqual(out.choices[0].finish_reason, 'stop');
  assert.strictEqual(out.id, 'c1');
  assert.strictEqual(out.model, 'm');
});

ok('A2 CRLF 分帧 + data 无空格 + event 行 + 注释行', () => {
  const raw = [
    ': keep-alive',
    'event: message',
    'data:{"choices":[{"index":0,"delta":{"content":"A"}}]}',
    '',
    'event: message',
    'data: {"choices":[{"index":0,"delta":{"content":"B"},"finish_reason":"stop"}]}',
    '',
    'data: [DONE]',
  ].join('\r\n');
  const out = parseSseChatCompletion(raw);
  assert.strictEqual(out.choices[0].message.content, 'AB');
  assert.strictEqual(out.choices[0].finish_reason, 'stop');
});

ok('A3 分片 tool_calls：按 index 聚合、name 只取首次、arguments 拼接', () => {
  const raw = [
    'data: {"choices":[{"index":0,"delta":{"role":"assistant","content":""}}]}',
    '',
    'data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_1","type":"function","function":{"name":"cadCall","arguments":""}}]}}]}',
    '',
    'data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"{\\"method\\":\\"getCivil"}}]}}]}',
    '',
    'data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"function":{"arguments":"3DHealth\\",\\"args\\":{}}"}}]}}]}',
    '',
    'data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":1,"id":"call_2","type":"function","function":{"name":"calc","arguments":"{}"}}]}}]}',
    '',
    'data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}',
    '',
    'data: [DONE]',
  ].join('\n');
  const out = parseSseChatCompletion(raw);
  const msg = out.choices[0].message;
  assert.ok(Array.isArray(msg.tool_calls), 'tool_calls 应该存在');
  assert.strictEqual(msg.tool_calls.length, 2);
  assert.strictEqual(msg.tool_calls[0].id, 'call_1');
  assert.strictEqual(msg.tool_calls[0].function.name, 'cadCall');
  const parsedArgs = JSON.parse(msg.tool_calls[0].function.arguments);
  assert.strictEqual(parsedArgs.method, 'getCivil3DHealth');
  assert.deepStrictEqual(parsedArgs.args, {});
  assert.strictEqual(msg.tool_calls[1].id, 'call_2');
  assert.strictEqual(msg.tool_calls[1].function.name, 'calc');
  assert.strictEqual(out.choices[0].finish_reason, 'tool_calls');
});

ok('A4 单个坏块被跳过，其余照常聚合', () => {
  const raw = [
    'data: {"choices":[{"index":0,"delta":{"content":"好"}}]}',
    'data: {"choices":[{"index":0,"delta":{"content":',      // 坏块（被网关截断）
    'data: {"choices":[{"index":0,"delta":{"content":"了"}}]}',
    'data: [DONE]',
  ].join('\n');
  const out = parseSseChatCompletion(raw);
  assert.strictEqual(out.choices[0].message.content, '好了');
});

ok('A5 完全没有数据块 → 明确报错（不静默返回空）', () => {
  assert.throws(() => parseSseChatCompletion('data: [DONE]\n\n'), /\[DONE\]/);
  assert.throws(() => parseSseChatCompletion('event: ping\n\n'), /data/);
});

ok('A6 usage 透传（有就带，没有不塞）', () => {
  const raw = [
    'data: {"choices":[{"index":0,"delta":{"content":"x"}}]}',
    'data: {"choices":[{"index":0,"delta":{},"finish_reason":"stop"}],"usage":{"prompt_tokens":1,"completion_tokens":2,"total_tokens":3}}',
    'data: [DONE]',
  ].join('\n');
  const out = parseSseChatCompletion(raw);
  assert.deepStrictEqual(out.usage, { prompt_tokens: 1, completion_tokens: 2, total_tokens: 3 });
});

// ---------- B. 端到端：本地假网关（经 postJson） ----------

function startServer(handler) {
  return new Promise((resolve) => {
    const srv = http.createServer(handler);
    srv.listen(0, '127.0.0.1', () => resolve({ srv, port: srv.address().port }));
  });
}

const PLAIN = {
  id: 'chatcmpl-plain', object: 'chat.completion', created: 1796037282, model: 'plain-model',
  choices: [{ index: 0, message: { role: 'assistant', content: '你好' }, finish_reason: 'stop' }],
  usage: { prompt_tokens: 3, completion_tokens: 4, total_tokens: 7 },
};

(async () => {
  const seen = { body: null, auth: null };

  // 假网关：/v1/chat/completions —— 按 mode 决定回 JSON 还是 SSE
  let mode = 'json';
  const { srv, port } = await startServer((req, res) => {
    let b = '';
    req.on('data', (c) => (b += c));
    req.on('end', () => {
      seen.body = b;
      seen.auth = req.headers.authorization;
      if (mode === 'json') {
        res.writeHead(200, { 'Content-Type': 'application/json' });
        return res.end(JSON.stringify(PLAIN));
      }
      if (mode === 'sse') {
        res.writeHead(200, { 'Content-Type': 'text/event-stream' });
        res.write('data: {"id":"chatcmpl-sse","object":"chat.completion.chunk","model":"gw-model","choices":[{"index":0,"delta":{"role":"assistant","content":""},"finish_reason":null}]}\n\n');
        res.write('data: {"choices":[{"index":0,"delta":{"content":"你"},"finish_reason":null}]}\n\n');
        res.write('data: {"choices":[{"index":0,"delta":{"content":"好"},"finish_reason":null}]}\n\n');
        res.write('data: {"choices":[{"index":0,"delta":{"tool_calls":[{"index":0,"id":"call_x","type":"function","function":{"name":"cadCall","arguments":"{\\"method\\":\\"ping\\"}"}}]}}]}\n\n');
        res.write('data: {"choices":[{"index":0,"delta":{},"finish_reason":"tool_calls"}]}\n\n');
        return res.end('data: [DONE]\n\n');
      }
      res.writeHead(200, { 'Content-Type': 'text/html' });
      res.end('<html>gateway error page</html>');
    });
  });

  const cfg = { provider: 'custom', baseUrl: 'http://127.0.0.1:' + port + '/v1', apiKey: 'sk-test', model: 'test-model', thinking: 'auto' };
  const msgs = [{ role: 'user', content: 'hi' }];

  await okAsync('B1 整包 JSON：返回值与响应体逐字节一致（回归，行为不变）', async () => {
    mode = 'json';
    const out = await callLLM(cfg, msgs, 5000, 'test-model', null, null);
    assert.strictEqual(JSON.stringify(out), JSON.stringify(PLAIN));
  });

  await okAsync('B2 请求体里显式带 stream:false', async () => {
    mode = 'json';
    await callLLM(cfg, msgs, 5000, 'test-model', null, null);
    const body = JSON.parse(seen.body);
    assert.strictEqual(body.stream, false, 'stream 必须是 false');
    assert.ok(Array.isArray(body.tools) && body.tools.length > 0, 'tools 不能被弄丢');
  });

  await okAsync('B3 授权头保持 "Bearer <key>"（不被脱敏污染）', async () => {
    mode = 'json';
    await callLLM(cfg, msgs, 5000, 'test-model', null, null);
    assert.strictEqual(seen.auth, 'Bearer sk-test');
  });

  await okAsync('B4 网关强制回 SSE：自动聚合出 chat 形状', async () => {
    mode = 'sse';
    const out = await callLLM(cfg, msgs, 5000, 'test-model', null, null);
    const msg = out.choices[0].message;
    assert.strictEqual(msg.content, '你好');
    assert.ok(Array.isArray(msg.tool_calls) && msg.tool_calls.length === 1);
    assert.strictEqual(msg.tool_calls[0].function.name, 'cadCall');
    assert.deepStrictEqual(JSON.parse(msg.tool_calls[0].function.arguments), { method: 'ping' });
    assert.strictEqual(out.choices[0].finish_reason, 'tool_calls');
  });

  await okAsync('B5 LLM_SSE_FALLBACK=0 时回可读错误（可一键退回老行为）', async () => {
    mode = 'sse';
    const old = process.env.LLM_SSE_FALLBACK;
    process.env.LLM_SSE_FALLBACK = '0';
    try {
      await assert.rejects(
        () => callLLM(cfg, msgs, 5000, 'test-model', null, null),
        /LLM_SSE_FALLBACK=0/,
      );
    } finally {
      if (old === undefined) delete process.env.LLM_SSE_FALLBACK; else process.env.LLM_SSE_FALLBACK = old;
    }
  });

  await okAsync('B6 非 JSON 非 SSE（例如网关 HTML 错误页）：仍然如实报错', async () => {
    mode = 'html';
    await assert.rejects(
      () => callLLM(cfg, msgs, 5000, 'test-model', null, null),
      /LLM 响应解析失败/,
    );
  });

  srv.close();
  console.log('\n' + (fail === 0 ? '[OK] ' : '[FAIL] ') + pass + ' passed, ' + fail + ' failed');
  process.exit(fail === 0 ? 0 : 1);
})();
