import {
  api, type ActiveConnectionInfo, type BreakpointSpec, type DebugOptions, type EngineStatus,
  type ExplainResponse, type FindReferencesResponse, type NativeConnectionHint, type ObjectKind, type ObjectSource, type PrepareIssue,
  type PreparedRoutine, type QuickConnectRequest, type RoutineType, type ScriptMode,
  type ServerInfo, type ServerObjects, type TablePreviewResponse, type UnitInfo,
} from "./api";
import { Debugging, statementAt, type Arguments } from "./debug.svelte";
import { toSidecarError } from "./errors";
import {
  applyHostTheme, bridge, hostLocale, type HostConnection, type HostTheme, type WorkbenchContext,
} from "./host";
import { headingFor, setLocale, t } from "./i18n.svelte";
import { firstReference, highlight, indexObjects, referenceAt, type Line, type ObjectIndex } from "./sql";
import {
  DEFAULT_DEBUG_OPTIONS, DEFAULT_LAYOUT, recordParamRun, store,
  type LayoutState, type ParamPreset, type QuickConnectionProfile, type QuickSslMode,
  type RecentRoutine, type RoutineParamsStore, type SavedScriptDraft,
} from "./storage";

export interface SourceTab {
  key: string;
  database: string;
  name: string;
  kind: ObjectKind;
  caption: string;
  source: string;
  unit: UnitInfo | null;
  issue: PrepareIssue | null;
  /** Rich breakpoints for this tab (enabled, condition, hitCount). */
  breakpoints: BreakpointSpec[];
  cursor: number;
  column: number;
  ansiQuotes: boolean;
  /** Temporary procedure name assigned to a SCRIPT tab during an active or recent debug session. */
  scriptUnitName?: string;
  /** Persistent draft id for a SCRIPT tab. */
  scriptDraftId?: string;
  /** Execution mode override for a SCRIPT tab ("auto" | "direct" | "procedure"). */
  scriptMode?: ScriptMode;
  /** Resolved script mode reported by `debug/prepareScript`. */
  resolvedScriptMode?: "direct" | "procedure";
}

export interface Notice {
  heading: string;
  detail: string;
  level: "error" | "warning" | "info";
}

export interface PendingNativeBinding {
  nativeId: string;
  nativeName: string;
  database?: string;
  host?: string;
  port?: number;
  username?: string;
  routine?: string;
  routineType?: RoutineType;
  autoDebug?: boolean;
  /** Set when a binding already exists, but the bound debugger connection is not currently connected in DBX. */
  boundId?: string;
  boundName?: string;
  boundInactive?: boolean;
}

export interface QuickConnectPrompt {
  mode: "create" | "reconnect" | "edit";
  profileId?: string;
  name: string;
  host: string;
  port: number;
  username: string;
  database: string;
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
  bindNativeId?: string;
  bindNativeName?: string;
  focusDatabase?: string;
  focusRoutine?: string;
  focusRoutineType?: RoutineType;
  autoDebug?: boolean;
}

/** Formats `<nativeName> Debug` without duplicating an existing Debug suffix. */
export function formatDebugConnectionName(nativeName: string | undefined): string {
  const clean = (nativeName ?? "").trim();
  if (!clean) return "MySQL Debug";
  if (/(?:^|[\s_-])debug$/i.test(clean)) return clean;
  return `${clean} Debug`;
}

/** Extracts a plausible host/port from common DBX connection naming patterns like `192.0.2.10@app_db`, `10.0.0.5:3308@db`, or `localhost@mysql8`. */
function guessHostPortFromName(nativeName: string | undefined): { host: string; port: number } {
  const clean = (nativeName ?? "").trim();
  if (!clean) return { host: "127.0.0.1", port: 3306 };

  const atIndex = clean.indexOf("@");
  const candidate = (atIndex > 0 ? clean.slice(0, atIndex) : clean).trim();

  // Optional :port suffix (e.g. "192.22.10.3:3308" or "localhost:3307")
  const colonIdx = candidate.lastIndexOf(":");
  let hostPart = candidate;
  let port = 3306;
  if (colonIdx > 0 && candidate.indexOf(":") === colonIdx) {
    const portStr = candidate.slice(colonIdx + 1);
    if (/^\d{1,5}$/.test(portStr)) {
      const parsed = Number(portStr);
      if (parsed >= 1 && parsed <= 65535) {
        port = parsed;
        hostPart = candidate.slice(0, colonIdx);
      }
    }
  }

  if (/^localhost$/i.test(hostPart)) return { host: "127.0.0.1", port };
  // IPv4 address or dot-separated hostname (avoid treating arbitrary Chinese/labels as hostnames)
  if (/^\d{1,3}(?:\.\d{1,3}){3}$/.test(hostPart) || /^[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)+$/i.test(hostPart)) {
    return { host: hostPart, port };
  }
  return { host: "127.0.0.1", port };
}

interface Highlighted {
  source: string;
  index: ObjectIndex | null;
  lines: Line[];
}

const PLUGIN_ID = "dbx-mysql-debugger";
const PROVIDER_ID = "dbx-mysql-debugger.connection";
const DATABASE_TYPE = "mysql-debug";
const NATIVE_MYSQL_TYPES = new Set(["mysql", "mariadb", "tidb", "oceanbase-mysql"]);
const TAGS: Record<ObjectKind, string> = { PROCEDURE: "P", FUNCTION: "F", TRIGGER: "T", EVENT: "EV", TABLE: "TB", VIEW: "VW", SCRIPT: "SC" };

function hasAnsiQuotes(sqlMode: string | undefined | null): boolean {
  return !!sqlMode && sqlMode.split(",").some((mode) => mode.trim().toUpperCase() === "ANSI_QUOTES");
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null;
}

function pickString(record: Record<string, unknown> | null | undefined, ...keys: string[]): string | undefined {
  if (!record) return undefined;
  for (const key of keys) {
    const value = record[key];
    if (typeof value === "string" && value.trim().length > 0) return value;
    if (typeof value === "number" && Number.isFinite(value)) return String(value);
  }
  return undefined;
}

function markerSet(fields: {
  pluginId?: string;
  providerId?: string;
  connectionType?: string;
  dbType?: string;
  databaseType?: string;
  dialect?: string;
}): string[] {
  return [
    fields.pluginId,
    fields.providerId,
    fields.connectionType,
    fields.dbType,
    fields.databaseType,
    fields.dialect,
  ]
    .filter((marker): marker is string => typeof marker === "string" && marker.length > 0)
    .map((marker) => marker.toLowerCase());
}

function hasDebuggerMarker(fields: {
  pluginId?: string;
  providerId?: string;
  connectionType?: string;
  dbType?: string;
  databaseType?: string;
  dialect?: string;
}): boolean {
  const markers = markerSet(fields);
  return markers.includes(PLUGIN_ID) || markers.includes(PROVIDER_ID) || markers.includes(DATABASE_TYPE);
}

function hasNativeMySqlMarker(fields: {
  pluginId?: string;
  providerId?: string;
  connectionType?: string;
  dbType?: string;
  databaseType?: string;
  dialect?: string;
}): boolean {
  if (hasDebuggerMarker(fields)) return false;
  return markerSet(fields).some((m) => NATIVE_MYSQL_TYPES.has(m));
}

function belongsToDebugger(connection: HostConnection, activeMap: ReadonlyMap<string, ActiveConnectionInfo>): boolean {
  if (activeMap.has(connection.id)) return true;
  return hasDebuggerMarker(connection);
}

function isPrepared(source: ObjectSource | PreparedRoutine): source is PreparedRoutine {
  return "unit" in source;
}

interface NormalizedContext {
  id: string;
  name: string;
  pluginId?: string;
  providerId?: string;
  connectionType?: string;
  dbType?: string;
  databaseType?: string;
  dialect?: string;
  database?: string;
  host?: string;
  port?: number;
  username?: string;
  routine?: string;
  routineType?: RoutineType;
  autoDebug?: boolean;
}

function pickPort(record: Record<string, unknown> | null | undefined): number | undefined {
  if (!record) return undefined;
  const raw = record.port;
  const parsed = typeof raw === "number" ? raw : typeof raw === "string" ? Number(raw.trim()) : NaN;
  return Number.isInteger(parsed) && parsed >= 1 && parsed <= 65535 ? parsed : undefined;
}

function extractLaunchContext(context: WorkbenchContext): NormalizedContext {
  const raw = isRecord(context) ? (context as Record<string, unknown>) : {};
  const nested = isRecord(context.connection) ? context.connection : undefined;
  const pick = (...keys: string[]) => pickString(raw, ...keys) ?? pickString(nested, ...keys);
  return {
    id: pick("connectionId", "connection_id", "id") ?? "",
    name: pick("name") ?? "",
    pluginId: pick("pluginId", "plugin_id", "ownerPluginId", "owner_plugin_id"),
    providerId: pick("providerId", "provider_id", "pluginConnectionProvider", "plugin_connection_provider"),
    connectionType: pick("connectionType", "connection_type", "pluginConnectionType", "plugin_connection_type"),
    dbType: pick("dbType", "db_type", "type"),
    databaseType: pick("databaseType", "database_type"),
    dialect: pick("dialect"),
    database: pick("database", "defaultDatabase", "default_database"),
    host: pick("host", "hostname", "server"),
    port: pickPort(raw) ?? pickPort(nested),
    username: pick("username", "user", "userName", "user_name"),
    routine: typeof context.routine === "string" ? context.routine : undefined,
    routineType: context.routineType,
    autoDebug: context.autoDebug === true,
  };
}

