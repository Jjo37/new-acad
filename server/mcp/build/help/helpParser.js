import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { isTag } from "domhandler";
import { attribute, childElements, closestElement, elementText, hasClassName, nextElement, parseHtmlDocument, queryAll, queryOne, removeAll, } from "./domQuery.js";
import { assertPathInsideHelpRoot } from "./helpDiscovery.js";
const EMPTY_BODY_MINIMUM = 80;
const DECORATIVE_IMAGE_NAMES = new Set([
    "ac.menuaro.gif",
    "cclink.png",
]);
export function listHelpTopicFiles(root) {
    const safeRoot = path.resolve(root);
    const directories = fs.readdirSync(safeRoot, { withFileTypes: true });
    const wrappedDirectories = directories
        .filter((entry) => entry.isDirectory() && /^wrapped-files/i.test(entry.name))
        .map((entry) => path.join(safeRoot, entry.name));
    const sourceDirectories = wrappedDirectories.length > 0
        ? wrappedDirectories
        : directories
            .filter((entry) => entry.isDirectory() && /^files/i.test(entry.name))
            .map((entry) => path.join(safeRoot, entry.name));
    const suffix = wrappedDirectories.length > 0 ? ".htm.js" : ".htm";
    const files = [];
    for (const directory of sourceDirectories) {
        const stack = [directory];
        while (stack.length > 0) {
            const current = stack.pop();
            for (const entry of fs.readdirSync(current, { withFileTypes: true })) {
                const fullPath = path.join(current, entry.name);
                if (entry.isDirectory())
                    stack.push(fullPath);
                else if (entry.name.toLowerCase().endsWith(suffix))
                    files.push(fullPath);
            }
        }
    }
    return files.sort((left, right) => left.localeCompare(right));
}
export function sourceFingerprint(files) {
    let latestModified = 0;
    let totalBytes = 0;
    for (const file of files) {
        const stat = fs.statSync(file);
        latestModified = Math.max(latestModified, Math.trunc(stat.mtimeMs));
        totalBytes += stat.size;
    }
    return `${files.length}:${latestModified}:${totalBytes}`;
}
export function extractWrappedTopicHtml(jsText) {
    const assignment = jsText.indexOf("var topic");
    if (assignment < 0)
        return undefined;
    const equals = jsText.indexOf("=", assignment);
    if (equals < 0)
        return undefined;
    let index = equals + 1;
    while (/\s/.test(jsText[index] ?? ""))
        index++;
    const quote = jsText[index];
    if (quote !== '"' && quote !== "'")
        return undefined;
    let escaped = false;
    let literal = quote;
    for (index += 1; index < jsText.length; index++) {
        const character = jsText[index];
        literal += character;
        if (escaped) {
            escaped = false;
            continue;
        }
        if (character === "\\") {
            escaped = true;
            continue;
        }
        if (character === quote)
            break;
    }
    return decodeJsStringLiteral(literal);
}
export function parseHelpTopic(root, filePath, configuredVersion) {
    const safePath = assertPathInsideHelpRoot(root, filePath);
    const raw = fs.readFileSync(safePath, "utf8");
    const html = safePath.toLowerCase().endsWith(".htm.js")
        ? extractWrappedTopicHtml(raw)
        : raw;
    if (!html)
        return undefined;
    const document = parseHtmlDocument(html);
    removeAll(document, "script, style, noscript, .footer-block, .footer-license-block");
    const title = cleanText(elementText(queryOne(document, "h1")) || elementText(queryOne(document, "title")));
    const contentRoot = queryOne(document, ".body_content, #body-content") ?? queryOne(document, "body");
    if (!contentRoot)
        return undefined;
    const plainBody = cleanText(elementText(contentRoot));
    if (!title || plainBody.length < EMPTY_BODY_MINIMUM)
        return undefined;
    const topicId = meta(document, "topicid") ?? guidFromPath(safePath) ?? stableHash(safePath, 20);
    const version = configuredVersion ?? meta(document, "release") ?? detectVersion(html) ?? "unknown";
    const productCode = meta(document, "product") ?? "CIV3D";
    const headings = queryAll(document, "h1, h2, h3")
        .map((node) => cleanText(elementText(node)))
        .filter(Boolean)
        .slice(0, 12);
    const images = extractImages(contentRoot, root, safePath, version);
    const markdown = renderMarkdown(contentRoot, images, safePath);
    const summary = meta(document, "description") ?? firstSentence(plainBody) ?? title;
    const featureArea = inferFeatureArea(`${title}\n${headings.join("\n")}\n${plainBody}`);
    const topicType = inferTopicType(meta(document, "topic-type") ?? "", title, plainBody);
    const relatedTopicIds = extractRelatedTopicIds(document);
    const tags = inferTags(`${title}\n${plainBody}`, featureArea, topicType);
    const contentHash = `sha256:${crypto.createHash("sha256").update(markdown).digest("hex")}`;
    const id = stableHash(`${version}:${topicId}`, 16);
    const uri = `civil3d://help/topics/${encodeURIComponent(version)}/${id}`;
    const product = productCode.toUpperCase() === "CIV3D" ? "Civil 3D" : productCode;
    return {
        id,
        topicId,
        uri,
        title,
        summary,
        version,
        product,
        featureArea,
        topicType,
        headings: headings.length > 0 ? headings : [title],
        tags,
        relatedTopicIds,
        images,
        sourcePath: safePath,
        canonicalUrl: topicId.toUpperCase().startsWith("GUID-")
            ? `https://help.autodesk.com/view/CIV3D/${version}/ENG/?guid=${topicId}`
            : undefined,
        contentHash,
        markdown,
        searchText: cleanText(`${title}\n${summary}\n${headings.join("\n")}\n${plainBody}\n${tags.join(" ")}`).slice(0, 24000),
    };
}
export function toIndexEntry(topic) {
    const { markdown: _markdown, ...entry } = topic;
    return entry;
}
function decodeJsStringLiteral(literal) {
    if (literal.length < 2)
        return undefined;
    let output = "";
    for (let index = 1; index < literal.length - 1; index++) {
        const character = literal[index];
        if (character !== "\\") {
            output += character;
            continue;
        }
        const next = literal[++index];
        if (next === undefined)
            break;
        if (next === "r")
            output += "\r";
        else if (next === "n")
            output += "\n";
        else if (next === "t")
            output += "\t";
        else if (next === "b")
            output += "\b";
        else if (next === "f")
            output += "\f";
        else if (next === "v")
            output += "\v";
        else if (next === "0")
            output += "\0";
        else if (next === "x") {
            const hex = literal.slice(index + 1, index + 3);
            if (/^[\da-f]{2}$/i.test(hex)) {
                output += String.fromCharCode(Number.parseInt(hex, 16));
                index += 2;
            }
            else
                output += next;
        }
        else if (next === "u") {
            const hex = literal.slice(index + 1, index + 5);
            if (/^[\da-f]{4}$/i.test(hex)) {
                output += String.fromCharCode(Number.parseInt(hex, 16));
                index += 4;
            }
            else
                output += next;
        }
        else
            output += next;
    }
    return output;
}
function extractImages(rootElement, helpRoot, sourcePath, version) {
    const images = new Map();
    for (const element of queryAll(rootElement, "img[src]")) {
        const source = attribute(element, "src");
        if (!source || /^(?:https?:|data:)/i.test(source))
            continue;
        if (hasClassName(element, "adsk-glyph-arrow") || closestElement(element, ".uifinderbtn"))
            continue;
        const assetPath = path.resolve(path.dirname(sourcePath), source);
        const fileName = path.basename(assetPath).toLowerCase();
        if (DECORATIVE_IMAGE_NAMES.has(fileName))
            continue;
        let safeAssetPath;
        try {
            safeAssetPath = assertPathInsideHelpRoot(helpRoot, assetPath);
        }
        catch {
            continue;
        }
        if (!fs.existsSync(safeAssetPath) || !fs.statSync(safeAssetPath).isFile())
            continue;
        const relativePath = path.relative(helpRoot, safeAssetPath).replace(/\\/g, "/");
        const id = stableHash(relativePath.toLowerCase(), 16);
        if (images.has(id))
            continue;
        const size = fs.statSync(safeAssetPath).size;
        const dimensions = readImageDimensions(safeAssetPath);
        const alt = cleanText(attribute(element, "alt") || attribute(element, "title") || "");
        const captionAnchor = closestElement(element, "p, div, td");
        const nearbyCaption = cleanText(elementText(captionAnchor ? nextElement(captionAnchor, "p, div") : undefined));
        const caption = /^(?:figure|image|illustration)\b/i.test(nearbyCaption)
            ? nearbyCaption.slice(0, 240)
            : alt;
        images.set(id, {
            id,
            uri: `civil3d://help/images/${encodeURIComponent(version)}/${id}`,
            path: safeAssetPath,
            alt,
            caption,
            mimeType: mimeTypeFor(safeAssetPath),
            width: dimensions?.width,
            height: dimensions?.height,
            size,
        });
    }
    return [...images.values()];
}
function renderMarkdown(rootElement, images, sourcePath) {
    const imageByPath = new Map(images.map((image) => [path.normalize(image.path), image]));
    const lines = [];
    for (const node of childElements(rootElement)) {
        renderNode(node, lines, imageByPath, sourcePath);
    }
    return lines.join("\n").replace(/\n{3,}/g, "\n\n").trim();
}
function renderNode(node, lines, imageByPath, sourcePath) {
    if (!isTag(node))
        return;
    const tag = String(node.tagName ?? "").toLowerCase();
    if (!tag)
        return;
    if (/^h[1-6]$/.test(tag)) {
        const text = cleanText(elementText(node));
        if (text)
            lines.push(`${"#".repeat(Math.min(Number(tag.slice(1)), 6))} ${text}`, "");
        return;
    }
    if (tag === "p") {
        // <img> is a void element: it contributes no text, so no clone/remove is needed to get the text.
        const text = cleanText(elementText(node));
        if (text)
            lines.push(text, "");
        for (const image of queryAll(node, "img[src]"))
            renderImage(image, lines, imageByPath, sourcePath);
        return;
    }
    if (tag === "ol" || tag === "ul") {
        childElements(node, "li").forEach((item, index) => {
            const text = cleanText(elementText(item));
            if (text)
                lines.push(`${tag === "ol" ? `${index + 1}.` : "-"} ${text}`);
            for (const image of queryAll(item, "img[src]"))
                renderImage(image, lines, imageByPath, sourcePath);
        });
        lines.push("");
        return;
    }
    if (tag === "table") {
        const rows = queryAll(node, "tr").map((row) => queryAll(row, "th, td").map((cell) => cleanText(elementText(cell)))).filter((row) => row.some(Boolean));
        for (const row of rows)
            lines.push(`| ${row.join(" | ")} |`);
        if (rows.length > 0)
            lines.push("");
        for (const image of queryAll(node, "img[src]"))
            renderImage(image, lines, imageByPath, sourcePath);
        return;
    }
    if (tag === "img") {
        renderImage(node, lines, imageByPath, sourcePath);
        return;
    }
    if (tag === "br") {
        lines.push("");
        return;
    }
    for (const child of childElements(node))
        renderNode(child, lines, imageByPath, sourcePath);
}
function renderImage(node, lines, imageByPath, sourcePath) {
    const source = attribute(node, "src");
    if (!source)
        return;
    const resolved = path.normalize(path.resolve(path.dirname(sourcePath), source));
    const image = imageByPath.get(resolved);
    if (!image)
        return;
    lines.push(`![${image.caption || image.alt || "Civil 3D help image"}](${image.uri})`, "");
}
function readImageDimensions(filePath) {
    const buffer = Buffer.alloc(32);
    const descriptor = fs.openSync(filePath, "r");
    try {
        const bytesRead = fs.readSync(descriptor, buffer, 0, buffer.length, 0);
        if (bytesRead >= 24 && buffer.toString("ascii", 1, 4) === "PNG") {
            return { width: buffer.readUInt32BE(16), height: buffer.readUInt32BE(20) };
        }
        if (bytesRead >= 10 && ["GIF87a", "GIF89a"].includes(buffer.toString("ascii", 0, 6))) {
            return { width: buffer.readUInt16LE(6), height: buffer.readUInt16LE(8) };
        }
    }
    finally {
        fs.closeSync(descriptor);
    }
    return undefined;
}
function mimeTypeFor(filePath) {
    const extension = path.extname(filePath).toLowerCase();
    if (extension === ".png")
        return "image/png";
    if (extension === ".gif")
        return "image/gif";
    if (extension === ".jpg" || extension === ".jpeg")
        return "image/jpeg";
    if (extension === ".svg")
        return "image/svg+xml";
    return "application/octet-stream";
}
function meta(document, name) {
    const element = queryOne(document, `meta[name="${name}"]`);
    const value = element ? attribute(element, "content") : undefined;
    const cleaned = cleanText(value ?? "");
    return cleaned || undefined;
}
function guidFromPath(filePath) {
    return path.basename(filePath).match(/(GUID-[A-F0-9-]+)/i)?.[1]?.toUpperCase();
}
function detectVersion(html) {
    return html.match(/Civil 3D\s+(\d{4})/i)?.[1]
        ?? html.match(/name=["']release["'][^>]+content=["'](\d{4})/i)?.[1];
}
function inferFeatureArea(text) {
    const lower = text.toLowerCase();
    const areas = [
        ["Grading", ["grading", "grading object", "grading criteria"]],
        ["Feature Lines", ["feature line", "elevation editor"]],
        ["Surfaces", ["surface", "tin", "contour", "breakline"]],
        ["Corridors", ["corridor", "baseline", "region", "target"]],
        ["Alignments", ["alignment", "station", "offset"]],
        ["Profiles", ["profile", "vertical curve", "pvi"]],
        ["Pipe Networks", ["pipe network", "structure"]],
        ["Pressure Networks", ["pressure network"]],
        ["Parcels", ["parcel"]],
        ["Survey", ["survey"]],
        ["Data Shortcuts", ["data shortcut"]],
        ["Plan Production", ["plan production", "view frame", "sheet"]],
        ["Labels", ["label", "annotation"]],
    ];
    let best = { name: "General", count: 0 };
    for (const [name, terms] of areas) {
        const count = terms.reduce((sum, term) => sum + occurrences(lower, term), 0);
        if (count > best.count)
            best = { name, count };
    }
    return best.name;
}
function inferTopicType(raw, title, body) {
    const text = `${raw} ${title} ${body.slice(0, 600)}`.toLowerCase();
    if (text.includes("troubleshoot") || /^why\b/i.test(title))
        return "Troubleshooting";
    if (text.includes("dialog"))
        return "Dialog Reference";
    if (text.includes("command reference"))
        return "Command Reference";
    if (text.includes("tutorial"))
        return "Tutorial";
    if (raw.toLowerCase().includes("task") || /^to\s/i.test(title))
        return "Procedure";
    if (raw.toLowerCase().includes("reference"))
        return "Reference";
    return "Concept";
}
function inferTags(text, featureArea, topicType) {
    const lower = text.toLowerCase();
    const tags = new Set([
        `feature:${slug(featureArea)}`,
        `doc:${slug(topicType)}`,
        "audience:civil_engineer",
    ]);
    const objects = [
        ["surface", ["surface"]],
        ["grading_object", ["grading object", "grading group"]],
        ["feature_line", ["feature line"]],
        ["alignment", ["alignment"]],
        ["profile", ["profile"]],
        ["corridor", ["corridor"]],
        ["pipe_network", ["pipe network"]],
        ["data_shortcut", ["data shortcut"]],
    ];
    for (const [name, terms] of objects) {
        if (terms.some((term) => lower.includes(term)))
            tags.add(`object:${name}`);
    }
    if (/\b(create|add|build|new)\b/.test(lower))
        tags.add("task:create");
    if (/\b(edit|modify|change)\b/.test(lower))
        tags.add("task:edit");
    if (/\b(troubleshoot|fix|not updating|wrong|missing)\b/.test(lower))
        tags.add("task:troubleshoot");
    return [...tags].sort();
}
function extractRelatedTopicIds(document) {
    const ids = new Set();
    for (const node of queryAll(document, "a[href]")) {
        const guid = (attribute(node, "href") ?? "").match(/GUID-[A-F0-9-]+/i)?.[0];
        if (guid)
            ids.add(guid.toUpperCase());
    }
    return [...ids].slice(0, 80);
}
function firstSentence(text) {
    return cleanText(text.match(/^(.{30,280}?[.!?])(?:\s|$)/)?.[1] ?? text.slice(0, 240)) || undefined;
}
function stableHash(value, length) {
    return crypto.createHash("sha1").update(value).digest("hex").slice(0, length);
}
function slug(value) {
    return value.toLowerCase().replace(/[^a-z0-9]+/g, "_").replace(/^_+|_+$/g, "");
}
function occurrences(text, term) {
    return text.split(term).length - 1;
}
export function cleanText(value) {
    return value.replace(/\s+/g, " ").trim();
}
