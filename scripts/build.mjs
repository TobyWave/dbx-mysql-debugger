#!/usr/bin/env node
// Builds the plugin end to end: the UI, the .NET sidecar and the installable .dbxp.
//
//   node scripts/build.mjs [--skip-install] [--skip-ui] [--skip-package] [--target=windows-x64|windows-arm64|darwin-arm64|darwin-x64|linux-x64|all]
//
// Supports Windows, macOS (Apple Silicon & Intel), and Linux targets.
// The DBX plugin CLI only knows how to build Rust and Go backends, so the sidecar is
// published first and a copy of the host-runnable sidecar is put on PATH as `cargo`:
// the executable answers the CLI's `cargo build` call by placing the target-platform
// sidecar binary (via DBX_SIDECAR_BINARY) where cargo would have written its output.

import { spawnSync } from "node:child_process";
import { chmodSync, copyFileSync, existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync } from "node:fs";
import { createHash } from "node:crypto";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const project = resolve(dirname(fileURLToPath(import.meta.url)), "..");

const TARGET_MAP = {
  "windows-x64": { rid: "win-x64", suffix: ".exe", cliTarget: "windows-x64" },
  "windows-arm64": { rid: "win-arm64", suffix: ".exe", cliTarget: "windows-arm64" },
  "darwin-arm64": { rid: "osx-arm64", suffix: "", cliTarget: "darwin-arm64" },
  "darwin-x64": { rid: "osx-x64", suffix: "", cliTarget: "darwin-x64" },
  "linux-x64": { rid: "linux-x64", suffix: "", cliTarget: "linux-x64" },
};

const HOST_TARGET_KEY = {
  "win32-x64": "windows-x64",
  "win32-arm64": "windows-arm64",
  "darwin-arm64": "darwin-arm64",
  "darwin-x64": "darwin-x64",
  "linux-x64": "linux-x64",
}[`${process.platform}-${process.arch}`];

const options = new Set();
let requestedTarget = null;
for (const arg of process.argv.slice(2)) {
  if (arg.startsWith("--target=")) {
    requestedTarget = arg.slice("--target=".length).trim().toLowerCase();
  } else if (["--skip-install", "--skip-ui", "--skip-package"].includes(arg)) {
    options.add(arg);
  } else {
    fail(`Unknown option: ${arg}`);
  }
}

if (!HOST_TARGET_KEY) fail(`Building the sidecar is not supported on host ${process.platform}-${process.arch}.`);

const targetsToBuild = requestedTarget === "all"
  ? Object.keys(TARGET_MAP)
  : [requestedTarget ?? HOST_TARGET_KEY];

for (const t of targetsToBuild) {
  if (!TARGET_MAP[t]) fail(`Unknown target '${t}'. Supported: ${Object.keys(TARGET_MAP).join(", ")}, all`);
}

const hostInfo = TARGET_MAP[HOST_TARGET_KEY];
const npmCli = process.env.npm_execpath
  || [
    join(dirname(process.execPath), "node_modules", "npm", "bin", "npm-cli.js"),
    join(dirname(process.execPath), "..", "lib", "node_modules", "npm", "bin", "npm-cli.js"),
  ].find((p) => existsSync(p))
  || "npm";
const local = (name) => join(project, "node_modules", name);
const sidecarRoot = join(project, "backend", "out", "sidecar");
const shimDirectory = join(project, "tools", "bin");
const manifest = JSON.parse(readFileSync(join(project, "manifest.json"), "utf8"));

function fail(message) {
  console.error(`\nbuild failed: ${message}`);
  process.exit(1);
}

function run(title, command, args, extraEnvironment = {}) {
  console.log(`\n==> ${title}`);
  const result = spawnSync(command, args, { cwd: project, stdio: "inherit", shell: false, env: { ...process.env, ...extraEnvironment } });
  if (result.error) fail(`Cannot start ${command}: ${result.error.message}`);
  if (result.status !== 0) fail(`${title} exited with code ${result.status}`);
}

/** The version of the plugin must be identical everywhere the host or CLI compares it. */
function checkVersions() {
  const cargo = /^version\s*=\s*"([^"]+)"/m.exec(readFileSync(join(project, "backend", "Cargo.toml"), "utf8"))?.[1];
  const sidecar = /<Version>\s*([^<]+?)\s*<\/Version>/.exec(readFileSync(join(project, "backend", "src", "Core", "DbxMySqlDebugger.Core.csproj"), "utf8"))?.[1];
  const versions = {
    "manifest.json": manifest.version,
    "backend/Cargo.toml": cargo ?? "<missing>",
    "backend/src/Core/DbxMySqlDebugger.Core.csproj": sidecar ?? "<missing>",
  };
  if (new Set(Object.values(versions)).size !== 1) {
    fail(`the plugin version must be the same everywhere, found ${JSON.stringify(versions, null, 2)}`);
  }
  return manifest.version;
}

function resolveGitRevision() {
  if (process.env.GITHUB_SHA && /^[0-9a-f]{7,40}$/i.test(process.env.GITHUB_SHA)) {
    return process.env.GITHUB_SHA.trim();
  }
  try {
    const res = spawnSync("git", ["rev-parse", "HEAD"], { cwd: project, encoding: "utf8", shell: false });
    if (res.status === 0 && res.stdout && /^[0-9a-f]{7,40}$/i.test(res.stdout.trim())) {
      return res.stdout.trim();
    }
  } catch {}
  return "";
}