export class Workbench {
  inHost = $state(false);
  ready = $state(false);
  bootFailure = $state("");
  connections = $state<HostConnection[]>([]);
  connectionId = $state("");
  connectionName = $state("");
  server = $state<ServerInfo | null>(null);
  engine = $state<EngineStatus | null>(null);
  objects = $state<ServerObjects | null>(null);
  expanded = $state<string[]>([]);
  closedGroups = $state<string[]>([]);
  openedGroups = $state<string[]>([]);
  pinnedDatabases = $state<string[]>([]);
  recent = $state<RecentRoutine[]>([]);
  filter = $state("");
  tabs = $state<SourceTab[]>([]);
  activeKey = $state("");
  notice = $state<Notice | null>(null);
  working = $state(0);

  /** Persisted UI layout (resizable panels & bottom results dock). */
  layout = $state<LayoutState>({ ...DEFAULT_LAYOUT });
  /** Persisted debugger execution options. */
  options = $state<DebugOptions>({ ...DEFAULT_DEBUG_OPTIONS });
  /** Persisted breakpoints for ALL routines on the active connection (including closed tabs). */
  savedBreakpoints = $state<Record<string, BreakpointSpec[]>>({});
  /** Persisted parameter history, presets, and preamble SQL per routine key. */
  paramsMap = $state<Record<string, RoutineParamsStore>>({});
  /** Persisted watch expressions grouped by routine tabKey (or "*" for legacy global). */
  watchesByRoutine = $state<Record<string, string[]>>({});
  /** Mapping from DBX native MySQL connection id -> debugger connection id. */
  nativeBindings = $state<Record<string, string>>({});
  /** Set when opened from an unbound native MySQL connection so the user can pair it once. */
  pendingNativeBinding = $state<PendingNativeBinding | null>(null);
  /** Saved non-secret quick-connect profiles managed directly inside the debugger. */
  quickProfiles = $state<QuickConnectionProfile[]>([]);
  /** Quick-connect profile IDs that have a DPAPI-encrypted password saved in the sidecar. */
  savedSecretIds = $state<string[]>([]);
  /** Active quick-connect modal state (auto-opened when no debug connection exists or when reconnecting). */
  quickConnectPrompt = $state<QuickConnectPrompt | null>(null);
  /** Whether host AI integration is available. */
  aiAvailable = $state(false);
  /** Lazily loaded table/view column names by schema (for CodeMirror 6 SQL autocomplete). */
  tableColumnsByDb = $state<Record<string, Record<string, string[]>>>({});
  /** Live table/view data preview modal state (uses READ UNCOMMITTED while paused). */
  tablePreview = $state<TablePreviewResponse | null>(null);
  tablePreviewLoading = $state(false);
  /** SQL EXPLAIN / EXPLAIN ANALYZE dialog state. */
  explainPlan = $state<ExplainResponse | null>(null);
  explainLoading = $state(false);
  /** Call Hierarchy / Find References dialog state. */
  referencesResult = $state<FindReferencesResponse | null>(null);
  referencesLoading = $state(false);

  private generation = 0;
  private index: ObjectIndex | null = null;
  private readonly highlighted = new Map<string, Highlighted>();
  private layoutSaveTimer: ReturnType<typeof setTimeout> | null = null;
  private scriptSaveTimer: ReturnType<typeof setTimeout> | null = null;
  private readonly loadingColumns = new Set<string>();
  private envListenerBound = false;
  private allHostConnections: HostConnection[] = [];
  private nativeHints = new Map<string, NativeConnectionHint>();
  private scriptCounter = 0;

  readonly debug = new Debugging(this);

  static keyOf(kind: ObjectKind, database: string, name: string): string {
    return `${database}\u0000${kind}\u0000${name}`;
  }

  static parseKey(key: string): { database: string; kind: ObjectKind; name: string } | null {
    const parts = key.split("\u0000");
    if (parts.length !== 3) return null;
    return { database: parts[0], kind: parts[1] as ObjectKind, name: parts[2] };
  }

  static tagOf(kind: ObjectKind): string {
    return TAGS[kind];
  }

  private static groupOf(database: string, kind: ObjectKind): string {
    return `${database}\u0000${kind}`;
  }

  async boot(): Promise<void> {
    const host = bridge();
    this.inHost = !!host;
    if (!host) return;

    try {
      await host.ready;
    } catch (error) {
      this.bootFailure = toSidecarError(error).message;
      return;
    }

    // Read locale and theme AFTER `host.ready` resolves so the host's init payload is applied.
    this.applyEnv(host.locale, host.theme);
    this.aiAvailable = !!host.ai?.openConversation && (host.capabilities?.ai !== false);

    if (!this.envListenerBound && typeof window !== "undefined") {
      this.envListenerBound = true;
      window.addEventListener("dbx-plugin-env", (event) => {
        const detail = (event as CustomEvent<{ locale?: string; theme?: HostTheme }>).detail;
        if (detail) this.applyEnv(detail.locale, detail.theme);
      });
    }

    const [layout, options, bindings, quickProfiles] = await Promise.all([
      store.loadLayout(),
      store.loadOptions(),
      store.loadBindings(),
      store.loadQuickConnections(),
    ]);
    this.layout = layout;
    this.options = options;
    this.nativeBindings = bindings;
    this.quickProfiles = quickProfiles;
    this.ready = true;

    await this.loadConnections();
    await this.handleLaunchContext(host.context, true);
    host.onContext((context) => void this.handleLaunchContext(context, false));
    host.onEvent((event) => {
      if (event.type === "env") {
        const envEvent = event as unknown as { locale?: string; theme?: HostTheme };
        this.applyEnv(envEvent.locale, envEvent.theme);
        return;
      }
      this.debug.pushed(event);
    });
  }

  private applyEnv(localeRaw: string | undefined, theme: HostTheme | undefined): void {
    const host = bridge();
    const locale = hostLocale(host, localeRaw);
    setLocale(locale);
    if (typeof document !== "undefined") {
      document.documentElement.lang = locale === "zh" ? "zh-CN" : "en";
    }
    applyHostTheme(theme);
  }

  private async loadConnections(): Promise<void> {
    const host = bridge();
    if (!host) return;
    const [hostRes, sidecarRes] = await Promise.allSettled([
      host.getConnections(),
      api.listConnections(),
    ]);

    const activeMap = new Map<string, ActiveConnectionInfo>();
    const hintMap = new Map<string, NativeConnectionHint>();
    if (sidecarRes.status === "fulfilled" && sidecarRes.value) {
      for (const conn of sidecarRes.value.connections ?? []) {
        if (conn?.id) activeMap.set(conn.id, conn);
      }
      for (const hint of sidecarRes.value.nativeHints ?? []) {
        if (hint?.id) hintMap.set(hint.id, hint);
      }
      this.savedSecretIds = sidecarRes.value.savedSecretIds ?? [];
    }
    this.nativeHints = hintMap;

    const all: HostConnection[] = [];
    if (hostRes.status === "fulfilled") {
      const raw = hostRes.value;
      for (const item of Array.isArray(raw) ? raw : []) {
        if (!isRecord(item) || item.id == null) continue;
        const id = String(item.id);
        all.push({
          id,
          name: pickString(item, "name") ?? "",
          pluginId: pickString(item, "pluginId", "plugin_id", "ownerPluginId", "owner_plugin_id"),
          providerId: pickString(item, "providerId", "provider_id", "pluginConnectionProvider", "plugin_connection_provider"),
          connectionType: pickString(item, "connectionType", "connection_type", "pluginConnectionType", "plugin_connection_type"),
          dbType: pickString(item, "dbType", "db_type", "type"),
          databaseType: pickString(item, "databaseType", "database_type"),
          dialect: pickString(item, "dialect"),
          connected: item.connected === true || item.isConnected === true || item.is_connected === true,
          isConnected: item.isConnected === true || item.connected === true || item.is_connected === true,
          active: activeMap.has(id),
          database: pickString(item, "database", "defaultDatabase", "default_database"),
          host: pickString(item, "host", "hostname", "server"),
          port: pickPort(item),
          username: pickString(item, "username", "user", "userName", "user_name"),
          readOnly: item.readOnly === true || item.read_only === true,
        });
      }
    }
    this.allHostConnections = all;

    const debugMap = new Map<string, HostConnection>();
    for (const conn of all) {
      if (!belongsToDebugger(conn, activeMap)) continue;
      const activeInfo = activeMap.get(conn.id);
      debugMap.set(conn.id, {
        ...conn,
        name: conn.name || activeInfo?.name || "",
        database: conn.database ?? activeInfo?.database ?? undefined,
        active: !!activeInfo,
      });
    }
    for (const [id, activeInfo] of activeMap) {
      if (debugMap.has(id)) continue;
      debugMap.set(id, {
        id,
        name: activeInfo.name || id,
        pluginId: PLUGIN_ID,
        providerId: PROVIDER_ID,
        connectionType: DATABASE_TYPE,
        dbType: DATABASE_TYPE,
        connected: true,
        isConnected: true,
        active: true,
        quick: activeInfo.quick === true || id.startsWith("quick:"),
        database: activeInfo.database ?? undefined,
      });
    }
    for (const profile of this.quickProfiles) {
      const existing = debugMap.get(profile.id);
      if (existing) {
        debugMap.set(profile.id, {
          ...existing,
          name: profile.name || existing.name,
          quick: true,
          database: profile.database ?? existing.database,
        });
      } else {
        debugMap.set(profile.id, {
          id: profile.id,
          name: profile.name,
          pluginId: PLUGIN_ID,
          providerId: PROVIDER_ID,
          connectionType: DATABASE_TYPE,
          dbType: DATABASE_TYPE,
          connected: false,
          isConnected: false,
          active: false,
          quick: true,
          database: profile.database,
        });
      }
    }

    this.connections = Array.from(debugMap.values()).sort((a, b) => {
      const activeDiff = Number(!!b.active) - Number(!!a.active);
      if (activeDiff !== 0) return activeDiff;
      return (a.name || a.id).localeCompare(b.name || b.id);
    });
  }

