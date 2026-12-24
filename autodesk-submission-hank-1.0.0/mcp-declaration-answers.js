// Answers for the MCP Publisher Declaration Form (Autodesk, Airtable), 2026-12-22.
const tools = [
  'civil3d_alignment - alignments: list/read, station <-> point conversion, create/delete, add or edit tangents and spirals, station equations, offset alignment, widening, style, report',
  'civil3d_surface - surfaces: query and read, statistics, analysis, edit points / breaklines / boundaries, volume computations',
  'civil3d_profile - profiles: query and read, edit PVIs and vertical curves, elevations',
  'civil3d_corridor - corridors: query and read, rebuild, target mapping, add or remove regions, quantity information',
  'civil3d_section - cross sections: query, sample lines, section views',
  'civil3d_pipe - pipe networks: query and read, hydraulic analysis, interference checks',
  'civil3d_assembly - assemblies: query and read, create assemblies and subassemblies',
  'civil3d_point - COGO points: query, create, edit, import and export',
  'civil3d_grading - gradings: query and read, create, delete',
  'civil3d_parcel - parcels: query and read, create, edit, reports',
  'civil3d_survey - survey: survey database, figures, observation records',
  'civil3d_plan_production - plan production: sheet sets, sheets, publish to PDF',
  'civil3d_project - project: data shortcuts and project context',
  'civil3d_standards - standards: labels and styles, standards check and fix',
  'civil3d_qc - quality checks: alignment / corridor / pipe network / surface / sheet standards',
  'civil3d_hydrology - hydrology: catchments, runoff, detention analysis',
  'civil3d_quantity_takeoff - quantity take-off: volumes, lengths, areas, material lists',
  'civil3d_superelevation - superelevation: read, set, design check, report',
  'civil3d_intersection - intersections: query and read',
  'hank_get_selection - returns the entities currently selected in the drawing',
  'civil3d_sight_distance - sight distance: stopping sight distance calculation',
  'civil3d_detention - stormwater detention: pond sizing and stage-storage calculation',
  'civil3d_slope_analysis - slope geometry calculations',
  'civil3d_cost_estimation - cost: pay item export and material cost estimate',
  'civil3d_geometry - geometry utilities: COGO inverse, bearings, curve elements, create an entity from geometry',
  'civil3d_drawing - drawing: read drawing information and settings, selection sets, new / save',
  'civil3d_coordinate_system - reads the current coordinate system information',
  'civil3d_job - background jobs: start, cancel, query',
  'civil3d_workflow - guided multi-step workflows (QA/QC, earthwork, plan production and others)',
  'civil3d_health - plugin and drawing health check (online, busy, document information)',
  'civil3d_docs - searches the offline Civil 3D help and the tool capability list',
  'civil3d_orchestrate - orchestrator that routes an intent to the most suitable domain tool',
  'civil3d_preview_action - validates and previews whether an action requires approval before it can execute; never changes the drawing',
  'civil3d_request_approval - issues a short-lived, single-use approval token for a specific destructive or ambiguous action',
  'civil3d_help - searches the installed Autodesk Civil 3D help, returns cited topics with images and videos, inspects or rebuilds the local index',
];

