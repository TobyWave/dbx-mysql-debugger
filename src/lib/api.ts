import { SidecarError, toSidecarError } from "./errors";
import { bridge } from "./host";

/** Result types of the sidecar's `debug/*` methods. */

export interface ActiveConnectionInfo {
  id: string;
  name: string;
  database: string | null;
  active: boolean;
  quick?: boolean;
}

export interface QuickConnectRequest {
  id?: string;
  name: string;
  host: string;
  port: number;
  username: string;
  password: string;
  database?: string;
  sslMode?: string;
  sslCa?: string;
  sslCert?: string;
  sslKey?: string;
  sshHost?: string;
  sshPort?: number;
  sshUser?: string;
  sshKeyPath?: string;
  sshProxyJump?: string;
  engineSchema?: string;
  parkTimeoutSecs?: number;
  savePassword?: boolean;
  useSavedPassword?: boolean;
}

export interface QuickConnectTestResult {
  success: boolean;
  version?: string;
  message: string;
}

export interface QuickConnectResult {
  id: string;
  name: string;
  host: string;
  port: number;
  username: string;
  database: string | null;
  version: string;
  quick: boolean;
  hasSavedPassword?: boolean;
}

export interface NativeConnectionHint {
  id: string;
  name: string;
  dbType: string;
  database: string | null;
  host?: string | null;
  port?: number | null;
  username?: string | null;
}

export interface SidecarConnections {
  connections: ActiveConnectionInfo[];
  nativeHints: NativeConnectionHint[];
  savedSecretIds?: string[];
}

export interface ServerInfo {
  version: string;
  dialect?: "mysql" | "mariadb";
  currentUser: string;
  logBin: boolean;
  readOnly: boolean;
  characterSetServer: string;
  collationServer: string;
  sqlMode: string;
  engineSchema: string;
}

export interface EngineStatus {
  schema: string;
  installed: boolean;
  version: string | null;
  latest: string;
  upToDate: boolean;
}

export type ObjectKind = "PROCEDURE" | "FUNCTION" | "TRIGGER" | "EVENT" | "TABLE" | "VIEW" | "SCRIPT";

export interface RoutineSummary {
  name: string;
  type: string;
  returnType: string | null;
  comment: string | null;
}

export interface TriggerSummary {
  name: string;
  table: string;
  timing: string;
  event: string;
}

export interface EventSummary {
  name: string;
  status: string;
  eventType: string;
  schedule: string | null;
}

export interface TableSummary {
  name: string;
  type: "TABLE" | "VIEW";
}

export interface ServerObjects {
  databases: string[];
  routines: Record<string, RoutineSummary[]>;
  triggers: Record<string, TriggerSummary[]>;
  events?: Record<string, EventSummary[]>;
  /** Absent from a sidecar older than this workbench. */
  tables?: Record<string, TableSummary[]>;
}

export interface TableColumnsResponse {
  database: string;
  columns: Record<string, string[]>;
}

export interface TablePreviewResponse {
  database: string;
  name: string;
  uncommitted: boolean;
  columns: string[];
  rows: (string | null)[][];
  truncated: boolean;
}

export interface ReferenceItem {
  database: string;
  name: string;
  type: ObjectKind;
  line: number;
  snippet: string;
}

export interface FindReferencesResponse {
  database: string;
  name: string;
  type: ObjectKind;
  callers: ReferenceItem[];
  callees: ReferenceItem[];
}

export interface ExplainResponse {
  database: string;
  sql: string;
  columns: string[];
  rows: (string | null)[][];
  jsonPlan?: string | null;
  analyzeTree?: string | null;
  durationMs?: number | null;
  statusMetrics?: Record<string, number> | null;
  warnings?: string[];
}

export interface ObjectSource {
  database: string;
  name: string;
  type: ObjectKind;
  source: string;
}

/** What `debug/getTable` gives: the statement that creates a table or a view. */
export interface TableSource {
  database: string;
  name: string;
  type: "TABLE" | "VIEW";
  source: string;
}

