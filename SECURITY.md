# Security Policy / 安全政策

new-acad runs **inside your AutoCAD / Civil 3D process** and talks to an LLM using **your own API key**.
We take reports about anything that breaks that trust seriously.

## Supported versions / 支持范围

Only the latest `1.x` release receives security fixes. 只维护最新 `1.x` 版本。

| Version | Supported |
|---|---|
| latest 1.x | ✅ |
| older | ❌ (please upgrade first) |

## Reporting a vulnerability / 报告漏洞

**Please do not open a public issue for security problems.**

Use GitHub's private vulnerability reporting:
👉 **Security tab → Report a vulnerability** on https://github.com/Jjo37/new-acad

请通过 GitHub 仓库 **Security → Report a vulnerability** 私下报告，不要开公开 issue。

Helpful details / 建议附带：

- affected version (`listMethods` / `getCivil3DHealth` buildStamp or the installer version)
- which component: plugin DLL (`Civil3DMcpPlugin.dll`), relay (`server/panel-relay.js`), MCP server (`server/mcp`), installer
- steps to reproduce, expected vs actual, and any files/commands involved
- whether it involves: arbitrary file write/read outside the drawing workspace, command injection,
  credential (`config.json` API key) exposure, bypass of the approval/undo guard, or supply-chain risk

What to expect / 处理预期:

- we aim to acknowledge within a few business days (best effort, small team)
- we will confirm the finding, agree on a fix + disclosure date, and credit you unless you prefer otherwise
- fixes ship in the next patch release with a `KNOWN-ISSUES.md` / DASHBOARD note when applicable

## Please keep secrets out of reports / 别把密钥贴进报告

`config.json` stores your LLM API key locally. Redact keys, tokens and personal paths before posting
logs or screenshots. Never paste a full `config.json`.

## Scope / 范围

In scope: the installer, the C# plugin, the relay and the bundled MCP server, plus the release
pipeline in this repository.

Out of scope: vulnerabilities in AutoCAD / Civil 3D itself, third-party LLM providers, and issues that
require an attacker to already control your machine or your API key.

Good-faith research that stays within your own installation and drawings is welcome; we will not
pursue action for it.
