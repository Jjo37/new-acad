import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { parseHelpTopic } from "../src/help/helpParser.js";

const TOPIC_ID = "GUID-AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE";
const FILLER = "Intro paragraph long enough to make the body text exceed the eighty character minimum threshold easily.";

function pngBuffer(): Buffer {
  const buffer = Buffer.from(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=",
    "base64",
  );
  buffer.writeUInt32BE(640, 16);
  buffer.writeUInt32BE(360, 20);
  return buffer;
}

/** Writes one topic HTML into a throwaway offline-help root and parses it. */
function parseHtml(html: string, extraImages: string[] = []): ReturnType<typeof parseHelpTopic> {
  const tempRoot = fs.mkdtempSync(path.join(os.tmpdir(), "civil3d-help-parser-"));
  try {
    const helpRoot = path.join(tempRoot, "help");
    const topicsRoot = path.join(helpRoot, "wrapped-filesTEST");
    const imagesRoot = path.join(helpRoot, "images");
    fs.mkdirSync(topicsRoot, { recursive: true });
    fs.mkdirSync(imagesRoot, { recursive: true });
    for (const name of ["a.png", ...extraImages]) fs.writeFileSync(path.join(imagesRoot, name), pngBuffer());
    const topicPath = path.join(topicsRoot, `${TOPIC_ID}.htm`);
    fs.writeFileSync(topicPath, html, "utf8");
    return parseHelpTopic(helpRoot, topicPath, "2026");
  } finally {
    fs.rmSync(tempRoot, { recursive: true, force: true });
  }
}

describe("offline help topic parser (domparser without cheerio)", () => {
  it("renders headings, lists, tables and inline text to markdown", () => {
    const topic = parseHtml(`<html><head><meta name="topicid" content="${TOPIC_ID}"></head><body><div class="body_content">
      <h1>Workflow Title</h1><p>${FILLER}</p>
      <h2>Steps</h2><ol><li>first step</li><li>second step</li></ol>
      <ul><li>bullet one</li><li>bullet two</li></ul>
      <table><tr><th>Name</th><th>Value</th></tr><tr><td>Alpha</td><td>1</td></tr><tr><td></td><td></td></tr></table>
      <p>empty cell row above is dropped</p>
    </div></body></html>`);
    expect(topic?.markdown).toContain("## Steps");
    expect(topic?.markdown).toContain("1. first step");
    expect(topic?.markdown).toContain("2. second step");
    expect(topic?.markdown).toContain("- bullet one");
    expect(topic?.markdown).toContain("| Name | Value |");
    expect(topic?.markdown).toContain("| Alpha | 1 |");
    expect(topic?.markdown).not.toContain("|  |  |");
  });

  it("uses the next paragraph/div sibling as image caption when it starts with Figure/Image/Illustration", () => {
    const topic = parseHtml(`<html><head><meta name="topicid" content="${TOPIC_ID}"></head><body><div class="body_content">
      <h1>Captions</h1><p>${FILLER}</p>
      <div><p><img src="../images/a.png" alt="alt one"></p><p>Figure 1: caption in next p</p></div>
      <div><img src="../images/a.png" alt="alt two"></div><div>Illustration 2: caption in next div</div>
      <p><img src="../images/a.png" alt="alt three"></p><p>not a figure prefix</p>
    </div></body></html>`);
    expect(topic?.images).toHaveLength(1);
    expect(topic?.images[0].caption).toBe("Figure 1: caption in next p");
  });

  it("tolerates malformed HTML (unclosed tags, implicit tbody, uppercase tags)", () => {
    const topic = parseHtml(`<HTML><BODY><DIV CLASS="body_content"><H1>Broken <B>Markup</B></H1>
      <p>Paragraph one without close
      <p>Paragraph two ${FILLER} <i>italic <b>bold <img src="../images/a.png" alt="A">
      <UL><LI>item one<LI>item two</UL>
      <TABLE><TR><TD>cell 1<TD>cell 2<TR><TD>cell 3<TD>cell 4</TABLE>
      </DIV></BODY></HTML>`);
    expect(topic).toBeDefined();
    expect(topic?.title).toBe("Broken Markup");
    expect(topic?.markdown).toContain("# Broken Markup");
    expect(topic?.markdown).toContain("Paragraph two");
    expect(topic?.markdown).toContain("- item one");
    expect(topic?.markdown).toContain("| cell 1 | cell 2 |");
    expect(topic?.images).toHaveLength(1);
    expect(topic?.images[0].alt).toBe("A");
  });

  it("drops script/style/noscript/footer blocks before extracting text", () => {
    const topic = parseHtml(`<html><head><meta name="topicid" content="${TOPIC_ID}"><script>var secret = "script text";</script>
      <style>.x { content: "style text"; }</style></head><body><div class="body_content">
      <h1>Clean Body</h1><p>${FILLER}</p>
      <span class="footer-block">footer text should vanish</span>
      <div class="footer-license-block">license text should vanish</div>
      <noscript>noscript text should vanish</noscript>
    </div></body></html>`);
    expect(topic?.searchText).not.toContain("script text");
    expect(topic?.searchText).not.toContain("style text");
    expect(topic?.searchText).not.toContain("should vanish");
  });

  it("does not throw on consecutive lone low surrogates (GHSA-wp8c-jm64-5g84 / CVE-2026-133245)", () => {
    // parse5 < 8.1.1 paired two lone low surrogates and crashed with RangeError on every parser entry point.
    const topic = parseHtml(`<html><head><meta name="topicid" content="${TOPIC_ID}"></head><body><div class="body_content">
      <h1>Surrogates \uDC00\uDC00</h1><p>\uDC00\uDC00 ${FILLER}</p></div></body></html>`);
    expect(topic?.title).toContain("Surrogates");
  });
});