export type RoutineType = "PROCEDURE" | "FUNCTION" | "TRIGGER" | "EVENT";

/** How the debugger may run after execution stopped. */
export type Step = "continue" | "into" | "over" | "out" | "runTo" | "setNext";

/** Instrumentation strategy for called procedures. */
export type InstrumentScope = "lazy" | "all" | "breakpoints" | "entry";

/** Execution strategy for standalone SQL scripts. */
export type ScriptMode = "auto" | "direct" | "procedure";

/** Session execution options. */
export interface DebugOptions {
  pauseOnCaughtError?: boolean;
  rollbackOnFinish?: boolean;
  instrumentScope?: InstrumentScope;
  preambleSql?: string;
  triggerSql?: string;
  pauseOnExit?: boolean;
  scriptMode?: ScriptMode;
  attachMode?: boolean;
  maxResultRows?: number;
}

/** Rich breakpoint specification sent to the sidecar and stored in UI storage. */
export interface BreakpointSpec {
  line: number;
  enabled: boolean;
  condition?: string;
  hitCount?: number;
  logMessage?: string;
}

/** Where one statement of a routine starts and ends in the source as it is shown. Lines are 1-based. */
export interface StatementMap {
  id: number;
  line: number;
  endLine: number;
}

export interface ParameterSpec {
  name: string;
  type: string;
  direction: "in" | "out" | "inout";
}

/** A routine as the debugger sees it: what it takes, where its statements are, and its source as the user wrote it. */
export interface UnitInfo {
  id: number;
  type: RoutineType;
  database: string;
  name: string;
  parameters: ParameterSpec[];
  statements: StatementMap[];
  /** The original source; while the session runs the server has the instrumented form. */
  source: string;
  /** True for client-side direct SQL script sessions (supports Set Next Statement). */
  isDirectScript?: boolean;
}

export interface PrepareIssue {
  message: string;
  line?: number;
}

/** Answer of `debug/prepare`: the routine's source, and what is needed to debug it. */
export interface PreparedRoutine extends ObjectSource {
  /** The sql_mode the routine was created with, which its text is read under. */
  sqlMode?: string;
  /** Resolved script execution mode returned by `debug/prepareScript`. */
  resolvedScriptMode?: "direct" | "procedure";
  /** Null when the routine cannot be instrumented; `issue` then says why. */
  unit?: UnitInfo | null;
  issue?: PrepareIssue | null;
}

export interface BreakpointInfo {
  unit: number;
  statementId: number;
  /** The line the statement starts on; null when the routine has no such statement. */
  line: number | null;
  enabled?: boolean;
  condition?: string | null;
  hitCount?: number | null;
  currentHits?: number;
  logMessage?: string | null;
}

export interface WatchpointHitInfo {
  name: string;
  oldValue: string | null;
  newValue: string | null;
}

export interface TraceLogInfo {
  seq: number;
  timestamp: string;
  unit: number;
  routine: string;
  line: number | null;
  kind: "logpoint" | "watchpoint" | string;
  message: string;
}

export interface VariableInfo {
  name: string;
  type: string;
  /** The value as MySQL shows it; null is NULL. */
  value: string | null;
  truncated: boolean;
}

export interface FrameInfo {
  depth: number;
  unit: number;
  type: RoutineType;
  database: string;
  name: string;
  statementId: number;
  line: number | null;
  endLine: number | null;
  isError: boolean;
  errorCode: number | null;
  sqlState: string | null;
  message: string | null;
  /** Captured variables of this frame (engine 0.2.0+). */
  variables?: VariableInfo[] | null;
}

export interface PauseInfo {
  /** Innermost frame first. */
  stack: FrameInfo[];
  /** Of the innermost frame (compat alias for stack[0].variables). */
  variables: VariableInfo[];
  /** Active execution time since the previous pause (or start) in milliseconds. */
  stepElapsedMs?: number | null;
  /** Set when execution paused because a watched variable's value changed. */
  watchpointHit?: WatchpointHitInfo | null;
}