  private async handleLaunchContext(context: WorkbenchContext, isInitial: boolean): Promise<void> {
    if (!isInitial) await this.loadConnections();
    const ctx = extractLaunchContext(context);
    const debugConn = ctx.id ? this.connections.find((c) => c.id === ctx.id) : undefined;
    const hostConn = ctx.id ? this.allHostConnections.find((c) => c.id === ctx.id) : undefined;
    const hint = ctx.id ? this.nativeHints.get(ctx.id) : undefined;

    const isDebugger = !!debugConn || hasDebuggerMarker(ctx);
    const isNative = !!ctx.id && !isDebugger && (
      hasNativeMySqlMarker(ctx)
      || (hostConn ? hasNativeMySqlMarker(hostConn) : false)
      || !!hint
      || !!this.nativeBindings[ctx.id]
      || (!!hostConn && !hasDebuggerMarker(hostConn))
    );

    // Opened from a native DBX MySQL connection (Path A binding / future Path B routine launch).
    if (isNative) {
      const nativeName = ctx.name || hostConn?.name || hint?.name || ctx.id;
      const targetDb = ctx.database || hostConn?.database || hint?.database || undefined;
      const targetHost = ctx.host || hostConn?.host || hint?.host || undefined;
      const targetPort = ctx.port ?? hostConn?.port ?? hint?.port ?? undefined;
      const targetUser = ctx.username || hostConn?.username || hint?.username || undefined;
      const boundId = this.nativeBindings[ctx.id];
      const boundConn = boundId && boundId !== ctx.id
        ? this.connections.find((c) => c.id === boundId)
        : undefined;

      if (boundConn?.active) {
        this.pendingNativeBinding = null;
        await this.useConnection(boundConn.id, boundConn.name, targetDb, ctx.routine, ctx.routineType, ctx.autoDebug);
        return;
      }

      if (boundConn && !boundConn.active) {
        this.notice = null;
        if (boundConn.quick && this.hasSavedSecret(boundConn.id)) {
          const ok = await this.autoReconnectQuickProfile(boundConn.id, {
            bindNativeId: ctx.id,
            bindNativeName: nativeName,
            focusDatabase: targetDb,
            focusRoutine: ctx.routine,
            focusRoutineType: ctx.routineType,
            autoDebug: ctx.autoDebug,
          });
          if (ok) return;
        }
        this.pendingNativeBinding = {
          nativeId: ctx.id,
          nativeName,
          database: targetDb,
          host: targetHost,
          port: targetPort,
          username: targetUser,
          routine: ctx.routine,
          routineType: ctx.routineType,
          autoDebug: ctx.autoDebug,
          boundId: boundConn.id,
          boundName: boundConn.name || boundConn.id,
          boundInactive: true,
        };
        if (boundConn.quick) {
          this.openEditQuickConnect(boundConn.id, "reconnect", {
            bindNativeId: ctx.id,
            bindNativeName: nativeName,
            focusDatabase: targetDb,
            focusRoutine: ctx.routine,
            focusRoutineType: ctx.routineType,
            autoDebug: ctx.autoDebug,
          });
        }
        return;
      }

      // Not explicitly bound yet: look ONLY for an unbound debugger connection / saved profile
      // that specifically matches this native connection by name. Never hijack another server's
      // active debugger connection (e.g., opening mysql5 must not fall back to mysql8 Debug).
      const boundTargets = new Set(
        Object.entries(this.nativeBindings)
          .filter(([nid]) => nid !== ctx.id)
          .map(([, did]) => did),
      );
      const expectedName = formatDebugConnectionName(nativeName).toLowerCase();
      const nativeNameLower = nativeName.trim().toLowerCase();
      const nameMatches = (candidateName: string | undefined): boolean => {
        const lower = (candidateName ?? "").trim().toLowerCase();
        return lower.length > 0 && (lower === expectedName || lower === nativeNameLower);
      };

      const matchingConn = this.connections.find(
        (c) => !boundTargets.has(c.id) && nameMatches(c.name),
      );

      if (matchingConn?.active) {
        this.nativeBindings = { ...this.nativeBindings, [ctx.id]: matchingConn.id };
        await store.saveBindings(this.nativeBindings);
        this.pendingNativeBinding = null;
        await this.useConnection(matchingConn.id, matchingConn.name, targetDb, ctx.routine, ctx.routineType, ctx.autoDebug);
        return;
      }

      this.notice = null;
      this.pendingNativeBinding = {
        nativeId: ctx.id,
        nativeName,
        database: targetDb,
        host: targetHost,
        port: targetPort,
        username: targetUser,
        routine: ctx.routine,
        routineType: ctx.routineType,
        autoDebug: ctx.autoDebug,
        ...(matchingConn && !matchingConn.active
          ? { boundId: matchingConn.id, boundName: matchingConn.name || matchingConn.id, boundInactive: true }
          : {}),
      };

      const matchingProfile = (matchingConn?.quick
        ? this.quickProfiles.find((p) => p.id === matchingConn.id)
        : undefined)
        ?? this.quickProfiles.find((p) => !boundTargets.has(p.id) && nameMatches(p.name));

      if (matchingProfile) {
        if (this.hasSavedSecret(matchingProfile.id)) {
          const ok = await this.autoReconnectQuickProfile(matchingProfile.id, {
            bindNativeId: ctx.id,
            bindNativeName: nativeName,
            focusDatabase: targetDb,
            focusRoutine: ctx.routine,
            focusRoutineType: ctx.routineType,
            autoDebug: ctx.autoDebug,
          });
          if (ok) return;
        }
        this.openEditQuickConnect(matchingProfile.id, "reconnect", {
          bindNativeId: ctx.id,
          bindNativeName: nativeName,
          focusDatabase: targetDb,
          focusRoutine: ctx.routine,
          focusRoutineType: ctx.routineType,
          autoDebug: ctx.autoDebug,
        });
      } else if (!matchingConn) {
        this.openNewQuickConnect({
          nativeId: ctx.id,
          nativeName,
          database: targetDb,
          host: targetHost,
          port: targetPort,
          username: targetUser,
          routine: ctx.routine,
          routineType: ctx.routineType,
          autoDebug: ctx.autoDebug,
        });
      }
      void this.updateTitle();
      return;
    }

    this.pendingNativeBinding = null;
    if (ctx.id) {
      if (ctx.id !== this.connectionId) {
        await this.useConnection(ctx.id, ctx.name, ctx.database, ctx.routine, ctx.routineType, ctx.autoDebug);
      } else {
        if (ctx.name && ctx.name !== this.connectionName) {
          this.connectionName = ctx.name;
          void this.updateTitle();
        }
        await this.focusLaunchTarget(ctx.database, ctx.routine, ctx.routineType, ctx.autoDebug);
      }
      return;
    }

    if (isInitial) {
      const firstActive = this.connections.find((c) => c.active);
      if (firstActive) {
        await this.useConnection(firstActive.id, firstActive.name, ctx.database, ctx.routine, ctx.routineType, ctx.autoDebug);
      } else if (this.connections[0]) {
        const first = this.connections[0];
        if (first.quick) {
          if (this.hasSavedSecret(first.id)) {
            const ok = await this.autoReconnectQuickProfile(first.id, {
              focusDatabase: ctx.database,
              focusRoutine: ctx.routine,
              focusRoutineType: ctx.routineType,
              autoDebug: ctx.autoDebug,
            });
            if (ok) return;
          }
          this.openEditQuickConnect(first.id, "reconnect", {
            focusDatabase: ctx.database,
            focusRoutine: ctx.routine,
            focusRoutineType: ctx.routineType,
            autoDebug: ctx.autoDebug,
          });
        } else {
          this.connectionId = first.id;
          this.connectionName = first.name;
          this.note(
            t("connection.notConnectedTitle"),
            t("connection.notConnectedDetail", { name: this.connectionName || t("connection.unnamed") }),
            "warning",
          );
        }
      } else {
        this.openNewQuickConnect();
      }
    }
  }

