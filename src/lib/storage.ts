import type { BreakpointSpec, DebugOptions, RoutineType } from "./api";
import type { Arguments } from "./debug.svelte";
import { bridge } from "./host";

/** A saved parameter run in recent history. */
export interface ParamHistoryEntry {
  at: number;
  args: Arguments;
}

/** A user-named parameter preset for a routine. */
export interface ParamPreset {
  id: string;
  name: string;
  args: Arguments;
}

/** Persisted parameter state for one routine. */
export interface RoutineParamsStore {
  last?: Arguments;
  history: ParamHistoryEntry[];
  presets: ParamPreset[];
  preambleSql?: string;
}

/** A saved non-secret quick-connect profile managed directly inside the debugger workbench. */
export type QuickSslMode = "disabled" | "preferred" | "required" | "verify-ca" | "verify-full";

export interface QuickConnectionProfile {
  id: string;
  name: string;
  host: string;
  port: number;
  username: string;
  database?: string;
  sslMode: QuickSslMode;
  sslCa?: string;
  sslCert?: string;
  sslKey?: string;
  sshHost?: string;
  sshPort?: number;
  sshUser?: string;
  sshKeyPath?: string;
  sshProxyJump?: string;
  engineSchema: string;
  parkTimeoutSecs: number;
}

/** A persisted standalone SQL script draft. */
export interface SavedScriptDraft {
  id: string;
  name: string;
  database: string;
  source: string;
  breakpoints: BreakpointSpec[];
}

/** A recently opened or debugged routine on a connection. */
export interface RecentRoutine {
  database: string;
  name: string;
  type: RoutineType;
  at: number;
}

export type DockPosition = "bottom" | "right";

/** Persisted workbench pane sizes. */
export interface LayoutState {
  treeWidth: number;
  panelWidth: number;
  resultsHeight: number;
  resultsOpen: boolean;
  treeCollapsed: boolean;
  dockPosition: DockPosition;
  bottomHeight: number;
  bottomOpen: boolean;
  bottomSplitRatio: number;
}

export const DEFAULT_LAYOUT: LayoutState = {
  treeWidth: 256,
  panelWidth: 320,
  resultsHeight: 210,
  resultsOpen: false,
  treeCollapsed: false,
  dockPosition: "bottom",
  bottomHeight: 230,
  bottomOpen: true,
  bottomSplitRatio: 0.56,
};

export const DEFAULT_DEBUG_OPTIONS: DebugOptions = {
  pauseOnCaughtError: true,
  rollbackOnFinish: false,
  instrumentScope: "lazy",
  pauseOnExit: true,
  scriptMode: "auto",
};

const MAX_HISTORY = 5;
const MAX_RECENT = 10;

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

/** Low-level safe read from `window.dbxPlugin.storage`. Never throws. */
async function readKey<T>(key: string, fallback: T): Promise<T> {
  const storage = bridge()?.storage;
  if (!storage) return fallback;
  try {
    const raw = await storage.get(key);
    return raw == null ? fallback : (raw as T);
  } catch {
    return fallback;
  }
}

/** Low-level safe write to `window.dbxPlugin.storage`. Never throws. */
async function writeKey(key: string, value: unknown): Promise<void> {
  const storage = bridge()?.storage;
  if (!storage) return;
  try {
    await storage.set(key, value);
  } catch {
    // Storage quota or unsupported older host should never interrupt debugging.
  }
}

