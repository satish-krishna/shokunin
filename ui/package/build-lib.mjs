import { execFileSync } from 'node:child_process';
import {
  cpSync,
  existsSync,
  mkdirSync,
  readdirSync,
  readFileSync,
  rmSync,
  statSync,
  writeFileSync,
} from 'node:fs';
import { dirname, join, relative, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const HERE = dirname(fileURLToPath(import.meta.url));
const UI_ROOT = resolve(HERE, '..');
const STAGE_DIR = join(UI_ROOT, '.tmp-pkg-build');
const OUT_DIR = join(UI_ROOT, 'dist', 'shokunin-studio-pkg');

function walkFiles(dir, out = []) {
  for (const name of readdirSync(dir)) {
    const full = join(dir, name);
    if (statSync(full).isDirectory()) {
      walkFiles(full, out);
    } else {
      out.push(full);
    }
  }
  return out;
}

function toPosixImport(fromDir, targetAbs) {
  let rel = relative(fromDir, targetAbs).replaceAll('\\', '/');
  if (!rel.startsWith('.')) rel = `./${rel}`;
  return rel.replace(/\.ts$/, '');
}

function rewriteLocalAliases(stageRoot) {
  const aliasMap = new Map();
  const libsUi = join(stageRoot, 'libs', 'ui');
  for (const entry of readdirSync(libsUi)) {
    const indexFile = join(libsUi, entry, 'src', 'index.ts');
    if (!existsSync(indexFile)) continue;
    if (entry === 'flow' || entry === 'monaco') {
      aliasMap.set(`@shokunin/ui/${entry}`, indexFile);
    } else {
      aliasMap.set(`@spartan-ng/helm/${entry}`, indexFile);
    }
  }

  const tsFiles = [
    ...walkFiles(join(stageRoot, 'src')),
    ...walkFiles(join(stageRoot, 'libs')),
  ].filter((f) => f.endsWith('.ts') && !f.endsWith('.spec.ts'));

  const importRe = /(from\s+['"])(@(?:spartan-ng\/helm|shokunin\/ui)\/[a-z0-9-]+)(['"])/g;

  for (const file of tsFiles) {
    const original = readFileSync(file, 'utf8');
    const replaced = original.replace(importRe, (match, pre, spec, post) => {
      const target = aliasMap.get(spec);
      if (!target) return match;
      return `${pre}${toPosixImport(dirname(file), target)}${post}`;
    });
    if (replaced !== original) {
      writeFileSync(file, replaced, 'utf8');
    }
  }
}

function verifyPackageOutput() {
  const required = [
    'package.json',
    'styles.css',
    'README.md',
    'fesm2022/satish-krishna-shokunin-studio.mjs',
    'fesm2022/editor.worker.js',
    'fesm2022/json.worker.js',
  ];
  for (const rel of required) {
    const abs = join(OUT_DIR, rel);
    if (!existsSync(abs)) {
      throw new Error(`Expected APF output missing: ${rel}`);
    }
  }

  const bundleFiles = walkFiles(OUT_DIR).filter((f) => f.endsWith('.mjs') || f.endsWith('.d.ts'));
  const leaked = [];
  const demoLeaks = [];
  const forbiddenDemoTokens = [
    'DemoStudioBackend',
    'DEMO_STUDIO_TEMPLATES',
    'expense-approval',
    'app-core',
    'mod-auth',
    'mod-billing',
    'feat-sso',
    'bug-token-leak',
  ];
  for (const file of bundleFiles) {
    const text = readFileSync(file, 'utf8');
    if (text.includes('@spartan-ng/helm/') || text.includes('@shokunin/ui/')) {
      leaked.push(relative(OUT_DIR, file));
    }
    for (const token of forbiddenDemoTokens) {
      if (text.includes(token)) {
        demoLeaks.push(`${relative(OUT_DIR, file)} (${token})`);
      }
    }
  }
  if (leaked.length > 0) {
    throw new Error(`Unresolved local alias leaked into packaged output: ${leaked.join(', ')}`);
  }
  if (demoLeaks.length > 0) {
    throw new Error(`Demo backend or domain seed leaked into packaged library: ${demoLeaks.join(', ')}`);
  }
}

function main() {
  rmSync(STAGE_DIR, { recursive: true, force: true });
  rmSync(OUT_DIR, { recursive: true, force: true });
  mkdirSync(STAGE_DIR, { recursive: true });

  try {
    cpSync(join(UI_ROOT, 'src'), join(STAGE_DIR, 'src'), { recursive: true });
    rmSync(join(STAGE_DIR, 'src', 'demo'), { recursive: true, force: true });
    rmSync(join(STAGE_DIR, 'src', 'app', 'app.config.ts'), { force: true });
    cpSync(join(UI_ROOT, 'libs'), join(STAGE_DIR, 'libs'), { recursive: true });
    cpSync(join(UI_ROOT, 'package'), join(STAGE_DIR, 'package'), { recursive: true });
    cpSync(join(UI_ROOT, 'studio-package-entry.ts'), join(STAGE_DIR, 'studio-package-entry.ts'));
    cpSync(join(UI_ROOT, 'tsconfig.json'), join(STAGE_DIR, 'tsconfig.json'));
    cpSync(join(UI_ROOT, 'tsconfig.lib.json'), join(STAGE_DIR, 'tsconfig.lib.json'));
    cpSync(join(UI_ROOT, '.postcssrc.json'), join(STAGE_DIR, '.postcssrc.json'));

    // Strip local path aliases from staged tsconfig.json so ng-packagr bundles everything via relative paths.
    const stagedTsconfigPath = join(STAGE_DIR, 'tsconfig.json');
    const stagedTsconfig = JSON.parse(readFileSync(stagedTsconfigPath, 'utf8'));
    if (stagedTsconfig.compilerOptions?.paths) {
      delete stagedTsconfig.compilerOptions.paths;
    }
    writeFileSync(stagedTsconfigPath, JSON.stringify(stagedTsconfig, null, 2), 'utf8');

    // Point staged ng-package.json schema at ../node_modules (relative to .tmp-pkg-build/package).
    const stagedNgPkgPath = join(STAGE_DIR, 'package', 'ng-package.json');
    const stagedNgPkg = JSON.parse(readFileSync(stagedNgPkgPath, 'utf8'));
    stagedNgPkg.$schema = '../../node_modules/ng-packagr/ng-package.schema.json';
    stagedNgPkg.dest = '../../dist/shokunin-studio-pkg';
    writeFileSync(stagedNgPkgPath, JSON.stringify(stagedNgPkg, null, 2), 'utf8');

    rewriteLocalAliases(STAGE_DIR);

    const ngPackagrBin = join(UI_ROOT, 'node_modules', '.bin', 'ng-packagr');
    execFileSync(
      ngPackagrBin,
      ['-p', stagedNgPkgPath, '-c', join(STAGE_DIR, 'tsconfig.lib.json')],
      { cwd: UI_ROOT, stdio: 'inherit' },
    );

    // Emit Monaco worker module shims next to the FESM2022 bundle so consumer esbuild resolves them automatically.
    const fesmDir = join(OUT_DIR, 'fesm2022');
    writeFileSync(
      join(fesmDir, 'editor.worker.js'),
      "import 'monaco-editor/editor/editor.worker';\n",
      'utf8',
    );
    writeFileSync(
      join(fesmDir, 'json.worker.js'),
      "import 'monaco-editor/language/json/json.worker';\n",
      'utf8',
    );

    verifyPackageOutput();
    console.log('\n@satish-krishna/shokunin-studio APF package verified cleanly in dist/shokunin-studio-pkg');
  } finally {
    rmSync(STAGE_DIR, { recursive: true, force: true });
  }
}

main();
