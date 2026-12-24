/**
 * Minimal DOM query layer for the offline help parser.
 *
 * Why this exists (2026-12-24): cheerio 1.2.0 pins parse5 ^7.3 / domutils ^3.x and has no
 * published release with the parse5 8.1.1 security batch (CVE-2026-133245 + domutils
 * advisories). We keep the exact same HTML5 parser (parse5) and the same tree adapter
 * (parse5-htmlparser2-tree-adapter -> domhandler nodes) cheerio used internally, and do the
 * few queries this codebase needs directly on top of css-select / domutils.
 */
import { parse } from "parse5";
import { adapter } from "parse5-htmlparser2-tree-adapter";
import { is as matchesSelector, selectAll } from "css-select";
import { hasChildren, isTag } from "domhandler";
import type { AnyNode, Document, Element } from "domhandler";
import { nextElementSibling, removeElement, textContent } from "domutils";

export type { Document, Element } from "domhandler";

/** Parse an HTML string with the HTML5 parser into a domhandler document. */
export function parseHtmlDocument(html: string): Document {
  // parse5's own tree-adapter types describe parse5's default tree; this adapter emits domhandler nodes.
  return parse(html, { treeAdapter: adapter }) as unknown as Document;
}

/** All elements matching `selector`, in document order. */
export function queryAll(root: AnyNode, selector: string): Element[] {
  return selectAll(selector, root) as unknown as Element[];
}

/** First element matching `selector`, or undefined. */
export function queryOne(root: AnyNode, selector: string): Element | undefined {
  return selectAll(selector, root)[0] as unknown as Element | undefined;
}

/** Remove every element matching `selector` from its parent. */
export function removeAll(root: AnyNode, selector: string): void {
  for (const element of queryAll(root, selector)) removeElement(element);
}

/** Text content of `node` ('' for undefined). */
export function elementText(node: AnyNode | undefined): string {
  return node ? textContent(node) : "";
}

/** Raw attribute value (undefined when absent). */
export function attribute(element: Element, name: string): string | undefined {
  return element.attribs?.[name];
}

/** Token match against the `class` attribute. */
export function hasClassName(element: Element, className: string): boolean {
  return (element.attribs?.class ?? "").split(/\s+/).includes(className);
}

/** Element children of `node`, optionally filtered by `selector`. */
export function childElements(node: AnyNode, selector?: string): Element[] {
  if (!hasChildren(node)) return [];
  const children = node.children.filter(isTag);
  return selector ? children.filter((child) => matchesSelector(child, selector)) : children;
}

/** `node` itself or its nearest ancestor matching `selector`. */
export function closestElement(node: AnyNode, selector: string): Element | undefined {
  let current: AnyNode | null = node;
  while (current) {
    if (isTag(current) && matchesSelector(current, selector)) return current;
    current = current.parent ?? null;
  }
  return undefined;
}

/** Next element sibling of `node`, only when it matches `selector` (jQuery `.next(selector)`). */
export function nextElement(node: AnyNode, selector?: string): Element | undefined {
  const sibling = nextElementSibling(node);
  if (!sibling) return undefined;
  if (selector && !matchesSelector(sibling, selector)) return undefined;
  return sibling;
}