export interface EvalResult {
  value: string | null;
  isNull: boolean;
  type: string;
  error: string | null;
}

export interface TableInfo {
  columns: string[];
  rows: (string | null)[][];
  truncated: boolean;
}

export type Outcome = "finished" | "failed" | "stopped" | "notStarted";

export interface SkippedRoutine {
  type: string;
  database: string;
  name: string;
  message: string;
  reason: string;
}

/** Breakpoints of a routine other than the one started. */
export interface UnitBreakpoints {
  database: string;
  name: string;
  type: RoutineType;
  breakpoints: BreakpointSpec[];
}

export interface ResultInfo {
  outcome: Outcome;
  reason: string | null;
  errorKind: string | null;
  errorCode: number | null;
  sqlState: string | null;
  message: string | null;
  outputs: { name: string; value: string | null }[];
  results: TableInfo[];
  rolledBack?: boolean;
  elapsedMs?: number;
}

export type SessionStatus = "starting" | "listening" | "running" | "paused" | "ended";

export interface ProgressInfo {
  phase: string;
  current: number;
  total: number;
  detail: string | null;
}

export interface StatementTimingInfo {
  unit: number;
  statementId: number;
  line: number | null;
  totalMs: number;
  lastMs: number;
  hits: number;
}

export interface SessionSnapshot {
  sessionId: string;
  seq: number;
  status: SessionStatus;
  breakpoints: BreakpointInfo[];
  pause: PauseInfo | null;
  result: ResultInfo | null;
  units: UnitInfo[] | null;
  skipped?: SkippedRoutine[] | null;
  pauseOnCaughtError?: boolean;
  progress?: ProgressInfo | null;
  timings?: StatementTimingInfo[] | null;
  liveResults?: TableInfo[] | null;
  isAttach?: boolean;
  traceLogs?: TraceLogInfo[] | null;
  watchpoints?: string[] | null;
}

const WAIT_MS = 20000;
const WAIT_TIMEOUT = { timeoutMs: 30000 };

function requireBridge() {
  const host = bridge();
  if (!host) throw new SidecarError("NO_HOST", "window.dbxPlugin is not available");
  return host;
}

async function settled(request: Promise<unknown>): Promise<unknown> {
  try {
    return await request;
  } catch (error) {
    throw toSidecarError(error);
  }
}