  openNewQuickConnect(hint?: {
    nativeId?: string;
    nativeName?: string;
    database?: string;
    host?: string;
    port?: number;
    username?: string;
    routine?: string;
    routineType?: RoutineType;
    autoDebug?: boolean;
  }): void {
    const guessed = guessHostPortFromName(hint?.nativeName);
    const lastUser = this.quickProfiles[0]?.username || "root";
    this.quickConnectPrompt = {
      mode: "create",
      name: formatDebugConnectionName(hint?.nativeName),
      host: hint?.host || guessed.host,
      port: hint?.port ?? guessed.port,
      username: hint?.username || lastUser,
      database: hint?.database ?? "",
      sslMode: "preferred",
      engineSchema: "dbx_mysql_debug",
      parkTimeoutSecs: 3600,
      bindNativeId: hint?.nativeId,
      bindNativeName: hint?.nativeName,
      focusDatabase: hint?.database,
      focusRoutine: hint?.routine,
      focusRoutineType: hint?.routineType,
      autoDebug: hint?.autoDebug,
    };
  }

  openEditQuickConnect(
    profileId: string,
    mode: "reconnect" | "edit" = "edit",
    launch?: {
      bindNativeId?: string;
      bindNativeName?: string;
      focusDatabase?: string;
      focusRoutine?: string;
      focusRoutineType?: RoutineType;
      autoDebug?: boolean;
    },
  ): void {
    const profile = this.quickProfiles.find((p) => p.id === profileId);
    if (!profile) {
      this.openNewQuickConnect();
      return;
    }
    this.quickConnectPrompt = {
      mode,
      profileId: profile.id,
      name: profile.name,
      host: profile.host,
      port: profile.port,
      username: profile.username,
      database: profile.database ?? "",
      sslMode: profile.sslMode,
      sslCa: profile.sslCa,
      sslCert: profile.sslCert,
      sslKey: profile.sslKey,
      sshHost: profile.sshHost,
      sshPort: profile.sshPort,
      sshUser: profile.sshUser,
      sshKeyPath: profile.sshKeyPath,
      sshProxyJump: profile.sshProxyJump,
      engineSchema: profile.engineSchema,
      parkTimeoutSecs: profile.parkTimeoutSecs,
      bindNativeId: launch?.bindNativeId,
      bindNativeName: launch?.bindNativeName,
      focusDatabase: launch?.focusDatabase ?? profile.database,
      focusRoutine: launch?.focusRoutine,
      focusRoutineType: launch?.focusRoutineType,
      autoDebug: launch?.autoDebug,
    };
  }

  closeQuickConnect(): void {
    this.quickConnectPrompt = null;
  }

  async submitQuickConnect(request: QuickConnectRequest, bindNativeId?: string): Promise<void> {
    const launch = this.quickConnectPrompt;
    const result = await api.quickConnect(request);
    const profile: QuickConnectionProfile = {
      id: result.id,
      name: result.name,
      host: result.host,
      port: result.port,
      username: result.username,
      database: result.database ?? undefined,
      sslMode: (request.sslMode as QuickSslMode) || "preferred",
      sslCa: request.sslCa?.trim() || undefined,
      sslCert: request.sslCert?.trim() || undefined,
      sslKey: request.sslKey?.trim() || undefined,
      sshHost: request.sshHost?.trim() || undefined,
      sshPort: request.sshPort,
      sshUser: request.sshUser?.trim() || undefined,
      sshKeyPath: request.sshKeyPath?.trim() || undefined,
      sshProxyJump: request.sshProxyJump?.trim() || undefined,
      engineSchema: request.engineSchema || "dbx_mysql_debug",
      parkTimeoutSecs: request.parkTimeoutSecs ?? 3600,
    };
    const nextProfiles = [profile, ...this.quickProfiles.filter((p) => p.id !== profile.id)];
    this.quickProfiles = nextProfiles;
    await store.saveQuickConnections(nextProfiles);

    if (bindNativeId) {
      this.nativeBindings = { ...this.nativeBindings, [bindNativeId]: result.id };
      await store.saveBindings(this.nativeBindings);
      if (this.pendingNativeBinding?.nativeId === bindNativeId) {
        this.pendingNativeBinding = null;
      }
    }

    this.quickConnectPrompt = null;
    this.notice = null;
    await this.loadConnections();
    // Force reload even if reconnecting the currently selected quick connection id.
    if (this.connectionId === result.id) {
      this.connectionId = "";
      this.server = null;
    }
    await this.useConnection(
      result.id,
      result.name,
      launch?.focusDatabase ?? result.database ?? undefined,
      launch?.focusRoutine,
      launch?.focusRoutineType,
      launch?.autoDebug,
    );
  }

  hasSavedSecret(profileId: string | undefined): boolean {
    return !!profileId && this.savedSecretIds.includes(profileId);
  }

  /** Silently reconnects a saved quick-connect profile using its DPAPI-encrypted password in the sidecar. */
  async autoReconnectQuickProfile(
    profileId: string,
    launch?: {
      bindNativeId?: string;
      bindNativeName?: string;
      focusDatabase?: string;
      focusRoutine?: string;
      focusRoutineType?: RoutineType;
      autoDebug?: boolean;
    },
  ): Promise<boolean> {
    const profile = this.quickProfiles.find((p) => p.id === profileId);
    if (!profile || !this.hasSavedSecret(profileId)) return false;
    this.working += 1;
    try {
      const result = await api.quickConnect({
        id: profile.id,
        name: profile.name,
        host: profile.host,
        port: profile.port,
        username: profile.username,
        password: "",
        database: profile.database,
        sslMode: profile.sslMode,
        sslCa: profile.sslCa,
        sslCert: profile.sslCert,
        sslKey: profile.sslKey,
        sshHost: profile.sshHost,
        sshPort: profile.sshPort,
        sshUser: profile.sshUser,
        sshKeyPath: profile.sshKeyPath,
        sshProxyJump: profile.sshProxyJump,
        engineSchema: profile.engineSchema,
        parkTimeoutSecs: profile.parkTimeoutSecs,
        useSavedPassword: true,
        savePassword: true,
      });
      if (launch?.bindNativeId) {
        this.nativeBindings = { ...this.nativeBindings, [launch.bindNativeId]: result.id };
        await store.saveBindings(this.nativeBindings);
        if (this.pendingNativeBinding?.nativeId === launch.bindNativeId) {
          this.pendingNativeBinding = null;
        }
      }
      this.notice = null;
      await this.loadConnections();
      if (this.connectionId === result.id) {
        this.connectionId = "";
        this.server = null;
      }
      await this.useConnection(
        result.id,
        result.name,
        launch?.focusDatabase ?? result.database ?? undefined,
        launch?.focusRoutine,
        launch?.focusRoutineType,
        launch?.autoDebug,
      );
      return true;
    } catch {
      return false;
    } finally {
      this.working -= 1;
    }
  }

  async deleteQuickConnection(profileId: string): Promise<void> {
    try {
      await api.quickDisconnect(profileId, true);
    } catch {
      // Ignore if sidecar already dropped it.
    }
    this.quickProfiles = this.quickProfiles.filter((p) => p.id !== profileId);
    await store.saveQuickConnections(this.quickProfiles);

    const remainingBindings: Record<string, string> = {};
    let bindingChanged = false;
    for (const [nativeId, debugId] of Object.entries(this.nativeBindings)) {
      if (debugId === profileId) {
        bindingChanged = true;
      } else {
        remainingBindings[nativeId] = debugId;
      }
    }
    if (bindingChanged) {
      this.nativeBindings = remainingBindings;
      await store.saveBindings(remainingBindings);
    }

    this.quickConnectPrompt = null;
    await this.loadConnections();

    if (this.connectionId === profileId) {
      this.debug.leave();
      this.connectionId = "";
      this.connectionName = "";
      this.server = null;
      this.engine = null;
      this.objects = null;
      this.tabs = [];
      this.activeKey = "";
      const nextActive = this.connections.find((c) => c.active);
      if (nextActive) {
        await this.useConnection(nextActive.id, nextActive.name);
      }
    }
  }

  async bindNativeConnection(debugConnectionId: string): Promise<void> {
    const pending = this.pendingNativeBinding;
    if (!pending || !debugConnectionId || debugConnectionId === pending.nativeId) return;
    await this.loadConnections();
    const target = this.connections.find((c) => c.id === debugConnectionId);
    if (!target) return;

    this.nativeBindings = { ...this.nativeBindings, [pending.nativeId]: debugConnectionId };
    await store.saveBindings(this.nativeBindings);

    if (target.active) {
      this.pendingNativeBinding = null;
      await this.useConnection(debugConnectionId, target.name, pending.database, pending.routine, pending.routineType, pending.autoDebug);
    } else {
      this.notice = null;
      this.pendingNativeBinding = {
        ...pending,
        boundId: target.id,
        boundName: target.name || target.id,
        boundInactive: true,
      };
    }
  }

  dismissNativeBinding(): void {
    this.pendingNativeBinding = null;
  }