function publishSidecar(targetKey, outDir) {
  const info = TARGET_MAP[targetKey];
  for (const directory of ["backend/src/Host/bin", "backend/src/Host/obj", "backend/src/Core/bin", "backend/src/Core/obj"]) {
    rmSync(join(project, directory), { recursive: true, force: true });
  }
  rmSync(outDir, { recursive: true, force: true });
  const revision = resolveGitRevision();
  const publishArgs = [
    "publish", join("backend", "src", "Host", "DbxMySqlDebugger.csproj"),
    "-c", "Release", "-r", info.rid, "--self-contained", "true",
    "-p:PublishSingleFile=true", "-p:PublishTrimmed=true", "-p:TrimMode=partial",
    "-p:EnableCompressionInSingleFile=true",
    "-p:IncludeSourceRevisionInInformationalVersion=true",
    "-o", outDir,
    "-nologo", "-v", "q",
  ];
  if (revision) publishArgs.push(`-p:SourceRevisionId=${revision}`);
  run(`Publishing the sidecar (${targetKey} / ${info.rid})`, "dotnet", publishArgs);
  const binaryPath = join(outDir, "dbx-mysql-debugger" + info.suffix);
  if (!existsSync(binaryPath)) fail(`the sidecar executable was not produced at ${binaryPath}`);
  if (process.platform !== "win32") {
    try { chmodSync(binaryPath, 0o755); } catch {}
  }
  return binaryPath;
}

checkVersions();

if (!options.has("--skip-install") || !existsSync(local("vite/bin/vite.js"))) {
  run("Installing UI dependencies", process.execPath, [npmCli, existsSync(join(project, "package-lock.json")) ? "ci" : "install", "--no-audit", "--no-fund"]);
}

if (!options.has("--skip-ui")) {
  run("Type-checking the UI", process.execPath, [local("svelte-check/bin/svelte-check"), "--tsconfig", "./tsconfig.json"]);
  run("Building the UI", process.execPath, [local("vite/bin/vite.js"), "build"]);
}

const producedBinaries = new Map();

// Only build the host-runnable cargo shim when we are going to invoke dbx-plugin package.
if (!options.has("--skip-package")) {
  const hostSidecarBinary = targetsToBuild.includes(HOST_TARGET_KEY)
    ? publishSidecar(HOST_TARGET_KEY, sidecarRoot)
    : publishSidecar(HOST_TARGET_KEY, join(project, "backend", "out", "shim-host"));
  if (targetsToBuild.includes(HOST_TARGET_KEY)) {
    producedBinaries.set(HOST_TARGET_KEY, hostSidecarBinary);
  }
  mkdirSync(shimDirectory, { recursive: true });
  const cargoShimPath = join(shimDirectory, "cargo" + hostInfo.suffix);
  copyFileSync(hostSidecarBinary, cargoShimPath);
  if (process.platform !== "win32") {
    try { chmodSync(cargoShimPath, 0o755); } catch {}
  }
}

for (const targetKey of targetsToBuild) {
  if (producedBinaries.has(targetKey)) continue;
  const outDir = targetKey === HOST_TARGET_KEY
    ? sidecarRoot
    : join(project, "backend", "out", `sidecar-${targetKey}`);
  const binPath = publishSidecar(targetKey, outDir);
  producedBinaries.set(targetKey, binPath);
}

if (options.has("--skip-package")) {
  for (const [targetKey, binPath] of producedBinaries) {
    console.log(`\nSidecar [${targetKey}]: ${binPath} (${(statSync(binPath).size / 1024 / 1024).toFixed(1)} MB)`);
  }
} else {
  const separator = process.platform === "win32" ? ";" : ":";
  const skippedCrossTargets = [];
  for (const [targetKey, binPath] of producedBinaries) {
    if (requestedTarget === "all" && targetKey !== HOST_TARGET_KEY) {
      skippedCrossTargets.push([targetKey, binPath]);
      continue;
    }
    const cliArgs = [local("@dbx-app/plugin-cli/bin/dbx-plugin.js"), "package", "."];
    if (targetKey !== HOST_TARGET_KEY) {
      cliArgs.push("--target", TARGET_MAP[targetKey].cliTarget);
    }
    run(`Packaging the plugin (${targetKey})`, process.execPath, cliArgs, {
      PATH: `${shimDirectory}${separator}${process.env.PATH ?? ""}`,
      DBX_SIDECAR_BINARY: binPath,
    });
  }

  for (const [targetKey, binPath] of skippedCrossTargets) {
    console.log(`\nSidecar [${targetKey}]: ${binPath} (${(statSync(binPath).size / 1024 / 1024).toFixed(1)} MB) — package .dbxp on ${targetKey}`);
  }

  const distribution = join(project, "dist");
  const packages = existsSync(distribution)
    ? readdirSync(distribution).filter((name) => name.endsWith(".dbxp") && name.includes(manifest.version)).map((name) => join(distribution, name))
    : [];
  if (packages.length === 0) fail("no .dbxp package was produced");
  for (const path of packages) {
    const bytes = readFileSync(path);
    console.log(`\nPackage: ${path}`);
    console.log(`Size:    ${(bytes.length / 1024 / 1024).toFixed(1)} MB`);
    console.log(`SHA-256: ${createHash("sha256").update(bytes).digest("hex")}`);
  }
}
