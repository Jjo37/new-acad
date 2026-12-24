// Content for the Autodesk App Store listing edit (Hank v1.0.0). Written 2026-12-22.
module.exports = {
  name: 'Hank',

  shortDescription:
    'AI engineering assistant inside AutoCAD and Civil 3D: describe the work in plain language and it reads the drawing, builds geometry and quantifies the result. Your own model key, everything local.',

  description: [
    '<p>Hank is an assistant that lives inside AutoCAD and Civil 3D. You type what you need - in the palette or through MCP - and Hank works out which CAD operations to call, runs them on the real drawing and reads the result back to confirm it.</p>',
    '<p>&nbsp;</p>',
    '<p>TALKS TO THE DRAWING, NOT A WEB PAGE</p>',
    '<p>448 CAD methods - lines, polylines, blocks, layers, surfaces, alignments, profiles, corridors, points, parcels, pipes, grading, quantities, plots - reachable in plain language. Every write step is verified by reading the object back, so a silent failure is reported as a failure instead of a success.</p>',
    '<p>&nbsp;</p>',
    '<p>BRINGS ITS OWN BRAIN</p>',
    '<p>A built-in agent with its own LLM proxy, context compaction and long-term memory. No vendor cloud: you supply your own OpenAI-compatible model key; the app ships with no credentials and sends nothing to our servers.</p>',
    '<p>&nbsp;</p>',
    '<p>MCP READY</p>',
    '<p>Exposes 35 canonical tools over stdio so any MCP client can plug in. A JSON manifest is provided.</p>',
    '<p>&nbsp;</p>',
    '<p>WORKS ON A REAL PROJECT</p>',
    '<p>Long operations (for example corridor rebuilds) queue on a job channel instead of timing out, and large results go through a file channel.</p>',
    '<p>&nbsp;</p>',
    '<p>CHINESE AND ENGLISH UI</p>',
    '<p>Switchable in the palette or from the installer. The bundled user guide works offline - press F1 on the Hank ribbon button, or inside the palette.</p>',
    '<p>&nbsp;</p>',
    '<p>SUPPORTED HOSTS</p>',
    '<p>AutoCAD and Civil 3D 2025-2027 (Windows x64). The installer carries both runtime segments (net8 for R25.x, net10 for R26.0+) and picks the right one per host. It can wire the plugin into several AutoCAD versions on the same machine at once, and uninstalls cleanly.</p>',
  ].join('\n'),

  version: '1.0.0',

  versionDescription: [
    'Version 1.0.0 - first release under the name Hank (the same code base as the 1.21.x builds; the version numbering was re-baselined for this listing).',
    '',
    '- Renamed to Hank: installer, Start menu, uninstaller, autoloader bundle (Hank.bundle), dialogs and documentation.',
    '- New black-and-white app icon (speech bubble with a geometric H), per the publisher icon guidelines; the installer carries the same icon.',
    '- New Hank ribbon tab with a large button that opens the assistant. Hover shows the tooltip; F1 opens the bundled offline user guide.',
    '- High-DPI fix: the palette default size now scales with the display, so the status bar and the input box are no longer clipped at 150% scaling.',
    '- Installer carries both runtime segments (net8 for AutoCAD / Civil 3D 2025-2026, net10 for 2027) and selects the right one per host.',
    '- 448 CAD methods, 35 canonical MCP tools, verified write operations, dependency security upgrades.',
  ].join('\n'),

  usageDescription: [
    '<p>Open the palette with the command HANK_SHOW, with the Hank button on the ribbon, or simply start AutoCAD or Civil 3D - the palette opens automatically. Type the task in plain language, for example "change the colour of all points on layer GCD by elevation", "build a surface from points.csv" or "move the selected blocks 10 units north". The assistant inspects the drawing, plans the steps, calls the CAD methods it needs and reports the result in the palette together with a summary of what was changed. It can also inspect drawings, export data and produce reports. An MCP server is included for external MCP clients: it runs over stdio and exposes 35 canonical tools.</p>',
  ].join(''),

  installation:
    '<p>Run hank-setup-v1.0.0.exe as administrator. The installer detects every installed AutoCAD / Civil 3D version (2025, 2026, 2027), installs the app to C:\\Program Files\\Hank, and wires the plugin into each selected host (autoload registry entry, Hank.lsp, trusted path). On the next start the Hank ribbon tab and the assistant palette appear; a logon task keeps the local relay running. Paste your own AI provider API key in the palette settings.</p><p>To uninstall: Windows Settings &gt; Apps &gt; Installed apps &gt; Hank &gt; Uninstall (or Start &gt; Hank &gt; Uninstall Hank). The uninstaller removes the program files, the autoload entries and the scheduled task, and asks whether to keep your personal data (API key, settings, chat history, knowledge base).</p>',

  support:
    '<p>Support is provided through the project repository at https://github.com/Jjo37/new-acad - please open an issue there and we will respond. You can also reach the publisher by e-mail at Jjo37@outlook.com. Please include your AutoCAD / Civil 3D version, the plugin log (%LOCALAPPDATA%\\Civil3DMcpPlugin\\plugin.log) and a short description of what you were doing, so we can reproduce the problem quickly.</p>',

  additional:
    '<p>MCP: Hank includes an MCP server (stdio) with 35 canonical tools. The MCP JSON manifest (mcp-manifest.json) is attached to this submission.</p><p>F1 help: hover the Hank ribbon button and press F1 to open the bundled offline user guide (Chinese and English).</p><p>Supported products: AutoCAD 2025, 2026, 2027 and Civil 3D 2025, 2026, 2027 (Windows x64). The installer selects the matching runtime segment per host.</p><p>No Autodesk or AutoCAD logo is used in the app icon or in the UI.</p>',
};
