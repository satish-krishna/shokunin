#!/usr/bin/env bun
// PostToolUse hook: flags em dashes and curly quotes/apostrophes in Markdown files.
// CLAUDE.md forbids these characters outright. This is the mechanical enforcer.

// Escapes, not literals. A file that bans a character should not be a place
// that character can hide, and this one has to survive being re-encoded.
const FORBIDDEN: [string, string][] = [
  ["\u2014", "em dash (U+2014)"],
  ["\u2018", "left curly single quote (U+2018)"],
  ["\u2019", "right curly single quote / apostrophe (U+2019)"],
  ["\u201C", "left curly double quote (U+201C)"],
  ["\u201D", "right curly double quote (U+201D)"],
];

function block(message: string): never {
  console.error(message);
  process.exit(2);
}

export function bannedChars(source: string): { line: number; col: number; name: string }[] {
  const found: { line: number; col: number; name: string }[] = [];
  source.replace(/\r\n/g, "\n").split("\n").forEach((text, i) => {
    for (const [char, name] of FORBIDDEN) {
      const col = text.indexOf(char);
      if (col >= 0) found.push({ line: i + 1, col: col + 1, name });
    }
  });
  return found;
}

if (import.meta.main) {
  try {
    const payload = JSON.parse(await Bun.stdin.text());
    const file: string = payload?.tool_input?.file_path ?? "";

    if (!file.endsWith(".md")) process.exit(0);
    // Only police authored post content under drafts/ and articles/. Meta docs
    // (CLAUDE.md, README, docs/voice-guide.md) are reference material, not
    // articles, and are deliberately not policed here.
    if (!/[\\/](drafts|articles)[\\/]/.test(file)) process.exit(0);
    // Research is archived source text and may legitimately contain em dashes
    // and curly quotes. The ban applies to authored prose only.
    if (/[\\/]research[\\/]/.test(file)) process.exit(0);

    const source = await Bun.file(file).text().catch(() => null);
    if (source === null) process.exit(0);

    const hits = bannedChars(source);
    if (hits.length === 0) process.exit(0);

    block(
      [
        `Banned characters found in ${file}`,
        ...hits.map((h) => `  line ${h.line}, col ${h.col}: ${h.name}`),
        ``,
        `CLAUDE.md forbids em dashes and curly quotes/apostrophes. Ever.`,
        `Fix: use straight quotes (' and ") and rewrite to avoid em dashes`,
        `(use a comma, a period, parentheses, or a colon instead).`,
      ].join("\n"),
    );
  } catch (error) {
    // Fail closed: every surprise becomes exit 2, the only code Claude must obey.
    block(`Banned-character check could not run, so nothing passes: ${error}`);
  }
}