  async reloadConnections(): Promise<void> {
    this.working += 1;
    try {
      await this.loadConnections();
      const pending = this.pendingNativeBinding;
      if (pending?.boundId) {
        const boundConn = this.connections.find((c) => c.id === pending.boundId);
        if (boundConn?.active) {
          this.pendingNativeBinding = null;
          await this.useConnection(
            boundConn.id,
            boundConn.name,
            pending.database,
            pending.routine,
            pending.routineType,
            pending.autoDebug,
          );
          return;
        }
      }
      if (this.connectionId) {
        const current = this.connections.find((c) => c.id === this.connectionId);
        if (current && !current.active) {
          this.note(
            t("connection.notConnectedTitle"),
            t("connection.notConnectedDetail", { name: current.name || t("connection.unnamed") }),
            "warning",
          );
          return;
        }
        await this.refresh();
        return;
      }
      if (!pending) {
        const firstActive = this.connections.find((c) => c.active);
        if (firstActive) {
          await this.useConnection(firstActive.id, firstActive.name);
        }
      }
    } finally {
      this.working -= 1;
    }
  }

  async useConnection(
    id: string,
    name = "",
    focusDatabase?: string,
    focusRoutine?: string,
    focusRoutineType?: RoutineType,
    autoDebug?: boolean,
  ): Promise<void> {
    if (id === this.connectionId && this.server) {
      await this.focusLaunchTarget(focusDatabase, focusRoutine, focusRoutineType, autoDebug);
      return;
    }
    const existingConn = this.connections.find((c) => c.id === id);
    if (existingConn && existingConn.quick && !existingConn.active) {
      if (this.hasSavedSecret(id)) {
        const ok = await this.autoReconnectQuickProfile(id, {
          focusDatabase,
          focusRoutine,
          focusRoutineType,
          autoDebug,
        });
        if (ok) return;
      }
      this.openEditQuickConnect(id, "reconnect", {
        focusDatabase,
        focusRoutine,
        focusRoutineType,
        autoDebug,
      });
      return;
    }
    if (id && !this.connections.some((connection) => connection.id === id)) {
      const hostConn = this.allHostConnections.find((c) => c.id === id);
      const hint = this.nativeHints.get(id);
      if (hint || (hostConn && !hasDebuggerMarker(hostConn))) {
        this.note(
          t("connection.notConnectedTitle"),
          t("connection.nativeCannotDirect", { name: name || hostConn?.name || hint?.name || id }),
          "warning",
        );
        return;
      }
      this.connections = [...this.connections, { id, name }];
    }
    this.connectionId = id;
    this.connectionName = name || this.connections.find((connection) => connection.id === id)?.name || "";
    this.generation += 1;
    const generation = this.generation;
    this.debug.leave();
    this.server = null;
    this.engine = null;
    this.objects = null;
    this.index = null;
    this.highlighted.clear();
    this.expanded = [];
    this.closedGroups = [];
    this.openedGroups = [];
    this.tabs = [];
    this.activeKey = "";
    this.notice = null;
    this.tableColumnsByDb = {};
    this.loadingColumns.clear();

    if (id) {
      const [savedBps, paramsMap, watchesMap, pinned, recent, savedScripts] = await Promise.all([
        store.loadBreakpoints(id),
        store.loadParamsMap(id),
        store.loadWatchesMap(id),
        store.loadPinnedDatabases(id),
        store.loadRecent(id),
        store.loadScripts(id),
      ]);
      if (generation !== this.generation) return;
      this.savedBreakpoints = savedBps;
      this.paramsMap = paramsMap;
      this.watchesByRoutine = watchesMap;
      this.pinnedDatabases = pinned;
      this.recent = recent;
      if (savedScripts.length > 0) {
        this.tabs = savedScripts.map((draft) => {
          this.scriptCounter += 1;
          return {
            key: `SCRIPT\u0000${draft.id}\u0000${draft.name}`,
            database: draft.database,
            name: draft.name,
            kind: "SCRIPT" as const,
            caption: "",
            source: draft.source,
            unit: null,
            issue: null,
            breakpoints: draft.breakpoints.map((bp) => ({ ...bp })),
            cursor: 1,
            column: -1,
            ansiQuotes: false,
            scriptDraftId: draft.id,
          };
        });
        this.activeKey = this.tabs[0].key;
      }
    } else {
      this.savedBreakpoints = {};
      this.paramsMap = {};
      this.watchesByRoutine = {};
      this.pinnedDatabases = [];
      this.recent = [];
    }

    await this.refresh();
    if (generation !== this.generation) return;
    await this.focusLaunchTarget(focusDatabase, focusRoutine, focusRoutineType, autoDebug);
    void this.updateTitle();
  }

  private async focusLaunchTarget(
    database?: string,
    routine?: string,
    routineType?: RoutineType,
    autoDebug?: boolean,
  ): Promise<void> {
    if (database && this.objects?.databases.includes(database) && !this.expanded.includes(database)) {
      this.expanded = [...this.expanded, database];
    }
    if (database && routine) {
      const kind: RoutineType = routineType === "FUNCTION" || routineType === "TRIGGER" || routineType === "EVENT"
        ? routineType
        : "PROCEDURE";
      await this.open(kind, database, routine, "");
      if (autoDebug) {
        const tab = this.tabFor({ type: kind, database, name: routine });
        if (tab?.unit && !this.debug.live) this.debug.requestStart(tab, "continue");
      }
    }
  }

  async refresh(): Promise<void> {
    const id = this.connectionId;
    if (!id) return;
    const generation = this.generation;
    this.working += 1;
    try {
      const [server, engine, objects] = await Promise.all([
        api.serverInfo(id), api.engineStatus(id), api.listObjects(id),
      ]);
      if (generation !== this.generation) return;
      this.server = server;
      this.engine = engine;
      this.objects = objects;
      this.index = indexObjects(objects);
      this.notice = null;
      this.connections = this.connections.map((c) => (c.id === id ? { ...c, active: true } : c));
      void this.debug.pickUp();
    } catch (error) {
      if (generation === this.generation) {
        const err = toSidecarError(error);
        if (err.kind === "CONNECTION_INACTIVE") {
          this.connections = this.connections.map((c) => (c.id === id ? { ...c, active: false } : c));
          this.note(
            t("connection.notConnectedTitle"),
            t("connection.notConnectedDetail", { name: this.connectionName || t("connection.unnamed") }),
            "warning",
          );
        } else {
          this.fail(error);
        }
      }
    } finally {
      this.working -= 1;
    }
  }

  async deployEngine(): Promise<void> {
    const id = this.connectionId;
    if (!id) return;
    const generation = this.generation;
    this.working += 1;
    try {
      const engine = await api.deployEngine(id);
      if (generation === this.generation) this.engine = engine;
    } catch (error) {
      if (generation === this.generation) this.fail(error);
    } finally {
      this.working -= 1;
    }
  }

  async uninstallEngine(): Promise<void> {
    const id = this.connectionId;
    if (!id || this.debug.live) return;
    const generation = this.generation;
    this.working += 1;
    try {
      const engine = await api.uninstallEngine(id);
      if (generation === this.generation) {
        this.engine = engine;
        this.note(t("engine.uninstalledTitle"), t("engine.uninstalledDetail", { schema: engine.schema }), "info");
      }
    } catch (error) {
      if (generation === this.generation) this.fail(error);
    } finally {
      this.working -= 1;
    }
  }

  async previewTable(database: string, name: string, limit = 100): Promise<void> {
    const id = this.connectionId;
    if (!id) return;
    this.tablePreviewLoading = true;
    try {
      this.tablePreview = await api.previewTable(id, database, name, limit);
    } catch (error) {
      this.fail(error);
    } finally {
      this.tablePreviewLoading = false;
    }
  }

  closeTablePreview(): void {
    this.tablePreview = null;
  }

  /** Dynamic DBX tab title reflecting live debug state (paused / running / error). */
  async updateTitle(): Promise<void> {
    const base = this.connectionName
      || (this.pendingNativeBinding ? formatDebugConnectionName(this.pendingNativeBinding.nativeName) : "")
      || t("app.title");
    const snap = this.debug.snapshot;
    let title = base;
    if (snap && snap.status !== "ended") {
      const top = snap.pause?.stack[0];
      const entry = this.debug.entry;
      if (snap.status === "paused" && top) {
        const icon = top.isError ? "⚠" : "⏸";
        title = `${icon} ${top.name}:${top.line ?? "?"} · ${base}`;
      } else if (entry) {
        title = `▶ ${entry.name} · ${base}`;
      }
    }
    try {
      await bridge()?.setTitle(title);
    } catch {
      // Missing title permission is harmless.
    }
  }

  // ------------------------------------------------------------ persistence helpers

  updateLayout(patch: Partial<LayoutState>): void {
    this.layout = { ...this.layout, ...patch };
    if (this.layoutSaveTimer) clearTimeout(this.layoutSaveTimer);
    this.layoutSaveTimer = setTimeout(() => {
      void store.saveLayout({ ...this.layout });
    }, 150);
  }

