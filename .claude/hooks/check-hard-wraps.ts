#!/usr/bin/env bun
// PostToolUse hook: flags hard-wrapped prose in Markdown files.
// CLAUDE.md requires one line per paragraph. This is the mechanical enforcer.
//
// The rule is simple enough to be checkable: inside a paragraph or a list item,
// a second consecutive line of plain prose is a hard wrap. Everything markdown
// needs on its own line (headings, list markers, tables, quotes, code, HTML,
// front matter) opens a block rather than continuing a sentence, and is left alone.

// A line that opens a new markdown block. None of these can be the tail of a
// wrapped sentence, so none of them count as a continuation.
const BLOCK_START = [
  /^\s*$/, // blank
  /^#{1,6}\s/, // heading
  /^\s*([-*+]|\d+[.)])\s/, // list item
  /^\s*(```|~~~)/, // fence
  /^\s*\|/, // table row
  /^\s*>/, // blockquote
  /^\s*(-{3,}|\*{3,}|_{3,})\s*$/, // thematic break
  /^\s*\[[^\]]+\]:\s/, // link reference definition
  /^\s*</, // html
  /^(\s{4,}|\t)/, // indented code or a nested block
];

// A list marker opens a block, but its text can still be wrapped, so a plain
// prose line after one is a continuation.
const LIST_ITEM = /^\s*([-*+]|\d+[.)])\s/;
const FENCE = /^\s*(```|~~~)/;
// Two trailing spaces or a trailing backslash is markdown's deliberate line
// break. Rare here, but it is a real construct, so honor it.
const DELIBERATE_BREAK = /( {2}|\\)$/;

function block(message: string): never {
  console.error(message);
  process.exit(2);
}

export function hardWraps(source: string): { line: number; text: string }[] {
  const lines = source.replace(/\r\n/g, "\n").split("\n");
  const found: { line: number; text: string }[] = [];

  let inFence = false;
  let inFrontMatter = lines[0] === "---";
  let prevWasProse = false;

  for (const [i, line] of lines.entries()) {
    if (inFrontMatter) {
      if (i > 0 && line === "---") inFrontMatter = false;
      prevWasProse = false;
      continue;
    }
    if (FENCE.test(line)) {
      inFence = !inFence;
      prevWasProse = false;
      continue;
    }
    if (inFence) {
      prevWasProse = false;
      continue;
    }
    if (BLOCK_START.some((re) => re.test(line))) {
      // Only a list item carries prose that a following line could continue.
      prevWasProse = LIST_ITEM.test(line);
      continue;
    }
    if (prevWasProse && !DELIBERATE_BREAK.test(lines[i - 1]!)) {
      found.push({ line: i + 1, text: line.trim() });
    }
    prevWasProse = true;
  }

  return found;
}

if (import.meta.main) {
  try {
    const payload = JSON.parse(await Bun.stdin.text());
    const file: string = payload?.tool_input?.file_path ?? "";

    if (!file.endsWith(".md")) process.exit(0);
    // Research is archived source text written by other people. Their wrapping
    // is their business. The rule applies to markdown authored in this repo.
    if (/[\\/]research[\\/]/.test(file)) process.exit(0);

    const source = await Bun.file(file).text().catch(() => null);
    if (source === null) process.exit(0);

    const wraps = hardWraps(source);
    if (wraps.length === 0) process.exit(0);

    const shown = wraps.slice(0, 10).map((w) => `  line ${w.line}: ${w.text}`);
    const extra = wraps.length > 10 ? `\n  ... and ${wraps.length - 10} more` : "";
    block(
      [
        `Hard-wrapped lines found in ${file}`,
        ``,
        `These lines continue the sentence on the line above them:`,
        ...shown,
        extra,
        ``,
        `CLAUDE.md requires one line per paragraph. Fix: join each wrapped paragraph`,
        `back into a single unbroken line. Do not reflow to a column width, and do`,
        `not split it with blank lines: the paragraph is one line, however long.`,
      ].join("\n"),
    );
  } catch (error) {
    // Fail closed: every surprise becomes exit 2, the only code Claude must obey.
    block(`Hard-wrap check could not run, so nothing passes: ${error}`);
  }
}
