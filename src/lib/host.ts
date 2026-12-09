/**
 * The subset of the DBX plugin bridge (`window.dbxPlugin`) this workbench relies on.
 * Shapes follow the DBX plugin development guide and its SDK dev host.
 */

export interface WorkbenchContext {
  connectionId?: string;
  connection_id?: string;
  id?: string;
  name?: string;
  pluginId?: string;
  plugin_id?: string;
  ownerPluginId?: string;
  owner_plugin_id?: string;
  providerId?: string;
  provider_id?: string;
  pluginConnectionProvider?: string;
  plugin_connection_provider?: string;
  connectionType?: string;
  connection_type?: string;
  pluginConnectionType?: string;
  plugin_connection_type?: string;
  dbType?: string;
  db_type?: string;
  databaseType?: string;
  database_type?: string;
  dialect?: string;
  type?: string;
  database?: string;
  defaultDatabase?: string;
  default_database?: string;
  connection?: Record<string, unknown>;
  routine?: string;
  routineType?: "PROCEDURE" | "FUNCTION";
  autoDebug?: boolean;
  surface?: "tab" | "dock" | "window";
}

/** A connection as returned by `getConnections()`: summary metadata, never credentials. */
export interface HostConnection {
  id: string;
  name: string;
  pluginId?: string;
  providerId?: string;
  connectionType?: string;
  dbType?: string;
  databaseType?: string;
  dialect?: string;
  connected?: boolean;
  isConnected?: boolean;
  /** True when the debugger sidecar currently holds an active connection for this id. */
  active?: boolean;
  /** True when created inside the debugger quick-connect modal (not a DBX sidebar connection). */
  quick?: boolean;
  database?: string;
  host?: string;
  port?: number;
  username?: string;
  readOnly?: boolean;
}

/** A backend notification as delivered by the host: `{ type: "event", method, params }`. */
export interface HostEvent {
  type?: string;
  method?: string;
  params?: unknown;
}

export interface HostThemeEditor {
  fontFamily?: string;
  fontSize?: number;
  theme?: string;
}

export interface HostTheme {
  appearance?: "light" | "dark";
  tokens?: Record<string, string>;
  editor?: HostThemeEditor;
}

export interface HostCapabilities {
  storage?: boolean;
  ai?: boolean;
  aiRecommendations?: boolean;
  clipboard?: boolean;
}

export interface HostAiRecommendation {
  id: string;
  label: string;
  prompt: string;
  order?: number;
}

export interface HostStorage {
  get(key: string): Promise<unknown>;
  set(key: string, value: unknown): Promise<unknown>;
  delete(key: string): Promise<unknown>;
}

export interface HostAi {
  openConversation(options: {
    title: string;
    prompt: string;
    context?: Record<string, unknown>;
    mode?: "ask" | "agent";
    send?: boolean;
  }): Promise<unknown>;
  setRecommendations?(update: {
    context?: Record<string, unknown>;
    items: HostAiRecommendation[];
  }): Promise<unknown>;
  clearRecommendations?(): Promise<unknown>;
}

export interface DbxPluginBridge {
  ready: Promise<unknown>;
  context: WorkbenchContext;
  locale: string;
  theme?: HostTheme;
  capabilities?: HostCapabilities;
  storage?: HostStorage;
  ai?: HostAi;
  invoke(method: string, params?: unknown, options?: { timeoutMs?: number }): Promise<unknown>;
  getConnections(): Promise<unknown>;
  onContext(listener: (context: WorkbenchContext) => void): () => void;
  onEvent(listener: (event: HostEvent) => void): () => void;
  setTitle(title: string | null): Promise<unknown>;
  copy?(text: string): Promise<unknown>;
}

declare global {
  interface Window {
    dbxPlugin?: DbxPluginBridge;
  }
}

export function bridge(): DbxPluginBridge | null {
  return typeof window === "undefined" ? null : (window.dbxPlugin ?? null);
}

/** The workbench UI language: Chinese for Chinese DBX locales, English everywhere else. */
export function hostLocale(host: DbxPluginBridge | null, rawOverride?: string): "zh" | "en" {
  const raw = rawOverride ?? host?.locale ?? (typeof navigator === "undefined" ? "zh-CN" : navigator.language);
  return String(raw).toLowerCase().startsWith("zh") ? "zh" : "en";
}

/** Applies DBX theme tokens, appearance attribute, and SQL editor font/size to the document root. */
export function applyHostTheme(theme: HostTheme | undefined | null): void {
  if (!theme || typeof document === "undefined") return;
  const root = document.documentElement;
  if (theme.appearance === "dark" || theme.appearance === "light") {
    root.dataset.dbxTheme = theme.appearance;
  }
  if (theme.tokens && typeof theme.tokens === "object") {
    for (const [name, value] of Object.entries(theme.tokens)) {
      if (/^--[a-z0-9-]+$/i.test(name) && typeof value === "string") {
        root.style.setProperty(name, value);
      }
    }
  }
  if (theme.editor?.fontFamily) {
    root.style.setProperty("--editor-font", theme.editor.fontFamily);
  }
  if (typeof theme.editor?.fontSize === "number" && theme.editor.fontSize >= 10 && theme.editor.fontSize <= 28) {
    root.style.setProperty("--editor-font-size", `${theme.editor.fontSize}px`);
  }
}

/** Copies text through DBX host clipboard API when available, falling back to navigator.clipboard. */
export async function copyText(text: string): Promise<boolean> {
  const host = bridge();
  try {
    if (host?.copy) {
      await host.copy(text);
      return true;
    }
  } catch {
    // Fall through to browser clipboard API.
  }
  try {
    if (typeof navigator !== "undefined" && navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {
    // Ignored in sandboxed iframes without clipboard permission.
  }
  return false;
}