  updateOptions(patch: Partial<DebugOptions>): void {
    this.options = { ...this.options, ...patch };
    void store.saveOptions({ ...this.options });
    if (patch.pauseOnCaughtError !== undefined && this.debug.live) {
      void this.debug.setPauseOnCaughtError(patch.pauseOnCaughtError);
    }
    if (patch.pauseOnExit !== undefined && !this.debug.live && this.active && (this.active.kind === "PROCEDURE" || this.active.kind === "TRIGGER" || this.active.kind === "EVENT")) {
      void this.open(this.active.kind, this.active.database, this.active.name, this.active.caption, true);
    }
  }

  persistBreakpointsFor(tabKey: string, list: BreakpointSpec[]): void {
    const next = { ...this.savedBreakpoints };
    if (list.length === 0) delete next[tabKey];
    else next[tabKey] = list.map((bp) => ({ ...bp }));
    this.savedBreakpoints = next;
    void store.saveBreakpoints(this.connectionId, next);
  }

  clearAllPersistedBreakpoints(): void {
    this.savedBreakpoints = {};
    void store.saveBreakpoints(this.connectionId, {});
  }

  getRoutineParams(tabKey: string): RoutineParamsStore | undefined {
    return this.paramsMap[tabKey];
  }

  recordRunParams(tabKey: string, args: Arguments, preambleSql?: string): void {
    const updated = recordParamRun(this.paramsMap[tabKey], args, preambleSql);
    this.paramsMap = { ...this.paramsMap, [tabKey]: updated };
    void store.saveParamsMap(this.connectionId, this.paramsMap);
  }

  saveParamPreset(tabKey: string, name: string, args: Arguments): void {
    const trimmed = name.trim();
    if (!trimmed) return;
    const existing = this.paramsMap[tabKey] ?? { history: [], presets: [] };
    const preset: ParamPreset = {
      id: `${Date.now()}-${Math.random().toString(36).slice(2, 6)}`,
      name: trimmed,
      args: { ...args },
    };
    const next: RoutineParamsStore = {
      ...existing,
      presets: [...existing.presets.filter((p) => p.name !== trimmed), preset],
    };
    this.paramsMap = { ...this.paramsMap, [tabKey]: next };
    void store.saveParamsMap(this.connectionId, this.paramsMap);
  }

  deleteParamPreset(tabKey: string, presetId: string): void {
    const existing = this.paramsMap[tabKey];
    if (!existing) return;
    const next: RoutineParamsStore = {
      ...existing,
      presets: existing.presets.filter((p) => p.id !== presetId),
    };
    this.paramsMap = { ...this.paramsMap, [tabKey]: next };
    void store.saveParamsMap(this.connectionId, this.paramsMap);
  }

  recordRecent(database: string, name: string, type: RoutineType): void {
    const filtered = this.recent.filter(
      (r) => !(r.database === database && r.name === name && r.type === type),
    );
    this.recent = [{ database, name, type, at: Date.now() }, ...filtered].slice(0, 10);
    void store.saveRecent(this.connectionId, this.recent);
  }

  togglePinDatabase(database: string): void {
    this.pinnedDatabases = this.pinnedDatabases.includes(database)
      ? this.pinnedDatabases.filter((db) => db !== database)
      : [database, ...this.pinnedDatabases];
    void store.savePinnedDatabases(this.connectionId, this.pinnedDatabases);
  }

  /** Routine key whose watches are shown in "Current" scope: active paused frame, or active tab. */
  get activeWatchKey(): string {
    const frame = this.debug.activeFrame;
    if (frame) return Workbench.keyOf(frame.type, frame.database, frame.name);
    return this.active?.key ?? "";
  }

  /** Watches belonging to the currently viewed / paused routine. */
  get activeWatches(): string[] {
    const key = this.activeWatchKey;
    return key ? (this.watchesByRoutine[key] ?? []) : [];
  }

  addWatch(expression: string, targetKey?: string): void {
    const expr = expression.trim();
    if (!expr) return;
    const key = targetKey ?? (this.activeWatchKey || "*");
    const current = this.watchesByRoutine[key] ?? [];
    if (!current.includes(expr)) {
      this.watchesByRoutine = { ...this.watchesByRoutine, [key]: [...current, expr] };
      void store.saveWatchesMap(this.connectionId, this.watchesByRoutine);
    }
    if (this.debug.paused) void this.debug.evaluateWatch(expr);
  }

  updateWatch(oldExpression: string, newExpression: string, targetKey?: string): void {
    const nextExpr = newExpression.trim();
    if (!nextExpr || nextExpr === oldExpression) return;
    const key = targetKey ?? (this.activeWatchKey || "*");
    const current = this.watchesByRoutine[key];
    if (!current) return;
    const replaced: string[] = [];
    for (const item of current) {
      const candidate = item === oldExpression ? nextExpr : item;
      if (!replaced.includes(candidate)) replaced.push(candidate);
    }
    this.watchesByRoutine = { ...this.watchesByRoutine, [key]: replaced };
    void store.saveWatchesMap(this.connectionId, this.watchesByRoutine);
    if (this.debug.paused) void this.debug.evaluateWatch(nextExpr);
  }

  removeWatch(expression: string, targetKey?: string): void {
    const key = targetKey ?? (this.activeWatchKey || "*");
    const current = this.watchesByRoutine[key];
    if (!current) return;
    const filtered = current.filter((w) => w !== expression);
    const next = { ...this.watchesByRoutine };
    if (filtered.length === 0) delete next[key];
    else next[key] = filtered;
    this.watchesByRoutine = next;
    void store.saveWatchesMap(this.connectionId, next);
  }

  clearWatches(targetKey?: string): void {
    if (targetKey) {
      const next = { ...this.watchesByRoutine };
      delete next[targetKey];
      this.watchesByRoutine = next;
      void store.saveWatchesMap(this.connectionId, next);
    } else {
      this.watchesByRoutine = {};
      void store.saveWatchesMap(this.connectionId, {});
    }
  }

  // ------------------------------------------------------------ tree & tabs

  toggle(database: string): void {
    this.expanded = this.expanded.includes(database)
      ? this.expanded.filter((name) => name !== database)
      : [...this.expanded, database];
  }

  toggleGroup(database: string, kind: ObjectKind): void {
    const group = Workbench.groupOf(database, kind);
    if (Workbench.closedToBeginWith(kind)) {
      this.openedGroups = this.openedGroups.includes(group)
        ? this.openedGroups.filter((known) => known !== group)
        : [...this.openedGroups, group];
    } else {
      this.closedGroups = this.closedGroups.includes(group)
        ? this.closedGroups.filter((known) => known !== group)
        : [...this.closedGroups, group];
    }
  }

  groupOpen(database: string, kind: ObjectKind): boolean {
    if (this.filter.trim() !== "") return true;
    const group = Workbench.groupOf(database, kind);
    return Workbench.closedToBeginWith(kind)
      ? this.openedGroups.includes(group)
      : !this.closedGroups.includes(group);
  }

  private static closedToBeginWith(kind: ObjectKind): boolean {
    return kind === "TABLE" || kind === "VIEW";
  }

  get active(): SourceTab | null {
    return this.tabs.find((tab) => tab.key === this.activeKey) ?? null;
  }

  isOpen(kind: ObjectKind, database: string, name: string): boolean {
    return this.activeKey === Workbench.keyOf(kind, database, name);
  }

  tabFor(routine: { type: RoutineType; database: string; name: string }): SourceTab | undefined {
    const key = Workbench.keyOf(routine.type, routine.database, routine.name);
    const direct = this.tabs.find((tab) => tab.key === key);
    if (direct) return direct;
    return this.tabs.find(
      (tab) => tab.kind === "SCRIPT" && tab.scriptUnitName === routine.name && tab.database === routine.database,
    );
  }

  /** Lazily loads and caches table/view columns for `database` to power CodeMirror 6 SQL completion. */
  async ensureTableColumns(database: string | undefined): Promise<void> {
    const db = database?.trim();
    const connId = this.connectionId;
    if (!db || !connId) return;
    if (this.tableColumnsByDb[db] || this.loadingColumns.has(db)) return;
    const generation = this.generation;
    this.loadingColumns.add(db);
    try {
      const res = await api.getTableColumns(connId, db);
      if (generation !== this.generation) return;
      this.tableColumnsByDb = { ...this.tableColumnsByDb, [db]: res.columns };
    } catch {
      // Non-critical: table names still autocomplete even if column metadata query fails.
    } finally {
      this.loadingColumns.delete(db);
    }
  }

  /** Persists all open standalone SQL script tabs (debounced) so drafts survive reloads. */
  persistScripts(immediate = false): void {
    if (!this.connectionId) return;
    const save = () => {
      const drafts: SavedScriptDraft[] = this.tabs
        .filter((tab) => tab.kind === "SCRIPT")
        .map((tab) => ({
          id: tab.scriptDraftId ?? tab.key,
          name: tab.name,
          database: tab.database,
          source: tab.source,
          breakpoints: tab.breakpoints.map((bp) => ({ ...bp })),
        }));
      void store.saveScripts(this.connectionId, drafts);
    };
    if (this.scriptSaveTimer) clearTimeout(this.scriptSaveTimer);
    if (immediate) save();
    else this.scriptSaveTimer = setTimeout(save, 350);
  }

