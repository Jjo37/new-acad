# new-acad

> An **in-app AI engineering assistant** for AutoCAD / Civil 3D — it brings its own brain and talks to CAD directly; you just bring a model key

<img width="2559" height="1527" alt="7737cd704fa6285a2eee404c4bcbb29b" src="https://github.com/user-attachments/assets/44222c84-59b7-42f3-ac08-f2b4a359d69b" />

[中文](README.md) | **English**

[![M8ven Verified](https://m8ven.ai/badge/mcp/jjo37/new-acad?variant=verified)](https://m8ven.ai/mcp/jjo37/new-acad?s=readme)

<a href="https://aiagentsdirectory.com/agent/new-acad" target="_blank" rel="noopener" title="Discover new-acad on AI Agents Directory">
  <img src="https://aiagentsdirectory.com/featured-badge.svg?v=2024" alt="new-acad - Featured on AI Agents Directory" width="200" height="50" />
</a>

This is not "yet another pile of CAD tools for an AI". It is **an agent that understands Civil 3D engineering practice, living inside CAD**.
The built-in agent exposes **exactly 2 tools** to the model (call the plugin, call MCP) — **none of the 448 CAD methods are handed to the model directly**. A layer of engineering judgement decides **which channel** a task should take.

| Layer | What it is | Why it matters |
|---|---|---|
| **Brain** | Built-in standalone agent: own LLM proxy + context compaction + long-term memory | **No external platform** — no vendor cloud, no Claude Desktop, no gateway. Just your own API key |
| **Nerves** | Palette ↔ plugin **persistent TCP channel** (with a **job channel** and a **file channel**) | Built for real CAD work: multi-minute corridor rebuilds queue up instead of timing out; >500 records go through a file, not the chat |
| **Socket** | **274** MCP tools (`:3000`) | A compatibility exit: any MCP client (Claude Desktop, Cursor…) can plug in. Palette/agent atomic operations use TCP; only whitelisted high-level tools (wizards / docs / standards) go through MCP, on the same plugin backend |

> **About the UI language**: I'm a Chinese developer. When I built this plugin my head was entirely in "how will Chinese users use it" — it genuinely never crossed my mind that language was even a thing. Then someone picked English in the installer and got a fully Chinese UI; that's how I found out.
> Fixed in v1.4.0: **whatever language you choose in the setup wizard is what you get** — and you can switch it any time from inside the palette.
> The UI currently ships in **Chinese and English only** (no third language). The "Automatic (follow system)" rule: Chinese system → Chinese; any other language → English.

---

## What is this

new-acad is made of three parts:

| Component | Path | What it does |
|-----------|------|--------------|
| **C3D plugin** (C#) | `plugin/AcBridge-v24/` | Runs inside the AutoCAD / Civil 3D process and executes the real drafting and Civil 3D APIs. Exposes a TCP JSON-RPC service (default `:8080`). |
| **Palette + relay** (Node) | `plugin/AcBridge-v24/src/HankPalette.cs`, `server/` | The palette lives inside Civil 3D. The relay is the hub: it forwards your natural-language request to the LLM, turns the LLM's tool calls into plugin calls, and streams results back to the palette. |
| **MCP server** (Node + TypeScript) | `server/mcp/` | 274 MCP tools on `:3000` (aliases on; default stdio exposure is 35 canonical unless `CIVIL3D_ENABLE_TOOL_ALIASES=true`) — usable from any MCP-capable client, not just this palette.; static manifest of the 35 canonical tools exposed by default: `server/mcp/mcp-manifest.json` (runtime source of truth is `GET /tools`) |

### Two AI modes

| Mode | Description |
|------|-------------|
| `llm` (**default**) | The relay ships its own LLM agent (OpenAI-compatible). Bring your own API key and it runs **without any external platform**. The installer wizard supports DeepSeek / OpenAI / Qwen (DashScope) / Kimi / Zhipu / MiniMax / OpenRouter / xAI / custom endpoints. |
| `openclaw` | Point the palette at your own agent platform / gateway (advanced, needs your own token + session config). |

---

## Capabilities

| Area | What you can do |
|------|-----------------|
| **Entities** | Inspect selection, read properties, filter by layer / block / type / elevation range; change color and layer, move, rotate, scale, copy, mirror, delete; batch endpoints take an array of handles and process N objects in one call |
| **Drafting** | Lines, circles, arcs, polylines, rectangles, text, dimensions, hatches |
| **3D** | Primitives (box / cylinder / sphere / cone / wedge / torus); extrude, revolve, sweep, loft (real API chain); NURBS surface creation & control-point editing, surface thickening; boolean union / subtract (intersection emulated via double subtraction), interference check; volume and mass properties |
| **Civil 3D domains** | **Surfaces** (create, bulk point import via the file channel); **alignments** (styles, label sets, station lookup); **profiles / profile views** (styles and band sets); **assemblies & subassemblies** (including AI-generated SAC subassemblies: write XAML → pack `.pkt` → import); **corridors** (one-shot creation, region editing, corridor surfaces); **grading / pipe networks / catchments / intersections / data shortcuts**; **parcels** (list, area/perimeter, report export, rename and restyle; **creating or deleting a parcel must be done in the Civil 3D UI**); quantity take-off and cost estimation |
| **Layers / blocks / xrefs** | Create, rename, read/write properties, wblock, attach xrefs |
| **File channel** | Read `docx` / `xlsx` / `pptx` / `zip` plus legacy `doc` / `xls` (built-in OLE2 / BIFF8 parsing — **no Office, no extra dependencies**); list directories; write inside a sandboxed workspace; open / create / save drawings (semi-automated multi-drawing workflow) |
| **Selection** | The selection is snapshotted automatically when you send a command, and tagged with the drawing name — switching drawings never picks up a stale selection |
| **Tasks & memory** | Multi-step task plans, real abort/cancel, selective cleanup, keyword-injected long-term AI memory |
| **Knowledge base** (your references) | Drop your **specs / drawing notes / calculation rules / project conventions** into `user-knowledge/` (open it from the palette: "More -> Open knowledge folder"); say **"organize the knowledge base"** once and the AI extracts text, builds the index `_index.md` and cites it on demand; **scanned PDFs go through Windows OCR** (md/txt/csv/Word/Excel/PPT/PDF) |
| **Multi-source knowledge** (read-only) | Already have spec folders? No need to copy them in — list them under `knowledgeSources` in `config.json` (multiple, labelled). **Source folders are never written to**; cache/index live elsewhere; system folders, network paths and key files are skipped. |
| **Verifiable action log** (v1.7) | Every request is logged as structured JSONL (`readTrace` / `traceStats`, with result digest and duration); `tools/replay.js` replays and diffs (read-only drift = fail, mutating = expected, errors compared by code); `assertChecks` asserts entities, counts, length/area/radius/vertex count and "surface built". Failures now surface the **real exception**, not just "unexpected error" |
| **Large-drawing context** (v1.7) | `summarizeDrawing` produces a budget-capped picture (layers + spatial grid + global counts; a 15k-entity drawing summarises to ~3 KB); oversized results are auto-trimmed **without breaking their shape** (arrays truncated to a prefix plus a `_summarized` note) — ask for everything with `fullResult:true` |
| **Earthwork toolkit** (v1.7) | Corridor earthwork `computeCorridorEarthwork` (grid + station banding, **0.1%** off Civil 3D's surface-volume method in testing); **grading optimisation** `optimizeGrading` (max slope + platform levels + retaining walls/steps via `walls` + optional cut/fill balance → generates a design surface and builds it as a TIN); site mass haul `computeSiteMassHaul` (surfaces → per-station cut/fill → balanced sections, nearest pairing, free/overhaul haul, waste/borrow) |
| **Startup behaviour** (v1.19.0) | MCP-only users can clear **"Show the panel at startup"**: the choice persists across restarts; the MCP bridge and background service still start, only the panel stays hidden — open it any time with `HANK_SHOW` |
| **Palette behaviour** (v1.18.1) | The palette remembers its **position / size / dock side** (next CAD session it comes back where you left it — even if you never close the palette and just quit CAD); press **F1** while the palette has focus to open the bundled manual (F1 in the drawing area still belongs to AutoCAD) |

---

## Architecture

```
   Palette (C#, embedded Civil 3D palette set)
      │  HTTP  POST :19876/send
      ▼
   relay (server/panel-relay.js)
      │  ├─ llm mode: built-in LLM agent (OpenAI-compatible) + tool loop
      │  └─ openclaw mode: your own agent platform
      │  HTTP  POST :19876/tcp   (JSON-RPC 2.0 bridge)
      ▼
   C3D plugin (Civil3DMcpPlugin.dll, TCP :8080)  ←→  AutoCAD / Civil 3D database

   MCP client ──POST :3000/execute──▶ MCP server (server/mcp, 274 tools)
                                            └──▶ same plugin underneath
```

**Ports** (configurable via `config.json` or environment variables): plugin `8080` · MCP `3000` · relay `19876`

---

## Requirements

- **Windows**
- **AutoCAD 2025 / 2026 / 2027** (licensed copy — bring your own). With **Civil 3D 2025 / 2026 / 2027** installed you get the full civil toolkit (alignments / surfaces / corridors / pipe networks); on plain AutoCAD those Civil 3D-only methods return `CIVIL3D.CIVIL_NOT_INSTALLED`, while drafting, layer, block and file-I/O methods keep working
- An **LLM API key** (the only thing you must supply in the default mode)
- Runtime prerequisites (Node, etc.) are handled by the installer

> ⚠️ **2024 and earlier are not supported.** AutoCAD / Civil 3D 2024 and older still run on .NET Framework 4.8, which is incompatible with the plugin's .NET assemblies.
>
> 📦 **The installer ships two plug-in builds (since v1.15.0):** **net8** for 2025 / 2026 (R25.x) and **net10** for 2027 and later (R26.0+). The installer picks by host version — nothing for you to choose. To flip it by hand: `tools\switch-runtime.ps1 -Runtime net8|net10` (add `status` to see which one is active).
>
> 📌 **Plain AutoCAD note (since the v1.12.0 corrected build):** on a plain-AutoCAD host the plugin runs normally; Civil 3D-only methods return `CIVIL3D.CIVIL_NOT_INSTALLED` instead of failing silently or reporting an internal error.
>
> 🔁 **Upgrade / reinstall (since v1.18.1):** installing a new build first **removes the autoload wiring left by the old build** (`Applications` registry key / `Hank.lsp` in the host Support folder / the load line in `acad.lsp`) and then writes it again — equivalent to "uninstall old, install new", but **other hosts are untouched** and **the rest of your `acad.lsp` is left alone**.
>
> 🗂 **Several AutoCAD / Civil 3D versions side by side:** the wizard lists every supported host on the machine and lets you pick (Enter = install to all, and it tells you which ones were skipped and why); after that, `manage-hosts.bat` in the install folder can add another version or remove a single one.

> This project is **not an Autodesk product** and is neither affiliated with nor endorsed by Autodesk.

### Outside Chinese locales / international users

- **UI and AI follow your language.** The interface picks English unless the system locale is Chinese; the AI answers in the language of your latest message, even though the internal knowledge base is written in Chinese.
- **Coordinate files accept both decimal separators.** Point import (`pnezd` `penz` `xyzd` `xyz`) takes `1234.56` and `1234,56` alike (German/French style), and a value it cannot read is reported as an error naming the line — never silently misread. Exported CSV always uses the decimal point.
- **Times are shown in your local timezone.** Records are stored in UTC internally and rendered in the machine timezone.
- **What undo promises.** The action journal (`journalList` / `revertEntry`) only claims to revert **plain AutoCAD entities**; Civil 3D objects (alignments, surfaces, corridors, pipe networks) are marked "cannot be reverted" instead of pretending.

---

## Quick start

> Don't want to build it yourself? Grab `setup.exe` from the [Releases](https://github.com/Jjo37/new-acad/releases) page (installer only — no portable zip is published).

```
1. Make sure AutoCAD 2025 / 2026 / 2027 is installed (add Civil 3D for the full civil toolkit)
2. Double-click install.bat  (recommended — bypasses the PowerShell execution policy)
   or: right-click install.ps1 → Run with PowerShell
3. Step 11 of the wizard: pick your LLM provider and paste your API key
4. Launch AutoCAD / Civil 3D — the installer already registered autoload (Applications key + acad.lsp), so the plugin starts and shows its palette
5. Just type into the palette: "raise the selected polyline by 0.5 m"
```

**Uninstall**

- Installed via the installer: remove `new-acad` from Windows *Apps & features* (or Start menu → Uninstall new-acad; it runs the Inno Setup uninstaller)
- Portable zip: run `uninstall.ps1` (removes the autostart task, the `Hank.lsp` autoload entry and leftover processes)

---

## Docs for your AI agent

This project is literally about letting AI drive CAD, so it ships a handover manual written for AI agents:

- [`ONBOARDING.md`](ONBOARDING.md) (Chinese) — environment self-checks (plugin / relay / MCP ports), correct way to call tools, troubleshooting, method-call priority. Point your agent at this file and it knows where to start.
- `使用手册.html` (Chinese) — end-user manual for the palette
- [`knowledge/image-to-cad.en.md`](knowledge/image-to-cad.en.md) — image / drawing → CAD guide (tracing, dimension recognition, common misreads)

---

## Build & package

```powershell
# Build the plugin (output: plugin/AcBridge-v24/Civil3DMcpPlugin.dll)
# Use this script. A bare `dotnet build -o` produces a 4 KB empty shell DLL
# (no types at all — NETLOAD loads it silently and nothing works).
powershell -ExecutionPolicy Bypass -File build-plugin.ps1

# Building needs the Autodesk managed assemblies (AcDbMgd / AecBaseMgd / AeccDbMgd ...)
# dropped into C_References/  (gitignored, not distributed with this repo)

# Distribution folder / installer
powershell -ExecutionPolicy Bypass -File build-dist.ps1        # → dist/
powershell -ExecutionPolicy Bypass -File build-installer.ps1   # → installer (needs Inno Setup)
```

**The DLL is locked while Civil 3D is running** — close Civil 3D before building.

---

## Repository layout

```
new-acad/
├── plugin/
│   ├── AcBridge-v24/
│   │   ├── src/            C# sources (55 files: plugin + palette)
│   │   └── Civil3DMcpPlugin.dll  ← build output (not shipped in this repo)
│   └── Hank.lsp            Civil 3D autoload script (NETLOADs the plugin)
├── server/
│   ├── panel-relay.js      palette hub (:19876) + /tcp JSON-RPC bridge
│   ├── relay-launcher.js   relay watchdog (auto-restart + crash log)
│   ├── llm-agent.js        built-in LLM agent (OpenAI-compatible, tool loop, context compaction)
│   ├── cad-tools.js        the AI's only tool entry point
│   ├── file-tools.js       file channel (document readers / sandboxed writes)
│   ├── sacred-mcp.js       MCP server launcher (:3000)
│   └── mcp/                MCP server (TS sources + build output + 274 tools)
├── tools/                  environment checks, port checks, self-tests, scanners
├── knowledge/              user-facing docs (image → CAD guide)
├── install.bat / install.ps1 / uninstall.ps1 / uninstall-pre.ps1
├── config.json             local config (ports / tokens / LLM settings) — gitignored
└── ONBOARDING.md           onboarding guide for AI agents
```

---

## Known limitations

- **14 methods fall back to the command channel** (managed-API gaps): of these, **10 dispatch a command and return "queued" with no synchronous result** (`renderScene`/`undoDrawing`/`redoDrawing`/data shortcuts/SSA), **3 can be verified** (`setVisualStyle`/`selectByCriteria`/`selectEntities`), and `runLisp` returns nothing by design; a 25 s timeout guard applies. `trimEntity`/`extendEntity`/`overkillEntities` no longer dispatch anything (use their `*Geo` versions)
- The plugin DLL is locked while Civil 3D runs — close it before rebuilding
- The palette receives replies over **SSE push** (`/replies/stream`) — not polling. Status and task progress are pushed in real time too (the 10 s `/status` poll is only a fallback for dropped connections)
- A few Civil 3D features are not wrapped by the managed API; the AI replies with an explicit `NOT_SUPPORTED` plus UI guidance: **grading group editing**, **parcel lot-line sliding (area adjustment)**, **parcel creation**, **parcel deletion**. Do not retry with different parameters — follow the guidance and do it in the UI (reading parcels, area/perimeter, reports, rename and restyle all work) — see `ONBOARDING.md`
- Grading optimisation is positioned as a **preliminary design-surface generator**: minimum drainage slope is expressed as a platform tilt, retaining walls/steps are declared via `walls`; multi-tier walls, utility conflicts and similar constraints still need human review
- Corridor regeneration is inherently slow (30 s – 10 min of internal regeneration); other requests queue briefly meanwhile (`HOST_BUSY`, recovers automatically)

---

## License & credits

- Released under the **MIT License** — see [`LICENSE`](LICENSE)
- **Upstream credit**: [Civil3D-mcp](https://github.com/Sacred-G/Civil3D-mcp) (MIT License).
  This repository references its open-source implementation under `server/mcp/`; the original license text is kept at `server/mcp/LICENSE`.
- Third-party components and dependencies: [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md)