export const store = {
  async loadLayout(): Promise<LayoutState> {
    const saved = await readKey<Partial<LayoutState>>("layout.v1", {});
    return {
      treeWidth: typeof saved.treeWidth === "number" ? Math.max(160, Math.min(520, saved.treeWidth)) : DEFAULT_LAYOUT.treeWidth,
      panelWidth: typeof saved.panelWidth === "number" ? Math.max(220, Math.min(600, saved.panelWidth)) : DEFAULT_LAYOUT.panelWidth,
      resultsHeight: typeof saved.resultsHeight === "number" ? Math.max(110, Math.min(520, saved.resultsHeight)) : DEFAULT_LAYOUT.resultsHeight,
      resultsOpen: saved.resultsOpen === true,
      treeCollapsed: saved.treeCollapsed === true,
      dockPosition: saved.dockPosition === "right" ? "right" : "bottom",
      bottomHeight: typeof saved.bottomHeight === "number" ? Math.max(130, Math.min(560, saved.bottomHeight)) : DEFAULT_LAYOUT.bottomHeight,
      bottomOpen: saved.bottomOpen !== false,
      bottomSplitRatio: typeof saved.bottomSplitRatio === "number" ? Math.max(0.25, Math.min(0.75, saved.bottomSplitRatio)) : DEFAULT_LAYOUT.bottomSplitRatio,
    };
  },

  async saveLayout(layout: LayoutState): Promise<void> {
    await writeKey("layout.v1", layout);
  },

  async loadOptions(): Promise<DebugOptions> {
    const savedV2 = await readKey<Partial<DebugOptions> | null>("debugOptions.v2", null);
    if (savedV2) {
      const scope = savedV2.instrumentScope;
      const sm = savedV2.scriptMode;
      return {
        pauseOnCaughtError: savedV2.pauseOnCaughtError !== false,
        rollbackOnFinish: savedV2.rollbackOnFinish === true,
        instrumentScope: scope === "all" || scope === "entry" || scope === "breakpoints" || scope === "lazy" ? scope : "lazy",
        pauseOnExit: savedV2.pauseOnExit !== false,
        scriptMode: sm === "direct" || sm === "procedure" || sm === "auto" ? sm : "auto",
      };
    }
    // Migrate v1 preferences: upgrade the old default ("all") to "lazy" for instant startup while keeping explicit entry/breakpoints choices.
    const savedV1 = await readKey<Partial<DebugOptions>>("debugOptions.v1", {});
    return {
      pauseOnCaughtError: savedV1.pauseOnCaughtError !== false,
      rollbackOnFinish: savedV1.rollbackOnFinish === true,
      instrumentScope: savedV1.instrumentScope === "entry" || savedV1.instrumentScope === "breakpoints" ? savedV1.instrumentScope : "lazy",
      pauseOnExit: true,
      scriptMode: "auto",
    };
  },

  async saveOptions(options: DebugOptions): Promise<void> {
    await writeKey("debugOptions.v2", {
      pauseOnCaughtError: options.pauseOnCaughtError !== false,
      rollbackOnFinish: options.rollbackOnFinish === true,
      instrumentScope: options.instrumentScope ?? "lazy",
      pauseOnExit: options.pauseOnExit !== false,
      scriptMode: options.scriptMode ?? "auto",
    });
  },

  /** Maps a native DBX MySQL connection id to a MySQL Debugger connection id. */
  async loadBindings(): Promise<Record<string, string>> {
    const raw = await readKey<unknown>("nativeBindings.v1", {});
    if (!isRecord(raw)) return {};
    const result: Record<string, string> = {};
    for (const [k, v] of Object.entries(raw)) {
      if (typeof v === "string" && v) result[k] = v;
    }
    return result;
  },

  async saveBindings(bindings: Record<string, string>): Promise<void> {
    await writeKey("nativeBindings.v1", bindings);
  },

  /** Saved non-secret quick-connect profiles (passwords are never persisted in host storage). */
  async loadQuickConnections(): Promise<QuickConnectionProfile[]> {
    const raw = await readKey<unknown>("quickConnections.v1", []);
    if (!Array.isArray(raw)) return [];
    const validSsl = new Set<QuickSslMode>(["disabled", "preferred", "required", "verify-ca", "verify-full"]);
    const list: QuickConnectionProfile[] = [];
    for (const item of raw) {
      if (!isRecord(item)) continue;
      const id = typeof item.id === "string" ? item.id.trim() : "";
      const host = typeof item.host === "string" ? item.host.trim() : "";
      if (!id.startsWith("quick:") || !host) continue;
      const port = typeof item.port === "number" && Number.isInteger(item.port) && item.port > 0 && item.port <= 65535
        ? item.port
        : 3306;
      const sslRaw = typeof item.sslMode === "string" ? item.sslMode : "preferred";
      list.push({
        id,
        name: typeof item.name === "string" && item.name.trim() ? item.name.trim() : `${host}:${port} Debug`,
        host,
        port,
        username: typeof item.username === "string" && item.username.trim() ? item.username.trim() : "root",
        database: typeof item.database === "string" && item.database.trim() ? item.database.trim() : undefined,
        sslMode: validSsl.has(sslRaw as QuickSslMode) ? (sslRaw as QuickSslMode) : "preferred",
        sslCa: typeof item.sslCa === "string" && item.sslCa.trim() ? item.sslCa.trim() : undefined,
        sslCert: typeof item.sslCert === "string" && item.sslCert.trim() ? item.sslCert.trim() : undefined,
        sslKey: typeof item.sslKey === "string" && item.sslKey.trim() ? item.sslKey.trim() : undefined,
        sshHost: typeof item.sshHost === "string" && item.sshHost.trim() ? item.sshHost.trim() : undefined,
        sshPort: typeof item.sshPort === "number" && Number.isInteger(item.sshPort) && item.sshPort > 0 && item.sshPort <= 65535 ? item.sshPort : undefined,
        sshUser: typeof item.sshUser === "string" && item.sshUser.trim() ? item.sshUser.trim() : undefined,
        sshKeyPath: typeof item.sshKeyPath === "string" && item.sshKeyPath.trim() ? item.sshKeyPath.trim() : undefined,
        sshProxyJump: typeof item.sshProxyJump === "string" && item.sshProxyJump.trim() ? item.sshProxyJump.trim() : undefined,
        engineSchema: typeof item.engineSchema === "string" && item.engineSchema.trim() ? item.engineSchema.trim() : "dbx_mysql_debug",
        parkTimeoutSecs: typeof item.parkTimeoutSecs === "number" && item.parkTimeoutSecs >= 30 ? Math.floor(item.parkTimeoutSecs) : 3600,
      });
    }
    return list;
  },

  async saveQuickConnections(profiles: QuickConnectionProfile[]): Promise<void> {
    const clean = profiles.map((p) => ({
      id: p.id,
      name: p.name,
      host: p.host,
      port: p.port,
      username: p.username,
      database: p.database || undefined,
      sslMode: p.sslMode,
      sslCa: p.sslCa || undefined,
      sslCert: p.sslCert || undefined,
      sslKey: p.sslKey || undefined,
      sshHost: p.sshHost || undefined,
      sshPort: p.sshPort || undefined,
      sshUser: p.sshUser || undefined,
      sshKeyPath: p.sshKeyPath || undefined,
      sshProxyJump: p.sshProxyJump || undefined,
      engineSchema: p.engineSchema,
      parkTimeoutSecs: p.parkTimeoutSecs,
    }));
    await writeKey("quickConnections.v1", clean);
  },

  async loadBreakpoints(connectionId: string): Promise<Record<string, BreakpointSpec[]>> {
    if (!connectionId) return {};
    const raw = await readKey<unknown>(`breakpoints.${connectionId}.v1`, {});
    if (!isRecord(raw)) return {};
    const result: Record<string, BreakpointSpec[]> = {};
    for (const [tabKey, list] of Object.entries(raw)) {
      if (!Array.isArray(list)) continue;
      const items: BreakpointSpec[] = [];
      for (const item of list) {
        if (typeof item === "number") {
          items.push({ line: item, enabled: true });
        } else if (isRecord(item) && typeof item.line === "number") {
          items.push({
            line: item.line,
            enabled: item.enabled !== false,
            condition: typeof item.condition === "string" && item.condition.trim() ? item.condition.trim() : undefined,
            hitCount: typeof item.hitCount === "number" && item.hitCount > 0 ? Math.floor(item.hitCount) : undefined,
            logMessage: typeof item.logMessage === "string" && item.logMessage.trim() ? item.logMessage.trim() : undefined,
          });
        }
      }
      if (items.length > 0) result[tabKey] = items;
    }
    return result;
  },

  async saveBreakpoints(connectionId: string, map: Record<string, BreakpointSpec[]>): Promise<void> {
    if (!connectionId) return;
    await writeKey(`breakpoints.${connectionId}.v1`, map);
  },

  async loadWatchesMap(connectionId: string): Promise<Record<string, string[]>> {
    if (!connectionId) return {};
    const raw = await readKey<unknown>(`watchesMap.${connectionId}.v1`, null);
    if (isRecord(raw)) {
      const result: Record<string, string[]> = {};
      for (const [k, list] of Object.entries(raw)) {
        if (!Array.isArray(list)) continue;
        const clean = list.filter((v): v is string => typeof v === "string" && v.trim().length > 0);
        if (clean.length > 0) result[k] = clean;
      }
      return result;
    }
    // Migrate legacy flat watch list if present.
    const legacy = await readKey<unknown>(`watches.${connectionId}.v1`, []);
    if (Array.isArray(legacy)) {
      const clean = legacy.filter((v): v is string => typeof v === "string" && v.trim().length > 0);
      if (clean.length > 0) return { "*": clean };
    }
    return {};
  },

  async saveWatchesMap(connectionId: string, map: Record<string, string[]>): Promise<void> {
    if (!connectionId) return;
    await writeKey(`watchesMap.${connectionId}.v1`, map);
  },

  async loadPinnedDatabases(connectionId: string): Promise<string[]> {
    if (!connectionId) return [];
    const raw = await readKey<unknown>(`pinnedDbs.${connectionId}.v1`, []);
    return Array.isArray(raw) ? raw.filter((v): v is string => typeof v === "string") : [];
  },

  async savePinnedDatabases(connectionId: string, dbs: string[]): Promise<void> {
    if (!connectionId) return;
    await writeKey(`pinnedDbs.${connectionId}.v1`, dbs);
  },

  async loadRecent(connectionId: string): Promise<RecentRoutine[]> {
    if (!connectionId) return [];
    const raw = await readKey<unknown>(`recent.${connectionId}.v1`, []);
    if (!Array.isArray(raw)) return [];
    return raw
      .filter((item): item is RecentRoutine =>
        isRecord(item) && typeof item.database === "string" && typeof item.name === "string"
        && (item.type === "PROCEDURE" || item.type === "FUNCTION" || item.type === "TRIGGER" || item.type === "EVENT"))
      .slice(0, MAX_RECENT);
  },

  async saveRecent(connectionId: string, list: RecentRoutine[]): Promise<void> {
    if (!connectionId) return;
    await writeKey(`recent.${connectionId}.v1`, list.slice(0, MAX_RECENT));
  },

  async loadParamsMap(connectionId: string): Promise<Record<string, RoutineParamsStore>> {
    if (!connectionId) return {};
    const raw = await readKey<unknown>(`params.${connectionId}.v1`, {});
    if (!isRecord(raw)) return {};
    const map: Record<string, RoutineParamsStore> = {};
    for (const [key, entry] of Object.entries(raw)) {
      if (!isRecord(entry)) continue;
      map[key] = {
        last: isRecord(entry.last) ? (entry.last as Arguments) : undefined,
        history: Array.isArray(entry.history) ? (entry.history as ParamHistoryEntry[]).slice(0, MAX_HISTORY) : [],
        presets: Array.isArray(entry.presets) ? (entry.presets as ParamPreset[]) : [],
        preambleSql: typeof entry.preambleSql === "string" ? entry.preambleSql : undefined,
      };
    }
    return map;
  },

  async saveParamsMap(connectionId: string, map: Record<string, RoutineParamsStore>): Promise<void> {
    if (!connectionId) return;
    // Cap total stored routine parameter entries to stay well under DBX storage limits.
    const keys = Object.keys(map);
    const trimmed = keys.length > 80
      ? Object.fromEntries(keys.slice(-80).map((k) => [k, map[k]]))
      : map;
    await writeKey(`params.${connectionId}.v1`, trimmed);
  },

  async loadScripts(connectionId: string): Promise<SavedScriptDraft[]> {
    if (!connectionId) return [];
    const raw = await readKey<unknown>(`scripts.${connectionId}.v1`, []);
    if (!Array.isArray(raw)) return [];
    const list: SavedScriptDraft[] = [];
    for (const item of raw) {
      if (!isRecord(item) || typeof item.id !== "string" || typeof item.source !== "string") continue;
      const bps: BreakpointSpec[] = [];
      if (Array.isArray(item.breakpoints)) {
        for (const bp of item.breakpoints) {
          if (isRecord(bp) && typeof bp.line === "number") {
            bps.push({
              line: bp.line,
              enabled: bp.enabled !== false,
              condition: typeof bp.condition === "string" && bp.condition.trim() ? bp.condition.trim() : undefined,
              hitCount: typeof bp.hitCount === "number" && bp.hitCount > 0 ? Math.floor(bp.hitCount) : undefined,
            });
          }
        }
      }
      list.push({
        id: item.id,
        name: typeof item.name === "string" && item.name.trim() ? item.name.trim() : "Script.sql",
        database: typeof item.database === "string" ? item.database : "",
        source: item.source,
        breakpoints: bps,
      });
    }
    return list.slice(0, 10);
  },

  async saveScripts(connectionId: string, drafts: SavedScriptDraft[]): Promise<void> {
    if (!connectionId) return;
    await writeKey(`scripts.${connectionId}.v1`, drafts.slice(0, 10));
  },
};

export function recordParamRun(existing: RoutineParamsStore | undefined, args: Arguments, preambleSql?: string): RoutineParamsStore {
  const next: RoutineParamsStore = {
    last: { ...args },
    history: [...(existing?.history ?? [])],
    presets: [...(existing?.presets ?? [])],
    preambleSql: preambleSql !== undefined ? preambleSql : existing?.preambleSql,
  };
  const serialized = JSON.stringify(args);
  next.history = [
    { at: Date.now(), args: { ...args } },
    ...next.history.filter((entry) => JSON.stringify(entry.args) !== serialized),
  ].slice(0, MAX_HISTORY);
  return next;
}