export const api = {
  async listConnections(): Promise<SidecarConnections> {
    return (await settled(requireBridge().invoke("debug/listConnections", {}))) as SidecarConnections;
  },
  async testQuickConnect(params: QuickConnectRequest): Promise<QuickConnectTestResult> {
    return (await settled(requireBridge().invoke("debug/testQuickConnect", params, { timeoutMs: 20000 }))) as QuickConnectTestResult;
  },
  async quickConnect(params: QuickConnectRequest): Promise<QuickConnectResult> {
    return (await settled(requireBridge().invoke("debug/quickConnect", params, { timeoutMs: 20000 }))) as QuickConnectResult;
  },
  async quickDisconnect(connectionId: string, deleteSecret = false): Promise<{ ok: boolean }> {
    return (await settled(requireBridge().invoke("debug/quickDisconnect", { connectionId, deleteSecret }))) as { ok: boolean };
  },
  async serverInfo(connectionId: string): Promise<ServerInfo> {
    return (await settled(requireBridge().invoke("debug/serverInfo", { connectionId }))) as ServerInfo;
  },
  async engineStatus(connectionId: string): Promise<EngineStatus> {
    return (await settled(requireBridge().invoke("debug/engineStatus", { connectionId }))) as EngineStatus;
  },
  async listObjects(connectionId: string): Promise<ServerObjects> {
    return (await settled(requireBridge().invoke("debug/listObjects", { connectionId }))) as ServerObjects;
  },
  async getRoutine(
    connectionId: string, database: string, name: string, type: "PROCEDURE" | "FUNCTION",
  ): Promise<ObjectSource> {
    return (await settled(requireBridge().invoke("debug/getRoutine", { connectionId, database, name, type }))) as ObjectSource;
  },
  async getTrigger(connectionId: string, database: string, name: string): Promise<ObjectSource> {
    return (await settled(requireBridge().invoke("debug/getTrigger", { connectionId, database, name }))) as ObjectSource;
  },
  async getTable(connectionId: string, database: string, name: string): Promise<TableSource> {
    return (await settled(requireBridge().invoke("debug/getTable", { connectionId, database, name }))) as TableSource;
  },
  async getTableColumns(connectionId: string, database: string, tables?: string[]): Promise<TableColumnsResponse> {
    return (await settled(requireBridge().invoke(
      "debug/getTableColumns", { connectionId, database, tables },
    ))) as TableColumnsResponse;
  },
  async previewTable(connectionId: string, database: string, name: string, limit = 100): Promise<TablePreviewResponse> {
    return (await settled(requireBridge().invoke(
      "debug/previewTable", { connectionId, database, name, limit }, { timeoutMs: 15000 },
    ))) as TablePreviewResponse;
  },
  async explain(connectionId: string, database: string, sql: string, analyze = false): Promise<ExplainResponse> {
    return (await settled(requireBridge().invoke(
      "debug/explain", { connectionId, database, sql, analyze }, { timeoutMs: 25000 },
    ))) as ExplainResponse;
  },
  async findReferences(connectionId: string, database: string, name: string, type: ObjectKind): Promise<FindReferencesResponse> {
    return (await settled(requireBridge().invoke(
      "debug/findReferences", { connectionId, database, name, type }, { timeoutMs: 20000 },
    ))) as FindReferencesResponse;
  },
  async saveRoutine(
    connectionId: string, database: string, name: string, type: RoutineType, source: string,
  ): Promise<PreparedRoutine> {
    return (await settled(requireBridge().invoke(
      "debug/saveRoutine", { connectionId, database, name, type, source }, { timeoutMs: 20000 },
    ))) as PreparedRoutine;
  },
  async dropObject(
    connectionId: string, database: string, name: string, type: RoutineType,
  ): Promise<{ ok: boolean }> {
    return (await settled(requireBridge().invoke(
      "debug/dropObject", { connectionId, database, name, type }, { timeoutMs: 15000 },
    ))) as { ok: boolean };
  },

  // ------------------------------------------------------------ debug sessions

  async prepare(connectionId: string, database: string, name: string, type: RoutineType, pauseOnExit = false): Promise<PreparedRoutine> {
    return (await settled(requireBridge().invoke("debug/prepare", { connectionId, database, name, type, pauseOnExit }))) as PreparedRoutine;
  },
  async prepareScript(connectionId: string, database: string, script: string, name?: string, scriptMode?: ScriptMode): Promise<PreparedRoutine> {
    return (await settled(requireBridge().invoke("debug/prepareScript", { connectionId, database, script, name, scriptMode }))) as PreparedRoutine;
  },
  async start(
    connectionId: string, database: string, name: string, type: RoutineType,
    parameters: Record<string, string | null>, breakpoints: BreakpointSpec[], initial: "continue" | "into",
    others: UnitBreakpoints[] = [], options?: DebugOptions, watchpoints?: string[],
  ): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke(
      "debug/start", { connectionId, database, name, type, parameters, breakpoints, initial, unitBreakpoints: others, options, watchpoints },
    ))) as SessionSnapshot;
  },
  async startAttach(
    connectionId: string, database: string, name: string, type: RoutineType,
    breakpoints: BreakpointSpec[], initial: "continue" | "into",
    others: UnitBreakpoints[] = [], options?: DebugOptions, watchpoints?: string[],
  ): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke(
      "debug/startAttach", { connectionId, database, name, type, breakpoints, initial, unitBreakpoints: others, options, watchpoints },
    ))) as SessionSnapshot;
  },
  async startScript(
    connectionId: string, database: string, script: string,
    breakpoints: BreakpointSpec[], initial: "continue" | "into",
    others: UnitBreakpoints[] = [], options?: DebugOptions, startLine?: number, watchpoints?: string[],
  ): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke(
      "debug/startScript", { connectionId, database, script, breakpoints, initial, unitBreakpoints: others, options, startLine, watchpoints },
    ))) as SessionSnapshot;
  },
  async runFunction(
    connectionId: string, database: string, name: string,
    parameters: Record<string, string | null>, options?: DebugOptions,
  ): Promise<ResultInfo> {
    return (await settled(requireBridge().invoke(
      "debug/runFunction", { connectionId, database, name, parameters, options }, { timeoutMs: 60000 },
    ))) as ResultInfo;
  },
  async state(sessionId: string): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/state", { sessionId }))) as SessionSnapshot;
  },
  async sessionOf(connectionId: string): Promise<SessionSnapshot | null> {
    return (await settled(requireBridge().invoke("debug/state", { connectionId }))) as SessionSnapshot | null;
  },
  async continue(sessionId: string, step: Step, target?: { unit: number; line: number }): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke(
      "debug/continue", { sessionId, step, unit: target?.unit, line: target?.line },
    ))) as SessionSnapshot;
  },
  async pause(sessionId: string): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/pause", { sessionId }))) as SessionSnapshot;
  },
  async stop(sessionId: string): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/stop", { sessionId }, { timeoutMs: 20000 }))) as SessionSnapshot;
  },
  async setBreakpoints(sessionId: string, unit: number, breakpoints: BreakpointSpec[]): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/setBreakpoints", { sessionId, unit, breakpoints }))) as SessionSnapshot;
  },
  async setRoutineBreakpoints(
    sessionId: string, database: string, name: string, type: RoutineType, breakpoints: BreakpointSpec[],
  ): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke(
      "debug/setBreakpoints", { sessionId, database, name, type, breakpoints },
    ))) as SessionSnapshot;
  },
  async enableBreakpoints(sessionId: string, enabled: boolean): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/enableBreakpoints", { sessionId, enabled }))) as SessionSnapshot;
  },
  async setWatchpoints(sessionId: string, watchpoints: string[]): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/setWatchpoints", { sessionId, watchpoints }))) as SessionSnapshot;
  },
  async evaluate(sessionId: string, expression: string, depth = 0): Promise<EvalResult> {
    return (await settled(requireBridge().invoke("debug/evaluate", { sessionId, expression, depth }, { timeoutMs: 10000 }))) as EvalResult;
  },
  async setVariable(sessionId: string, name: string, value: string | null, isNull: boolean, depth = 0): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/setVariable", { sessionId, name, value, isNull, depth }))) as SessionSnapshot;
  },
  async setOptions(sessionId: string, options: { pauseOnCaughtError?: boolean }): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke("debug/setOptions", { sessionId, ...options }))) as SessionSnapshot;
  },
  async waitEvent(sessionId: string, after: number): Promise<SessionSnapshot> {
    return (await settled(requireBridge().invoke(
      "debug/waitEvent", { sessionId, after, waitMs: WAIT_MS }, WAIT_TIMEOUT,
    ))) as SessionSnapshot;
  },
  async deployEngine(connectionId: string): Promise<EngineStatus> {
    return (await settled(requireBridge().invoke("debug/engineDeploy", { connectionId }, { timeoutMs: 60000 }))) as EngineStatus;
  },
  async uninstallEngine(connectionId: string): Promise<EngineStatus> {
    return (await settled(requireBridge().invoke("debug/engineUninstall", { connectionId }, { timeoutMs: 30000 }))) as EngineStatus;
  },
};
