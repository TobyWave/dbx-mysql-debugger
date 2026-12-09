#!/usr/bin/env node
// Talks to a built sidecar exactly the way the DBX host does (JSON-RPC 2.0, one JSON
// document per line over stdin/stdout) and prints every response. Use it to check a
// published binary without installing the plugin into DBX.
//
//   node scripts/sidecar-probe.mjs <sidecar executable> [options] [method=jsonParams ...]
//
// Options:
//   --host, --port, --user, --database   connection values sent in the lifecycle payload
//   --schema                            helper schema (default dbx_mysql_debug)
//   --password-env NAME                 environment variable holding the password
//
// Without extra method arguments the probe runs the handshake, the connection lifecycle
// and the read-only workbench calls.

import { spawn } from "node:child_process";
import { createInterface } from "node:readline";

const PROVIDER = "dbx-mysql-debugger.connection";

function parseArguments(argv) {
  const options = { host: "127.0.0.1", port: 3306, user: "root", database: "", schema: "dbx_mysql_debug", passwordEnv: "PROBE_MYSQL_PASSWORD", calls: [] };
  const [executable, ...rest] = argv;
  for (let index = 0; index < rest.length; index += 1) {
    const argument = rest[index];
    const flag = { "--host": "host", "--port": "port", "--user": "user", "--database": "database", "--schema": "schema", "--password-env": "passwordEnv" }[argument];
    if (flag) {
      options[flag] = rest[index += 1];
      continue;
    }
    const separator = argument.indexOf("=");
    if (separator < 0) throw new Error(`Unexpected argument: ${argument}`);
    options.calls.push({ method: argument.slice(0, separator), params: JSON.parse(argument.slice(separator + 1)) });
  }
  if (!executable) throw new Error("Usage: sidecar-probe.mjs <sidecar executable> [options] [method=jsonParams ...]");
  options.port = Number(options.port);
  return { executable, options };
}

class SidecarClient {
  constructor(executable) {
    this.sequence = 0;
    this.pending = new Map();
    this.events = [];
    this.garbage = [];
    this.child = spawn(executable, [], { stdio: ["pipe", "pipe", "pipe"] });
    this.exit = new Promise((resolve) => this.child.on("exit", (code) => resolve(code)));
    const lines = createInterface({ input: this.child.stdout });
    lines.on("line", (line) => this.receive(line));
    this.stderr = "";
    this.child.stderr.on("data", (chunk) => { this.stderr += chunk; });
    this.child.stdin.on("error", () => {});
  }

  receive(line) {
    let message;
    try {
      message = JSON.parse(line);
    } catch {
      this.garbage.push(line);
      return;
    }
    const waiter = this.pending.get(message.id);
    if (!waiter) {
      if (message.method) this.events.push(message);
      else this.garbage.push(line);
      return;
    }
    this.pending.delete(message.id);
    waiter(message);
  }

  request(method, params = null) {
    const id = ++this.sequence;
    return new Promise((resolve) => {
      this.pending.set(id, resolve);
      this.child.stdin.write(`${JSON.stringify({ jsonrpc: "2.0", id, method, params })}\n`);
    });
  }

  close() {
    this.child.stdin.end();
    return this.exit;
  }
}

function lifecycle(options) {
  return {
    provider: { id: PROVIDER, databaseType: "mysql-debug" },
    connection: {
      id: "probe-1",
      db_type: "plugin",
      plugin_id: "dbx-mysql-debugger",
      host: options.host,
      port: options.port,
      username: options.user,
      database: options.database,
      connection_secrets: { password: process.env[options.passwordEnv] ?? "" },
      external_config: { engine_schema: options.schema },
      read_only: false,
    },
    runtime: null,
  };
}

function show(label, message) {
  const text = JSON.stringify(message);
  console.log(`${label} ${text.length > 900 ? `${text.slice(0, 900)} …(${text.length} chars)` : text}`);
}

const { executable, options } = parseArguments(process.argv.slice(2));
const sidecar = new SidecarClient(executable);
const connectionId = "probe-1";

show("initialize      ", await sidecar.request("plugin/initialize", { host: { protocolVersions: [1] } }));
if (options.calls.length > 0) {
  await sidecar.request("connection/connect", lifecycle(options));
  for (const call of options.calls) {
    show(`${call.method.padEnd(21)}`, await sidecar.request(call.method, { connectionId, ...call.params }));
  }
} else {
  show("connection/test ", await sidecar.request("connection/test", lifecycle(options)));
  show("connection/connect", await sidecar.request("connection/connect", lifecycle(options)));
  for (const method of ["debug/serverInfo", "debug/engineStatus", "debug/listObjects"]) {
    show(`${method.padEnd(21)}`, await sidecar.request(method, { connectionId }));
  }
  const objects = await sidecar.request("debug/listObjects", { connectionId });
  const routine = (objects.result?.routines?.dbg_demo ?? []).find((item) => item.name === "transfer");
  if (routine) {
    const detail = await sidecar.request("debug/getRoutine", { connectionId, database: "dbg_demo", name: routine.name, type: routine.type });
    console.log(`debug/getRoutine     ${detail.error ? JSON.stringify(detail.error) : `${detail.result.type} ${detail.result.name}, ${detail.result.source.length} chars, sql_mode=${detail.result.sqlMode}`}`);
  }
  const trigger = (objects.result?.triggers?.dbg_demo ?? []).find((item) => item.name === "trg_account_audit");
  if (trigger) {
    const detail = await sidecar.request("debug/getTrigger", { connectionId, database: "dbg_demo", name: trigger.name });
    console.log(`debug/getTrigger     ${detail.error ? JSON.stringify(detail.error) : `TRIGGER ${detail.result.name}, ${detail.result.source.length} chars`}`);
  }
  show("connection/disconnect", await sidecar.request("connection/disconnect", lifecycle(options)));
}

const exitCode = await sidecar.close();
if (sidecar.garbage.length > 0) {
  console.log(`FAIL: ${sidecar.garbage.length} line(s) on stdout were not part of the protocol:`);
  for (const line of sidecar.garbage) console.log(`  ${line.slice(0, 200)}`);
}
if (sidecar.events.length > 0) console.log(`events: ${sidecar.events.length}`);
console.log(`sidecar exit code ${exitCode}`);
process.exit(sidecar.garbage.length > 0 || exitCode !== 0 ? 1 : 0);
