#!/usr/bin/env node
// Starts the DBX browser development host for this plugin.
//
// `dbx-plugin dev` cannot be used as-is on Windows: the CLI hands its runtime the project
// as a `\\?\` verbatim path, which cmd.exe refuses as a working directory, so the UI build
// command runs in the wrong place. This launcher starts the same bundled runtime with a
// plain path. It expects the sidecar to be published first (scripts/build.ps1).

import { existsSync, readFileSync } from "node:fs";
import { spawnSync } from "node:child_process";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const project = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const portArgument = process.argv.find((argument) => argument.startsWith("--port="));
const port = portArgument ? Number(portArgument.slice("--port=".length)) : 5190;
const backend = join(project, "backend", "out", "sidecar", "dbx-mysql-debugger.exe");
const runtime = join(project, "node_modules", "@dbx-app", "plugin-cli", "dev-runtime", "runtime.mjs");

if (!existsSync(runtime)) {
  console.error("The DBX plugin CLI is not installed; run `npm install` first.");
  process.exit(1);
}
if (!existsSync(backend)) {
  console.error("The sidecar is not published; run `scripts/build.ps1 -SkipPackage` first.");
  process.exit(1);
}
if (!Number.isInteger(port) || port < 1 || port > 65535) {
  console.error("--port must be an integer between 1 and 65535.");
  process.exit(1);
}

// The build and watch commands are the [dev] arrays of dbx-plugin.toml.
const toml = readFileSync(join(project, "dbx-plugin.toml"), "utf8");
const command = (key) => {
  const match = new RegExp(`^${key}\\s*=\\s*(\\[.*\\])\\s*$`, "m").exec(toml);
  return match ? JSON.parse(match[1]) : undefined;
};
const build = command("ui_build");
const watch = command("ui_watch");

const config = {
  project,
  port,
  backend,
  commands: {
    ...(build ? { ui: build } : {}),
    ...(watch ? { watch } : {}),
  },
};

const result = spawnSync(process.execPath, [runtime, "--config", JSON.stringify(config)], { stdio: "inherit" });
process.exit(result.status ?? 1);