  /** Creates and activates a new standalone SQL Script tab for debugging arbitrary MySQL statements. */
  newScript(database?: string, initialName?: string, initialSource?: string): SourceTab {
    this.scriptCounter += 1;
    const activeDb = database
      || this.active?.database
      || this.connections.find((c) => c.id === this.connectionId)?.database
      || this.objects?.databases[0]
      || "";
    const draftId = `s-${Date.now().toString(36)}-${this.scriptCounter}`;
    const name = initialName?.trim() || `Script ${this.scriptCounter}.sql`;
    const key = `SCRIPT\u0000${draftId}\u0000${name}`;
    const tab: SourceTab = {
      key,
      database: activeDb,
      name,
      kind: "SCRIPT",
      caption: "",
      source: initialSource ?? t("script.defaultContent"),
      unit: null,
      issue: null,
      breakpoints: [],
      cursor: 1,
      column: -1,
      ansiQuotes: false,
      scriptDraftId: draftId,
    };
    this.tabs = [...this.tabs, tab];
    this.activeKey = key;
    this.persistScripts(true);
    return tab;
  }

  async locate(routine: { type: RoutineType; database: string; name: string }, line: number | null): Promise<void> {
    if (!this.tabFor(routine)) {
      const unit = this.debug.snapshot?.units?.find(
        (candidate) => candidate.type === routine.type && candidate.database === routine.database && candidate.name === routine.name,
      );
      if (unit) this.show(unit);
      else await this.open(routine.type, routine.database, routine.name, "");
    }
    const tab = this.tabFor(routine);
    if (!tab) return;
    this.activeKey = tab.key;
    if (line !== null) {
      tab.cursor = line;
      tab.column = -1;
    }
  }

  show(unit: UnitInfo): SourceTab {
    const key = Workbench.keyOf(unit.type, unit.database, unit.name);
    const existing = this.tabs.find((tab) => tab.key === key);
    if (existing) return existing;

    const fromSession: BreakpointSpec[] = this.debug.snapshot?.breakpoints.flatMap((bp) =>
      bp.unit === unit.id && bp.line !== null
        ? [{ line: bp.line, enabled: bp.enabled !== false, condition: bp.condition ?? undefined, hitCount: bp.hitCount ?? undefined }]
        : []) ?? [];
    const breakpoints = fromSession.length > 0 ? fromSession : this.validSavedBreakpoints(key, unit);

    const tab: SourceTab = {
      key,
      database: unit.database,
      name: unit.name,
      kind: unit.type,
      caption: "",
      source: unit.source,
      unit,
      issue: null,
      breakpoints,
      cursor: 0,
      column: -1,
      ansiQuotes: hasAnsiQuotes(this.server?.sqlMode),
    };
    this.tabs = [...this.tabs, tab];
    return tab;
  }

  private validSavedBreakpoints(key: string, unit: UnitInfo | null): BreakpointSpec[] {
    const saved = this.savedBreakpoints[key];
    if (!saved || saved.length === 0) return [];
    if (!unit) return saved.map((bp) => ({ ...bp }));
    const seen = new Set<number>();
    const valid: BreakpointSpec[] = [];
    for (const bp of saved) {
      const stmt = statementAt(unit, bp.line);
      if (stmt && !seen.has(stmt.line)) {
        seen.add(stmt.line);
        valid.push({ ...bp, line: stmt.line });
      }
    }
    return valid;
  }

  async open(kind: ObjectKind, database: string, name: string, caption: string, forceReload = false): Promise<SourceTab | null> {
    const key = Workbench.keyOf(kind, database, name);
    if (!forceReload) {
      this.activate(key);
      const existing = this.tabs.find((tab) => tab.key === key);
      if (existing) return existing;
    }

    const inSession = this.debug.live
      ? this.debug.snapshot?.units?.find((unit) => unit.type === kind && unit.database === database && unit.name === name)
      : undefined;
    if (inSession) {
      const tab = this.show(inSession);
      this.activeKey = key;
      return tab;
    }

    if (kind === "SCRIPT") return null;
    const connectionId = this.connectionId;
    const generation = this.generation;
    this.working += 1;
    try {
      const object = kind === "TABLE" || kind === "VIEW"
        ? await api.getTable(connectionId, database, name)
        : await api.prepare(connectionId, database, name, kind, this.options.pauseOnExit === true);
      if (generation !== this.generation) return null;
      const prepared = isPrepared(object) ? object : null;
      const unit = prepared?.unit ?? null;
      const nextTab: SourceTab = {
        key,
        database,
        name,
        kind: object.type,
        caption,
        source: object.source,
        unit,
        issue: prepared?.issue ?? null,
        breakpoints: this.validSavedBreakpoints(key, unit),
        cursor: 0,
        column: -1,
        ansiQuotes: hasAnsiQuotes(prepared?.sqlMode ?? this.server?.sqlMode),
      };
      this.highlighted.delete(key);
      const idx = this.tabs.findIndex((tab) => tab.key === key);
      if (idx >= 0) {
        const copy = [...this.tabs];
        copy[idx] = nextTab;
        this.tabs = copy;
      } else {
        this.tabs = [...this.tabs, nextTab];
      }
      this.activeKey = key;
      return nextTab;
    } catch (error) {
      if (generation === this.generation) {
        this.fail(error);
        if (this.activeKey === key) this.activeKey = this.tabs.at(-1)?.key ?? "";
      }
      return null;
    } finally {
      this.working -= 1;
    }
  }

  /** Compiles and saves edited DDL for a procedure, function, trigger, or event tab. */
  async saveTab(tab: SourceTab, newSource: string): Promise<boolean> {
    if (tab.kind !== "PROCEDURE" && tab.kind !== "FUNCTION" && tab.kind !== "TRIGGER" && tab.kind !== "EVENT") return false;
    const connectionId = this.connectionId;
    const generation = this.generation;
    this.working += 1;
    try {
      const prepared = await api.saveRoutine(connectionId, tab.database, tab.name, tab.kind, newSource);
      if (generation !== this.generation) return false;
      tab.source = prepared.source;
      tab.unit = prepared.unit ?? null;
      tab.issue = prepared.issue ?? null;
      tab.ansiQuotes = hasAnsiQuotes(prepared.sqlMode ?? this.server?.sqlMode);
      tab.breakpoints = this.validSavedBreakpoints(tab.key, tab.unit);
      this.persistBreakpointsFor(tab.key, tab.breakpoints);
      this.highlighted.delete(tab.key);
      this.note(t("source.savedOk"), `${tab.database}.${tab.name}`, "info");
      return true;
    } catch (error) {
      if (generation === this.generation) this.fail(error);
      return false;
    } finally {
      this.working -= 1;
    }
  }

  activate(key: string): void {
    if (this.tabs.some((tab) => tab.key === key)) this.activeKey = key;
  }

  close(key: string): void {
    const index = this.tabs.findIndex((tab) => tab.key === key);
    if (index < 0) return;
    const closed = this.tabs[index];
    this.tabs = this.tabs.filter((tab) => tab.key !== key);
    this.highlighted.delete(key);
    if (this.activeKey === key) this.activeKey = this.tabs[Math.min(index, this.tabs.length - 1)]?.key ?? "";
    if (closed?.kind === "SCRIPT") this.persistScripts(true);
  }

  linesOf(tab: SourceTab | null): Line[] {
    if (!tab) return [];
    const index = this.index;
    const known = this.highlighted.get(tab.key);
    if (known && known.source === tab.source && known.index === index) return known.lines;
    const lines = highlight(tab.source, {
      ansiQuotes: tab.ansiQuotes,
      database: tab.database,
      index,
      self: { kind: tab.kind, database: tab.database, name: tab.name },
    });
    this.highlighted.set(tab.key, { source: tab.source, index, lines });
    return lines;
  }

  goToDefinition(tab: SourceTab | null): Promise<SourceTab | null> | undefined {
    if (!tab) return undefined;
    const line = this.linesOf(tab)[tab.cursor - 1];
    const ref = tab.column >= 0 ? referenceAt(line, tab.column) : firstReference(line);
    return ref ? this.open(ref.kind, ref.database, ref.name, "") : undefined;
  }

