#!/usr/bin/env bun
// Builds and starts Shokunin.Host and the Angular Studio UI concurrently for local development.
//
// Uses FileSystem persistence under `<UserProfile>/.shokunin` by default (override via
// `Workflows__ConnectionString`). Runs the built host DLL directly rather than `dotnet run` so
// terminating this script also stops the host cleanly without leaving a grandchild process holding
// the port or build output lock.

import { spawn, type ChildProcess } from "node:child_process";
import { resolve } from "node:path";

const HOST_PROJECT = "service/src/Shokunin.Host";
const HOST_DLL = "artifacts/bin/Shokunin.Host/debug/Shokunin.Host.dll";
const SHUTDOWN_TIMEOUT_MS = 5_000;

interface ManagedProcess {
  name: string;
  child: ChildProcess;
  exited: Promise<number>;
}

function runStep(label: string, cmd: string[]): void {
  console.log(`[start] ${label}...`);
  const result = Bun.spawnSync(cmd, {
    stdout: "inherit",
    stderr: "inherit",
  });
  if (result.exitCode !== 0) {
    process.exit(result.exitCode ?? 1);
  }
}

function formatPrefix(name: string, ansiCode: string, isTTY: boolean): string {
  const tag = `[${name}]`;
  return isTTY ? `\x1b[${ansiCode}m${tag}\x1b[0m` : tag;
}

function pipePrefixed(
  stream: NodeJS.ReadableStream | null,
  name: string,
  ansiCode: string,
  target: NodeJS.WriteStream,
): void {
  if (!stream) return;

  const prefix = formatPrefix(name, ansiCode, Boolean(target.isTTY));
  let buffer = "";

  stream.setEncoding("utf8");
  stream.on("data", (chunk: string) => {
    buffer += chunk;
    const lines = buffer.split(/\r?\n/);
    buffer = lines.pop() ?? "";
    for (const line of lines) {
      target.write(`${prefix} ${line}\n`);
    }
  });
  stream.on("end", () => {
    if (buffer.length > 0) {
      target.write(`${prefix} ${buffer}\n`);
      buffer = "";
    }
  });
}

function spawnManaged(
  name: string,
  ansiCode: string,
  command: string,
  args: string[],
  options: { cwd?: string; env?: NodeJS.ProcessEnv } = {},
): ManagedProcess {
  const child = spawn(command, args, {
    cwd: options.cwd,
    env: options.env ?? process.env,
    // Place each child in its own process group on POSIX so stopping `npm` also stops `ng serve`.
    detached: process.platform !== "win32",
    // Node 22+ requires a shell to execute `.cmd` shims like `npm.cmd` on Windows.
    shell: process.platform === "win32",
    stdio: ["ignore", "pipe", "pipe"],
  });

  pipePrefixed(child.stdout, name, ansiCode, process.stdout);
  pipePrefixed(child.stderr, name, ansiCode, process.stderr);

  const exited = new Promise<number>((resolveExit) => {
    child.once("error", (err) => {
      console.error(`[${name}] failed to start: ${err.message}`);
      resolveExit(1);
    });
    child.once("exit", (code, signal) => {
      if (code !== null) {
        resolveExit(code);
      } else {
        resolveExit(signal ? 1 : 0);
      }
    });
  });

  return { name, child, exited };
}

function signalProcess(proc: ManagedProcess, signal: NodeJS.Signals): void {
  if (proc.child.exitCode !== null || proc.child.signalCode !== null || proc.child.pid === undefined) {
    return;
  }
  try {
    if (process.platform !== "win32") {
      process.kill(-proc.child.pid, signal);
    } else {
      proc.child.kill(signal);
    }
  } catch {
    // Process already exited.
  }
}

runStep("Building Shokunin.Host", [
  "dotnet",
  "build",
  HOST_PROJECT,
  "--nologo",
  "-maxcpucount:1",
]);
runStep("Building @satish-krishna/shokunin-client", ["npm", "--prefix", "ui", "run", "build:client"]);

const hostDllPath = resolve(process.cwd(), HOST_DLL);
const host = spawnManaged("host", "36", "dotnet", [hostDllPath], {
  cwd: HOST_PROJECT,
  env: {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: process.env.ASPNETCORE_ENVIRONMENT ?? "Development",
  },
});

const ui = spawnManaged("ui", "35", "npm", ["--prefix", "ui", "start"]);
const managed = [host, ui];

let shuttingDown = false;

async function shutdown(exitCode: number): Promise<void> {
  if (shuttingDown) return;
  shuttingDown = true;

  for (const proc of managed) {
    signalProcess(proc, "SIGTERM");
  }

  const allExited = Promise.all(managed.map((proc) => proc.exited));
  const timeout = Bun.sleep(SHUTDOWN_TIMEOUT_MS).then(() => "timeout" as const);
  const outcome = await Promise.race([allExited.then(() => "exited" as const), timeout]);

  if (outcome === "timeout") {
    for (const proc of managed) {
      signalProcess(proc, "SIGKILL");
    }
    await allExited;
  }

  process.exit(exitCode);
}

process.on("SIGINT", () => void shutdown(0));
process.on("SIGTERM", () => void shutdown(0));

const first = await Promise.race(
  managed.map((proc) => proc.exited.then((code) => ({ name: proc.name, code }))),
);

if (!shuttingDown) {
  console.error(`[start] ${first.name} exited with code ${first.code}; shutting down...`);
  await shutdown(first.code);
}