module.exports = {
  arch: '本地 MCP 服务器',
  toolsList: tools.join('\n'),
  externalDataSources:
    'None. The MCP server does not read any external API, database or cloud service. It reads only the drawing that is open in the local AutoCAD / Civil 3D session (through the local plugin bridge on loopback 127.0.0.1:8080) and the local files the user explicitly asks it to read or write.',
  endpoints:
    '127.0.0.1:8080 - loopback TCP JSON-RPC bridge to the local AutoCAD / Civil 3D plugin (no external network).\n127.0.0.1:3000 - loopback HTTP bridge between our own palette and the local MCP server process (internal; not exposed beyond localhost).\n<user-configured> - the OpenAI-compatible LLM endpoint that the user enters in the palette settings (URL, model and API key are supplied by the user; the app ships with no default endpoint and no key).\nNo other URLs or domains are contacted.',
  endpointConfirm: '插件使用的所有外部端点均已声明。',
  autodeskData:
    'AutoCAD drawing database: entities (lines, polylines, circles, arcs, blocks, texts, dimensions, hatches, 3D solids), layer / block / text-style tables, selection sets, drawing settings, drawing and file names, coordinate system.\nCivil 3D objects: surfaces (points, breaklines, boundaries, analysis, volumes), alignments, profiles, corridors, sections and sample lines, pipe and pressure networks, assemblies and subassemblies, COGO points, gradings, parcels, intersections, superelevation, catchments, quantity take-off results, plan-production sheet sets, survey figures and survey data, data shortcuts (project context), labels and label styles.',
  whyAccess:
    'Hank is an in-app engineering assistant. The user describes a change or a question in plain language; the tools must read the drawing to plan the step, and then read the object back to verify what was written (every write operation is verified by re-reading the object). Destructive or ambiguous actions additionally require an explicit, single-use approval token from the user. Without access to the open drawing the plugin could not do anything, and the read-back verification is what makes a silent failure visible instead of reporting a false success.',
  categories: [
    'Autodesk 产品/项目内容（模型、图纸、文档、项目记录）',
    '客户设计数据或知识产权',
    '提示文本或对话记录',
    '凭据、令牌或密钥',
    '个人数据——连接或使用元数据（IP 地址、设备信息、时间戳、工具调用日志）',
  ],
  fieldsPerCategory:
    'Autodesk product / project content: drawing entities and their properties (handle, type, layer, colour, linetype, coordinates, text content), Civil 3D object properties (surface points / breaklines, alignment and profile geometry, corridor regions, pipe network data, parcels, points), drawing settings, coordinate system, sheet data.\n' +
    'Customer design data / IP: the same drawing and model content (coordinates, elevations, surfaces, alignments, quantities, object attributes) - the user\'s design data in the open drawing.\n' +
    'Prompt text / conversation: the requests the user types in the palette and the assistant\'s replies; local chat history and the assistant\'s long-term memory notes.\n' +
    'Credentials / keys: the user\'s own LLM API key, provider, model name and base URL, stored in config.json on the user\'s machine.\n' +
    'Connection / usage metadata: local log files with timestamps, tool / method names and arguments, error messages, timing values and local file paths (plugin.log and server logs); no IP addresses or device identifiers are collected by us.',
  retentionDuration:
    'Autodesk product / project content: not retained by us - read in memory for the request and discarded when the request finishes; written back to the user\'s drawing only when the user asked for an edit.\n' +
    'Customer design data / IP: same as above - in memory only; whatever the user chooses to save stays in the user\'s own drawing or export files on the user\'s machine.\n' +
    'Prompt text / conversation: stored locally in the app folder on the user\'s machine until the user deletes it (chat history and memory files); removed on uninstall if the user chooses to delete personal data.\n' +
    'Credentials / keys: stored locally in config.json until the user clears or changes the key, or uninstalls with the "delete personal data" option.\n' +
    'Connection / usage metadata: local log files, each capped at 5 MB with at most 3 rotated backups, until the user deletes them or uninstalls.',
  retentionEvent:
    'Retention starts when the user sends a request in the palette (chat history / memory written) or when the software writes a log line. For drawing content the data is discarded when the request finishes. When the retention period ends - the user clears the chat or the memory, deletes the app data, or uninstalls with the "delete personal data" option - the files are deleted from local disk. No copy is kept by the publisher (we run no server and receive nothing).',
  age: '不——我的连接器从未接收或推断终端用户的年龄或出生日期',  minors: '不',
  llm: '是的',
  dynamic: '不',
  retentionPolicy:
    'Local only. We (the publisher) collect and retain nothing: no telemetry, no analytics, no crash reporting, no account, no server of ours in the path. All local data (chat history, memory, logs, config.json with the user\'s API key) stays in the app folder and %LOCALAPPDATA% on the user\'s machine until the user deletes it. The only outbound traffic is the request the assistant sends directly from the user\'s machine to the AI provider the user configured (or the write the user asked for, to their own files).',
  whereStored:
    'On the user\'s machine only: the install folder (C:\\Program Files\\Hank: app, config.json with the API key, chat history in exchange\\, AI memory in server\\memory\\), %LOCALAPPDATA%\\Civil3DMcpPlugin (plugin.log), plus the user\'s own drawing and export files. Nothing is stored on any publisher or Autodesk server.',
  deletion:
    'The user can delete individual items from the palette (More > cleanup) or delete the app data at any time; uninstalling from Windows Settings > Apps > Hank asks whether to delete personal data (API key, settings, projects, AI memory, knowledge base) or keep it for a future reinstall. The uninstaller removes program files, autoload entries and the scheduled task. Manual: delete the folders above.',
  certifications: 'None (no SOC 2 / ISO 27001). The software is a local desktop add-in; no data is stored on publisher servers.',
  llmFollowup:
    'Yes. Provider: the OpenAI-compatible AI provider that the USER configures in the palette settings (for example OpenAI, DeepSeek, Alibaba Qwen, Moonshot Kimi, Zhipu, MiniMax, OpenRouter, xAI, or a custom endpoint). No provider is hard-coded and no key is bundled.\n' +
    'Data sent: the instruction text the user types, information about the selected entities and the resulting values, the contents of local files the user asked the software to read, and the results of drawing operations (so the model can continue the task).\n' +
    'Purpose: so the model can plan the step, choose which CAD tools to call and answer the user.\n' +
    'Stored by the provider: unknown / governed by that provider - the request goes directly from the user\'s machine to the provider the user chose, authenticated with the user\'s own API key; it never passes through a server of the publisher and the publisher stores nothing.\n' +
    'Retention: the chosen provider\'s retention policy applies. Locally, the chat history and AI memory stay on the user\'s machine until the user deletes them (see the retention answers above).',
  compliance: [
    '所有声明的 MCP 工具都是插件功能所必需的',
    '所有外部端点均已披露',
    '不存在隐藏或未声明的网络通信',
    '该插件遵循Autodesk MCP的安全与数据使用要求',
  ],
  email: 'Jjo37@outlook.com',
};