  /** Opens a new unsaved routine template tab ready to compile & create on the server. */
  newRoutineTemplate(kind: RoutineType, database: string, name: string): SourceTab | null {
    const cleanName = name.trim();
    if (!database || !cleanName) return null;
    const qDb = `\`${database.replaceAll("`", "``")}\``;
    const qName = `\`${cleanName.replaceAll("`", "``")}\``;
    const firstTable = this.objects?.tables?.[database]?.find((t) => t.type !== "VIEW")?.name ?? "your_table";
    const template = kind === "PROCEDURE"
      ? `CREATE PROCEDURE ${qDb}.${qName}(IN p_id INT)\nBEGIN\n  DECLARE v_count INT DEFAULT 0;\n  SET v_count = p_id;\n  SELECT v_count AS result;\nEND`
      : kind === "FUNCTION"
        ? `CREATE FUNCTION ${qDb}.${qName}(p_val INT) RETURNS INT\nDETERMINISTIC\nBEGIN\n  DECLARE v_res INT DEFAULT 0;\n  SET v_res = p_val * 2;\n  RETURN v_res;\nEND`
        : kind === "TRIGGER"
          ? `CREATE TRIGGER ${qDb}.${qName}\nBEFORE UPDATE ON ${qDb}.\`${firstTable.replaceAll("`", "``")}\`\nFOR EACH ROW\nBEGIN\n  -- Inspect or adjust NEW.* columns here\n  SET @trg_hit = 1;\nEND`
          : `CREATE EVENT ${qDb}.${qName}\nON SCHEDULE EVERY 1 DAY\nDISABLE\nDO\nBEGIN\n  DECLARE v_now DATETIME DEFAULT NOW();\n  SELECT v_now;\nEND`;

    const key = Workbench.keyOf(kind, database, cleanName);
    const existing = this.tabs.find((tab) => tab.key === key);
    if (existing) {
      this.activeKey = key;
      return existing;
    }
    const tab: SourceTab = {
      key,
      database,
      name: cleanName,
      kind,
      caption: t("tree.newUnsaved"),
      source: template,
      unit: null,
      issue: null,
      breakpoints: [],
      cursor: 1,
      column: -1,
      ansiQuotes: hasAnsiQuotes(this.server?.sqlMode),
    };
    this.tabs = [...this.tabs, tab];
    this.activeKey = key;
    return tab;
  }

  async dropRoutineObject(kind: RoutineType, database: string, name: string): Promise<boolean> {
    if (!this.connectionId || this.debug.live) return false;
    this.working += 1;
    try {
      await api.dropObject(this.connectionId, database, name, kind);
      const key = Workbench.keyOf(kind, database, name);
      if (this.tabs.some((tab) => tab.key === key)) this.close(key);
      await this.refresh();
      return true;
    } catch (error) {
      this.fail(error);
      return false;
    } finally {
      this.working -= 1;
    }
  }

  // ------------------------------------------------------------ EXPLAIN & DBX AI integration

  async explainSql(database: string, sql: string, analyze = false): Promise<void> {
    if (!this.connectionId || !database || !sql.trim()) return;
    this.explainLoading = true;
    try {
      this.explainPlan = await api.explain(this.connectionId, database, sql, analyze);
    } catch (error) {
      this.fail(error);
    } finally {
      this.explainLoading = false;
    }
  }

  closeExplain(): void {
    this.explainPlan = null;
  }

  async optimizeExplainWithAi(plan: ExplainResponse): Promise<void> {
    const ai = bridge()?.ai;
    if (!ai?.openConversation) return;
    const tableLines = [
      plan.columns.join(" | "),
      ...plan.rows.map((r) => r.map((c) => c ?? "NULL").join(" | ")),
    ].join("\n");
    const prompt = [
      `请分析以下 MySQL (${this.server?.version ?? ""}) 查询的执行计划并给出索引或 SQL 改写优化建议：`,
      `\n数据库：\`${plan.database}\``,
      `\nSQL：\n\`\`\`sql\n${plan.sql}\n\`\`\``,
      `\nEXPLAIN 表格：\n\`\`\`\n${tableLines}\n\`\`\``,
      plan.analyzeTree ? `\nEXPLAIN ANALYZE：\n\`\`\`\n${plan.analyzeTree}\n\`\`\`` : "",
    ].filter(Boolean).join("\n");
    try {
      await ai.openConversation({
        title: `EXPLAIN: ${plan.database}`,
        prompt,
        mode: "ask",
        send: true,
      });
    } catch (error) {
      this.fail(error);
    }
  }

  // ------------------------------------------------------------ DBX AI integration

  syncAiRecommendations(): void {
    const ai = bridge()?.ai;
    if (!ai?.setRecommendations) return;
    const snap = this.debug.snapshot;
    if (!snap || snap.status !== "paused" || !snap.pause?.stack[0]) {
      void ai.clearRecommendations?.().catch(() => undefined);
      return;
    }
    const frame = snap.pause.stack[0];
    const routine = `${frame.database}.${frame.name}`;
    const line = frame.line ?? 0;
    const items = frame.isError
      ? [{
          id: "dbg-error",
          label: t("ai.rec.errorLabel", { routine: frame.name, line }),
          prompt: this.buildAiPrompt(),
          order: 10,
        }]
      : [{
          id: "dbg-pause",
          label: t("ai.rec.pauseLabel", { routine: frame.name, line }),
          prompt: this.buildAiPrompt(),
          order: 10,
        }];
    void ai.setRecommendations({
      context: { routine, line, errorCode: frame.errorCode, errorMessage: frame.message },
      items,
    }).catch(() => undefined);
  }

  async diagnoseWithAi(): Promise<void> {
    const ai = bridge()?.ai;
    if (!ai?.openConversation) return;
    const snap = this.debug.snapshot;
    const frame = this.debug.activeFrame;
    const title = frame
      ? `${frame.isError ? "Error" : "Debug"}: ${frame.database}.${frame.name}:${frame.line ?? "?"}`
      : `${t("app.title")}: ${this.active ? `${this.active.database}.${this.active.name}` : this.connectionName}`;
    try {
      await ai.openConversation({
        title: title.slice(0, 180),
        prompt: this.buildAiPrompt(),
        context: {
          connectionId: this.connectionId,
          serverVersion: this.server?.version,
          status: snap?.status,
          frame: frame ? {
            database: frame.database,
            name: frame.name,
            line: frame.line,
            isError: frame.isError,
            errorCode: frame.errorCode,
            sqlState: frame.sqlState,
            message: frame.message,
          } : null,
          variables: this.debug.activeVariables.slice(0, 60),
          result: snap?.result ? {
            outcome: snap.result.outcome,
            errorCode: snap.result.errorCode,
            sqlState: snap.result.sqlState,
            message: snap.result.message,
          } : null,
        },
        mode: "ask",
        send: true,
      });
    } catch (error) {
      this.fail(error);
    }
  }

  private buildAiPrompt(): string {
    const snap = this.debug.snapshot;
    const frame = this.debug.activeFrame;
    const lines: string[] = [];
    if (frame) {
      lines.push(`MySQL ${this.server?.version ?? ""} 存储过程调试诊断：`);
      lines.push(`当前例程：${frame.database}.${frame.name}，停在第 ${frame.line ?? "?"} 行（帧 #${frame.depth}）`);
      if (frame.isError) {
        lines.push(`报错信息：Error ${frame.errorCode ?? ""} (${frame.sqlState ?? ""}): ${frame.message ?? ""}`);
      }
      const tab = this.tabFor(frame);
      if (tab && frame.line) {
        const srcLines = tab.source.split("\n");
        const from = Math.max(0, frame.line - 15);
        const to = Math.min(srcLines.length, frame.line + 15);
        const snippet = srcLines
          .slice(from, to)
          .map((l, idx) => `${from + idx + 1 === frame.line ? ">>> " : "    "}${from + idx + 1}: ${l}`)
          .join("\n");
        lines.push("\n源码上下文：\n```sql\n" + snippet + "\n```");
      }
      const vars = this.debug.activeVariables;
      if (vars.length > 0) {
        lines.push("\n当前帧变量值：");
        for (const v of vars.slice(0, 40)) {
          lines.push(`- ${v.name} (${v.type || "?"}) = ${v.value === null ? "NULL" : v.value.slice(0, 200)}`);
        }
      }
      if (snap?.pause && snap.pause.stack.length > 1) {
        lines.push("\n调用栈：" + snap.pause.stack.map((f) => `${f.database}.${f.name}:${f.line ?? "?"}`).join(" <- "));
      }
      lines.push("\n请分析可能的原因、潜在数据/逻辑风险，并给出修复建议。");
    } else if (snap?.result?.outcome === "failed") {
      lines.push(`MySQL 存储过程执行失败：${snap.result.errorCode ?? ""} (${snap.result.sqlState ?? ""}) ${snap.result.message ?? ""}`);
      if (this.active) lines.push(`例程：${this.active.database}.${this.active.name}`);
      lines.push("请分析报错原因并给出排查和修复建议。");
    } else if (this.active) {
      lines.push(`请帮我审查这个 MySQL 例程 ${this.active.database}.${this.active.name} 的逻辑与潜在问题：\n\`\`\`sql\n${this.active.source.slice(0, 8000)}\n\`\`\``);
    }
    return lines.join("\n");
  }

  async findReferences(kind: ObjectKind, database: string, name: string): Promise<void> {
    if (!this.connectionId || !database || !name || this.referencesLoading) return;
    this.referencesLoading = true;
    try {
      this.referencesResult = await api.findReferences(this.connectionId, database, name, kind);
    } catch (error) {
      this.fail(error);
    } finally {
      this.referencesLoading = false;
    }
  }

  closeReferences(): void {
    this.referencesResult = null;
  }

  dismiss(): void {
    this.notice = null;
  }

  note(heading: string, detail: string, level: "error" | "warning" | "info" = "error"): void {
    this.notice = { heading, detail, level };
  }

  fail(error: unknown): void {
    const fault = toSidecarError(error);
    this.note(headingFor(fault.kind), fault.message);
  }
}

export const workbench = new Workbench();
