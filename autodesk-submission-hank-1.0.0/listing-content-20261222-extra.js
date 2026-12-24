// Expanded usage description + description (>=1500 chars, per the publisher submission guideline).
module.exports = {
  usage: [
    '<p><strong>Getting started.</strong> Run hank-setup-v1.0.0.exe as administrator, start AutoCAD or Civil 3D, and open the assistant with the Hank button on the ribbon or with the command HANK_SHOW (the palette also opens automatically at start-up).</p>',
    '<p><strong>1. Connect a model.</strong> Open the settings area in the palette, choose an OpenAI-compatible provider (OpenAI, DeepSeek, Qwen, Kimi, Zhipu, MiniMax, OpenRouter, xAI or a custom endpoint), choose a model and paste your own API key. The key stays in config.json on this machine. The interface language (English / Chinese) is switched in the same place.</p>',
    '<p><strong>2. Describe the task.</strong> Type it the way you would say it to a colleague, for example "change the colour of all points on layer GCD by elevation", "build a surface from points.csv with breaklines from the selected polylines", "label every parcel on this layout with its area", or "move the selected blocks 10 units north".</p>',
    '<p><strong>3. Let the assistant work.</strong> It inspects the drawing, plans the steps, calls the CAD methods it needs (448 methods are available: entities, layers, blocks, texts, dimensions, surfaces, alignments, profiles, corridors, pipes, gradings, parcels, quantities, plots) and reports the result in the palette together with a summary of what was changed. Every write step is verified by reading the object back, so a silent failure is reported as a failure instead of a success.</p>',
    '<p><strong>4. Longer jobs and large results.</strong> Long operations such as corridor rebuilds are queued on a job channel instead of timing out, and large results are transferred through a file channel.</p>',
    '<p><strong>5. MCP.</strong> An MCP server is included for external MCP clients: it runs over stdio and exposes 35 canonical tools; the JSON manifest (mcp-manifest.json) is provided.</p>',
    '<p><strong>6. Help.</strong> Hover the Hank ribbon button and press F1, or press F1 inside the palette, to open the bundled offline user guide (Chinese and English).</p>',
  ].join('\n'),

  descriptionExtra: [
    '<p>&nbsp;</p>',
    '<p>WHAT YOU CAN ASK FOR</p>',
    '<p>Draw and edit in bulk (colour, layer, move, copy, rotate, mirror, scale, delete); build and edit Civil 3D data (surfaces from CSV points, breaklines and contours, alignments, profiles, corridors, pipe and pressure networks, gradings, parcels, catchments); inspect and export (drawing overview, object counts, quantities, reports); describe a road subassembly in words and have it generated as a SAC subassembly.</p>',
  ].join('\n'),
};
