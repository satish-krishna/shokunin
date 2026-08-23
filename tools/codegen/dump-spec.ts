#!/usr/bin/env bun
// Boots the built host, pulls its OpenAPI document, and writes it to disk. Only this half is ours;
// turning the document into TypeScript is @openapi-codegen's job.
//
// Requires a running Postgres. Program.cs reads Workflows:ConnectionString eagerly and calls
// EnsureCreated before the web host is built, so the app cannot start without a database. Run
// `docker compose up -d` first; CI supplies a postgres service container. This was chosen over
// giving Program.cs an --export-openapi early exit, which would add a second boot path through the
// most order-sensitive file in the repository.

import { mkdir, writeFile } from "node:fs/promises";
import { dirname } from "node:path";

const PORT = 5199;
const SPEC_URL = `http://localhost:${PORT}/swagger/v1/swagger.json`;
const SPEC_PATH = "tools/codegen/openapi.json";

// UseArtifactsOutput=true, set in the root Directory.Build.props. The MSBuild SDK anchors the
// artifacts/ tree at the directory of the NEAREST Directory.Build.props in the normal upward
// search, not the one that actually sets the property: service/src has its own
// Directory.Build.props (it explicitly <Import>s the root one for shared properties, but that
// import does not change where the SDK looks), so it wins and the artifacts/ tree lands under
// service/src/, not the repository root. Confirmed against an actual Release build -- verify
// again with `find . -iname Shokunin.Host.dll` if this ever moves.
const HOST_DLL = "service/src/artifacts/bin/Shokunin.Host/release/Shokunin.Host.dll";
const HOST_CWD = "service/src/Shokunin.Host";

async function dumpSpec(): Promise<unknown> {
  const build = Bun.spawnSync(
    ["dotnet", "build", "service/src/Shokunin.Host", "--configuration", "Release", "--nologo"],
    { stdout: "inherit", stderr: "inherit" },
  );
  if (build.exitCode !== 0) throw new Error("the host failed to build");

  // Run the built dll rather than `dotnet run`: `dotnet run` launches the app as a child process
  // that survives proc.kill(), leaving a zombie holding a lock on the build output.
  const dll = `${process.cwd()}/${HOST_DLL}`;
  const proc = Bun.spawn(["dotnet", dll], {
    cwd: HOST_CWD,
    env: {
      ...process.env,
      ASPNETCORE_URLS: `http://localhost:${PORT}`,
      ASPNETCORE_ENVIRONMENT: "Development",
    },
    stdout: "ignore",
    stderr: "inherit",
  });

  try {
    for (let i = 0; i < 60; i++) {
      try {
        const res = await fetch(SPEC_URL);
        if (res.ok) return await res.json();
      } catch {
        // not listening yet
      }
      await Bun.sleep(1000);
    }
    throw new Error(
      "the host did not serve the OpenAPI spec within 60s -- is Postgres running? (docker compose up -d)",
    );
  } finally {
    proc.kill();
    await proc.exited;
  }
}

const spec = await dumpSpec();
await mkdir(dirname(SPEC_PATH), { recursive: true });
// Trailing newline and two-space indent, fixed, so the committed file is byte-stable across runs
// and the CI diff only ever reflects a real contract change.
await writeFile(SPEC_PATH, JSON.stringify(spec, null, 2) + "\n");
console.log(`wrote ${SPEC_PATH}`);
