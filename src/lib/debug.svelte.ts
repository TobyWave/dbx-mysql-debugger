import {
  api, type BreakpointSpec, type DebugOptions, type EvalResult, type FrameInfo, type ObjectKind,
  type RoutineType, type SessionSnapshot, type SkippedRoutine, type StatementMap, type Step,
  type UnitBreakpoints, type UnitInfo, type VariableInfo,
} from "./api";
import { toSidecarError, type SidecarError } from "./errors";
import type { HostEvent } from "./host";
import { t } from "./i18n.svelte";
import { Workbench, type SourceTab } from "./workbench.svelte";

export interface StartPrompt {
  tab: SourceTab;
  initial: "continue" | "into";
  /** True when opened explicitly to edit parameters/preamble SQL (even for 0-param routines). */
  configOnly?: boolean;
}

export type Arguments = Record<string, string | null>;

export type Command =
  | "run" | "pause" | "into" | "over" | "out" | "runTo" | "restart" | "stop" | "toggleBreakpoint" | "goToDefinition";

const shortcuts: Record<Command, string> = {
  run: "F5",
  pause: "F6",
  into: "F11",
  over: "F10",
  out: "Shift+F11",
  runTo: "Ctrl+F10",
  restart: "Ctrl+Shift+F5",
  stop: "Shift+F5",
  toggleBreakpoint: "F9",
  goToDefinition: "F12",
};

export function isRoutineType(kind: ObjectKind): kind is RoutineType {
  return kind === "PROCEDURE" || kind === "FUNCTION" || kind === "TRIGGER" || kind === "EVENT";
}

export function shortcutOf(command: Command, goingOn = false): string {
  return command === "run" && !goingOn ? "Ctrl+F5" : shortcuts[command];
}

export function commandFor(event: { key: string; shiftKey: boolean; ctrlKey: boolean; metaKey: boolean; altKey: boolean }): Command | undefined {
  const { key, shiftKey, ctrlKey, metaKey } = event;
  if (event.altKey) return undefined;
  if (key === "F5") return shiftKey ? (ctrlKey || metaKey ? "restart" : "stop") : "run";
  if (key === "F6" && !shiftKey && !ctrlKey && !metaKey) return "pause";
  if (key === "F11") return shiftKey ? "out" : "into";
  if (key === "F10") return ctrlKey || metaKey ? "runTo" : shiftKey ? undefined : "over";
  if (key === "F9" && !shiftKey && !ctrlKey && !metaKey) return "toggleBreakpoint";
  if (key === "F12" && !shiftKey && !ctrlKey && !metaKey) return "goToDefinition";
  return undefined;
}

function first(...reasons: (string | false)[]): string {
  for (const reason of reasons) if (reason) return reason;
  return "";
}

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null;
}

function delay(milliseconds: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, milliseconds));
}

export function statementAt(unit: UnitInfo | null | undefined, line: number): StatementMap | undefined {
  return unit?.statements.find((statement) => statement.line <= line && line <= statement.endLine);
}

function unitOf(snapshot: SessionSnapshot, tab: SourceTab): UnitInfo | undefined {
  if (tab.kind === "SCRIPT") {
    if (!tab.scriptUnitName) return undefined;
    return snapshot.units?.find(
      (unit) => unit.database === tab.database && unit.name === tab.scriptUnitName,
    );
  }
  return snapshot.units?.find(
    (unit) => unit.database === tab.database && unit.name === tab.name && unit.type === tab.kind,
  );
}

export class Debugging {
  snapshot = $state<SessionSnapshot | null>(null);
  prompt = $state<StartPrompt | null>(null);
  failure = $state("");
  busy = $state(false);
  /** Currently inspected call-stack frame depth; null means top (innermost) frame. */
  selectedDepth = $state<number | null>(null);
  /** Variables whose value changed compared to the previous pause in the same frame. */
  changedVariables = $state<Record<string, boolean>>({});
  /** Watch evaluation results keyed by expression. */
  watchResults = $state<Record<string, EvalResult | "loading">>({});
  /** Variable names monitored as data breakpoints (watchpoints: pause whenever value changes). */
  watchpoints = $state<string[]>([]);

  private readonly workbench: Workbench;
  private round = 0;
  private readonly given = new Map<string, { args: Arguments; preambleSql?: string; triggerSql?: string }>();
  private readonly prevVarsByFrame = new Map<string, Map<string, string | null>>();
  private sending = false;
  private sendAgain = false;

  constructor(workbench: Workbench) {
    this.workbench = workbench;
  }

  get live(): boolean {
    return this.snapshot !== null && this.snapshot.status !== "ended";
  }

  get paused(): boolean {
    return this.snapshot?.status === "paused";
  }

  get entry(): UnitInfo | null {
    return this.snapshot?.units?.find((unit) => unit.id === 1) ?? null;
  }

  /** The call stack frame currently inspected in the Variables / Watches panels. */
  get activeFrame(): FrameInfo | null {
    if (!this.paused || !this.snapshot?.pause) return null;
    const stack = this.snapshot.pause.stack;
    if (stack.length === 0) return null;
    if (this.selectedDepth !== null) {
      const found = stack.find((f) => f.depth === this.selectedDepth);
      if (found) return found;
    }
    return stack[0];
  }

  /** Variables of the currently selected call-stack frame. */
  get activeVariables(): VariableInfo[] {
    const frame = this.activeFrame;
    if (!frame || !this.snapshot?.pause) return [];
    if (frame.variables && frame.variables.length > 0) return frame.variables;
    const top = this.snapshot.pause.stack[0];
    return top && frame.depth === top.depth ? this.snapshot.pause.variables : [];
  }

  /** Whether the currently selected frame is the active (innermost) frame where editing is allowed. */
  get isTopFrameSelected(): boolean {
    const top = this.snapshot?.pause?.stack[0];
    const active = this.activeFrame;
    return !!top && !!active && top.depth === active.depth;
  }

  selectFrame(depth: number): void {
    const frame = this.snapshot?.pause?.stack.find((f) => f.depth === depth);
    if (!frame) return;
    this.selectedDepth = depth;
    void this.workbench.locate(frame, frame.line);
    void this.refreshWatches();
  }

  // ------------------------------------------------------------ following

  private accept(snapshot: SessionSnapshot): void {
    const shown = this.snapshot;
    if (!shown || snapshot.sessionId !== shown.sessionId || snapshot.seq <= shown.seq) return;
    const prevStatus = shown.status;
    const prevSkipped = shown.skipped ?? [];
    this.snapshot = {
      ...snapshot,
      units: snapshot.units ?? shown.units,
      skipped: snapshot.skipped ?? shown.skipped,
      timings: snapshot.timings ?? shown.timings,
      liveResults: snapshot.liveResults ?? (snapshot.status === "ended" ? null : shown.liveResults),
      traceLogs: snapshot.traceLogs ?? shown.traceLogs,
      watchpoints: snapshot.watchpoints ?? shown.watchpoints,
    };

    if (snapshot.skipped && snapshot.skipped.length > prevSkipped.length) {
      const seen = new Set(prevSkipped.map((r) => `${r.type}:${r.database}.${r.name}`.toLowerCase()));
      const added = snapshot.skipped.filter((r) => !seen.has(`${r.type}:${r.database}.${r.name}`.toLowerCase()));
      if (added.length > 0) this.tellSkippedList(added);
    }

    if (snapshot.status === "paused" && snapshot.pause?.stack[0]) {
      const top = snapshot.pause.stack[0];
      this.selectedDepth = top.depth;
      this.computeChangedVariables(top, top.variables ?? snapshot.pause.variables);
      if (this.workbench.layout.dockPosition === "bottom" && !this.workbench.layout.bottomOpen) {
        this.workbench.updateLayout({ bottomOpen: true });
      }
      void this.workbench.locate(top, top.line);
      void this.refreshWatches();
    } else if (snapshot.status === "ended") {
      this.selectedDepth = null;
      this.changedVariables = {};
      this.watchResults = {};
      const res = snapshot.result;
      if (prevStatus !== "ended" && res && (res.results.length > 0 || res.outputs.length > 0 || res.outcome === "failed")) {
        this.workbench.updateLayout({ resultsOpen: true, bottomOpen: true });
      }
    }

    void this.workbench.updateTitle();
    this.workbench.syncAiRecommendations();
  }

  private computeChangedVariables(frame: FrameInfo, vars: VariableInfo[]): void {
    const frameKey = `${frame.depth}:${frame.unit}`;
    const prev = this.prevVarsByFrame.get(frameKey);
    const changed: Record<string, boolean> = {};
    const nextMap = new Map<string, string | null>();
    for (const v of vars) {
      nextMap.set(v.name.toLowerCase(), v.value);
      if (prev && prev.has(v.name.toLowerCase()) && prev.get(v.name.toLowerCase()) !== v.value) {
        changed[v.name.toLowerCase()] = true;
      }
    }
    this.prevVarsByFrame.set(frameKey, nextMap);
    this.changedVariables = changed;
  }

  private async follow(): Promise<void> {
    const round = ++this.round;
    let failures = 0;
    while (round === this.round && this.live) {
      const current = this.snapshot;
      if (!current) return;
      try {
        this.accept(await api.waitEvent(current.sessionId, current.seq));
        failures = 0;
      } catch (error) {
        if (round !== this.round) return;
        const fault = toSidecarError(error);
        if (fault.kind === "SESSION_NOT_FOUND") {
          this.forget(fault);
          return;
        }
        failures += 1;
        if (failures === 3) this.workbench.fail(error);
        await delay(Math.min(250 * 2 ** failures, 5000));
      }
    }
  }

  pushed(event: HostEvent): void {
    const snapshot = event.params;
    if (event.method !== "debug/event" || !isRecord(snapshot)) return;
    if (typeof snapshot.sessionId !== "string" || typeof snapshot.seq !== "number") return;
    this.accept(snapshot as unknown as SessionSnapshot);
  }

  async pickUp(): Promise<void> {
    const connectionId = this.workbench.connectionId;
    if (!connectionId || this.snapshot) return;
    try {
      const snapshot = await api.sessionOf(connectionId);
      if (!snapshot || snapshot.status === "ended" || this.snapshot || this.workbench.connectionId !== connectionId) return;
      this.snapshot = snapshot;
      this.tellSkipped(snapshot);
      const entry = snapshot.units?.find((unit) => unit.id === 1);
      if (entry) this.workbench.show(entry);
      const top = snapshot.pause?.stack[0];
      if (top) {
        this.selectedDepth = top.depth;
        void this.workbench.locate(top, top.line);
        void this.refreshWatches();
      }
      void this.workbench.updateTitle();
      this.workbench.syncAiRecommendations();
      void this.follow();
    } catch {
      // Nothing to pick up.
    }
  }

  leave(): void {
    const live = this.snapshot && this.snapshot.status !== "ended" ? this.snapshot : null;
    this.round += 1;
    this.snapshot = null;
    this.prompt = null;
    this.failure = "";
    this.selectedDepth = null;
    this.changedVariables = {};
    this.watchResults = {};
    this.prevVarsByFrame.clear();
    this.workbench.syncAiRecommendations();
    if (live) void api.stop(live.sessionId).catch(() => undefined);
  }

  private forget(fault: SidecarError): void {
    this.round += 1;
    this.snapshot = null;
    this.prompt = null;
    this.failure = "";
    this.selectedDepth = null;
    this.changedVariables = {};
    this.watchResults = {};
    this.workbench.fail(fault);
    void this.workbench.updateTitle();
    this.workbench.syncAiRecommendations();
  }

  private failed(error: unknown): void {
    const fault = toSidecarError(error);
    if (fault.kind === "SESSION_NOT_FOUND") this.forget(fault);
    else this.workbench.fail(error);
  }

  // ------------------------------------------------------------ commands

  requestStart(tab: SourceTab, initial: "continue" | "into"): void {
    if (this.live) return;
    if (tab.kind === "SCRIPT") {
      void this.startScript(tab, initial);
      return;
    }
    if (!tab.unit) return;
    if (tab.kind === "TRIGGER") {
      this.failure = "";
      this.prompt = { tab, initial };
      return;
    }
    if (tab.unit.parameters.some((parameter) => parameter.direction !== "out")) {
      this.failure = "";
      this.prompt = { tab, initial };
    } else {
      const savedPreamble = this.workbench.getRoutineParams(tab.key)?.preambleSql;
      void this.start(tab, initial, {}, savedPreamble);
    }
  }

  /** Always opens the parameter / preamble SQL configuration dialog (even for 0-param routines). */
  openConfigPrompt(tab: SourceTab, initial: "continue" | "into" = "continue"): void {
    if (!tab.unit || this.live) return;
    this.failure = "";
    this.prompt = { tab, initial, configOnly: true };
  }

  /** Saves parameter values & preamble SQL without immediately launching a session. */
  saveConfigOnly(tab: SourceTab, parameters: Arguments, preambleSql?: string): void {
    this.given.set(tab.key, { args: { ...parameters }, preambleSql });
    this.workbench.recordRunParams(tab.key, parameters, preambleSql);
    this.prompt = null;
    this.failure = "";
  }

  /** Starts a routine immediately using its last saved arguments (or opens the dialog if none). */
  quickStart(tab: SourceTab, initial: "continue" | "into"): void {
    if (!tab.unit || this.live) return;
    const saved = this.workbench.getRoutineParams(tab.key);
    if (tab.kind === "TRIGGER") {
      if (saved?.preambleSql?.trim()) {
        void this.start(tab, initial, {}, undefined, saved.preambleSql);
      } else {
        this.requestStart(tab, initial);
      }
      return;
    }
    if (saved?.last) {
      void this.start(tab, initial, saved.last, saved.preambleSql);
    } else {
      this.requestStart(tab, initial);
    }
  }

  /** Executes a stored FUNCTION directly without instrumentation/stepping and displays the return value in Results. */
  async runFunction(tab: SourceTab, parameters: Arguments, preambleSql?: string): Promise<void> {
    if (!tab.unit || this.busy || tab.kind !== "FUNCTION") return;
    const connectionId = this.workbench.connectionId;
    const options: DebugOptions = {
      ...this.workbench.options,
      preambleSql: preambleSql?.trim() ? preambleSql : undefined,
    };
    this.busy = true;
    try {
      const result = await api.runFunction(connectionId, tab.database, tab.name, parameters, options);
      this.given.set(tab.key, { args: { ...parameters }, preambleSql });
      this.workbench.recordRunParams(tab.key, parameters, preambleSql);
      this.workbench.recordRecent(tab.database, tab.name, "FUNCTION");
      this.prompt = null;
      this.failure = "";
      this.selectedDepth = null;
      this.changedVariables = {};
      this.watchResults = {};
      this.prevVarsByFrame.clear();
      this.round += 1;
      this.snapshot = {
        sessionId: `fn-${Date.now()}`,
        seq: 1,
        status: "ended",
        breakpoints: [],
        pause: null,
        result,
        units: [tab.unit],
      };
      this.workbench.updateLayout({ resultsOpen: true, bottomOpen: true });
      void this.workbench.updateTitle();
      this.workbench.syncAiRecommendations();
    } catch (error) {
      if (this.prompt) this.failure = toSidecarError(error).message;
      else this.workbench.fail(error);
    } finally {
      this.busy = false;
    }
  }

  async startScript(
    tab: SourceTab, initial: "continue" | "into", selection?: { text: string; startLine: number } | null,
  ): Promise<void> {
    if (tab.kind !== "SCRIPT" || this.busy || this.live) return;
    if (!tab.database) {
      this.workbench.note(t("notice.title"), t("script.noDatabase"), "warning");
      return;
    }
    const connectionId = this.workbench.connectionId;
    const othersMap = new Map<string, UnitBreakpoints>();
    for (const [savedKey, list] of Object.entries(this.workbench.savedBreakpoints)) {
      if (savedKey === tab.key || list.length === 0) continue;
      const parsed = Workbench.parseKey(savedKey);
      if (!parsed || !isRoutineType(parsed.kind)) continue;
      othersMap.set(savedKey, {
        database: parsed.database,
        name: parsed.name,
        type: parsed.kind,
        breakpoints: list.map((bp) => ({ ...bp })),
      });
    }
    for (const other of this.workbench.tabs) {
      if (other.key === tab.key || !isRoutineType(other.kind) || !other.unit) continue;
      if (other.breakpoints.length > 0) {
        othersMap.set(other.key, {
          database: other.database,
          name: other.name,
          type: other.kind,
          breakpoints: other.breakpoints.map((bp) => ({ ...bp })),
        });
      } else {
        othersMap.delete(other.key);
      }
    }

    const scriptText = selection?.text?.trim() ? selection.text : tab.source;
    const startLine = selection?.text?.trim() ? selection.startLine : 1;

    this.busy = true;
    try {
      const snapshot = await api.startScript(
        connectionId,
        tab.database,
        scriptText,
        tab.breakpoints.map((bp) => ({ ...bp })),
        initial,
        [...othersMap.values()],
        { ...this.workbench.options, scriptMode: tab.scriptMode ?? this.workbench.options.scriptMode ?? "auto" },
        startLine,
        this.watchpoints,
      );
      const scriptUnit = snapshot.units?.find((u) => u.id === 1) ?? null;
      if (scriptUnit) {
        tab.scriptUnitName = scriptUnit.name;
        tab.unit = scriptUnit;
        tab.issue = null;
      }
      this.prompt = null;
      this.failure = "";
      this.selectedDepth = null;
      this.changedVariables = {};
      this.watchResults = {};
      this.prevVarsByFrame.clear();
      this.round += 1;
      this.snapshot = snapshot;
      this.tellSkipped(snapshot);
      void this.workbench.updateTitle();
      void this.follow();
    } catch (error) {
      this.workbench.fail(error);
    } finally {
      this.busy = false;
    }
  }

  async startAttach(tab: SourceTab, initial: "continue" | "into" = "continue"): Promise<void> {
    const type = tab.kind;
    if (!tab.unit || this.busy || this.live || (type !== "PROCEDURE" && type !== "FUNCTION" && type !== "TRIGGER")) return;
    const connectionId = this.workbench.connectionId;

    const othersMap = new Map<string, UnitBreakpoints>();
    for (const [savedKey, list] of Object.entries(this.workbench.savedBreakpoints)) {
      if (savedKey === tab.key || list.length === 0) continue;
      const parsed = Workbench.parseKey(savedKey);
      if (!parsed || (parsed.kind !== "PROCEDURE" && parsed.kind !== "FUNCTION" && parsed.kind !== "TRIGGER")) continue;
      othersMap.set(savedKey, {
        database: parsed.database,
        name: parsed.name,
        type: parsed.kind,
        breakpoints: list.map((bp) => ({ ...bp })),
      });
    }
    for (const other of this.workbench.tabs) {
      if (other.key === tab.key || (other.kind !== "PROCEDURE" && other.kind !== "FUNCTION" && other.kind !== "TRIGGER") || !other.unit) continue;
      if (other.breakpoints.length > 0) {
        othersMap.set(other.key, {
          database: other.database,
          name: other.name,
          type: other.kind,
          breakpoints: other.breakpoints.map((bp) => ({ ...bp })),
        });
      } else {
        othersMap.delete(other.key);
      }
    }

    const options: DebugOptions = {
      ...this.workbench.options,
      attachMode: true,
    };

    this.busy = true;
    try {
      const snapshot = await api.startAttach(
        connectionId, tab.database, tab.name, type,
        tab.breakpoints.map((bp) => ({ ...bp })),
        initial,
        [...othersMap.values()],
        options,
        this.watchpoints,
      );
      this.workbench.recordRecent(tab.database, tab.name, type);
      this.prompt = null;
      this.failure = "";
      this.selectedDepth = null;
      this.changedVariables = {};
      this.watchResults = {};
      this.prevVarsByFrame.clear();
      this.round += 1;
      this.snapshot = snapshot;
      this.tellSkipped(snapshot);
      void this.workbench.updateTitle();
      void this.follow();
    } catch (error) {
      this.workbench.fail(error);
    } finally {
      this.busy = false;
    }
  }

  async start(
    tab: SourceTab, initial: "continue" | "into", parameters: Arguments, preambleSql?: string, triggerSql?: string,
  ): Promise<void> {
    const type = tab.kind;
    if (!tab.unit || this.busy || !isRoutineType(type)) return;
    const connectionId = this.workbench.connectionId;

    // Collect breakpoints from BOTH other open tabs AND persisted breakpoints of closed tabs
    // (including stored procedures, stored functions, and triggers for cross-channel stepping).
    const othersMap = new Map<string, UnitBreakpoints>();
    for (const [savedKey, list] of Object.entries(this.workbench.savedBreakpoints)) {
      if (savedKey === tab.key || list.length === 0) continue;
      const parsed = Workbench.parseKey(savedKey);
      if (!parsed || (parsed.kind !== "PROCEDURE" && parsed.kind !== "FUNCTION" && parsed.kind !== "TRIGGER")) continue;
      othersMap.set(savedKey, {
        database: parsed.database,
        name: parsed.name,
        type: parsed.kind,
        breakpoints: list.map((bp) => ({ ...bp })),
      });
    }
    for (const other of this.workbench.tabs) {
      if (other.key === tab.key || (other.kind !== "PROCEDURE" && other.kind !== "FUNCTION" && other.kind !== "TRIGGER") || !other.unit) continue;
      if (other.breakpoints.length > 0) {
        othersMap.set(other.key, {
          database: other.database,
          name: other.name,
          type: other.kind,
          breakpoints: other.breakpoints.map((bp) => ({ ...bp })),
        });
      } else {
        othersMap.delete(other.key);
      }
    }

    const options: DebugOptions = {
      ...this.workbench.options,
      preambleSql: preambleSql?.trim() ? preambleSql : undefined,
      triggerSql: triggerSql?.trim() ? triggerSql : undefined,
    };

    this.busy = true;
    try {
      const snapshot = await api.start(
        connectionId, tab.database, tab.name, type, parameters,
        tab.breakpoints.map((bp) => ({ ...bp })),
        initial,
        [...othersMap.values()],
        options,
        this.watchpoints,
      );
      this.given.set(tab.key, { args: { ...parameters }, preambleSql, triggerSql });
      this.workbench.recordRunParams(tab.key, parameters, type === "TRIGGER" ? triggerSql : preambleSql);
      this.workbench.recordRecent(tab.database, tab.name, type);
      this.prompt = null;
      this.failure = "";
      this.selectedDepth = null;
      this.changedVariables = {};
      this.watchResults = {};
      this.prevVarsByFrame.clear();
      this.round += 1;
      this.snapshot = snapshot;
      this.tellSkipped(snapshot);
      void this.workbench.updateTitle();
      void this.follow();
    } catch (error) {
      if (this.prompt) this.failure = toSidecarError(error).message;
      else this.workbench.fail(error);
    } finally {
      this.busy = false;
    }
  }

  cancelPrompt(): void {
    if (this.busy) return;
    this.prompt = null;
    this.failure = "";
  }

  private tellSkipped(snapshot: SessionSnapshot): void {
    this.tellSkippedList(snapshot.skipped ?? []);
  }

  private tellSkippedList(skipped: SkippedRoutine[]): void {
    if (skipped.length === 0) return;

    const reasonOf = (routine: SkippedRoutine): "missing" | "hidden" | "locked" | "unsupported" =>
      routine.reason === "missing" || routine.reason === "hidden" || routine.reason === "locked"
        ? routine.reason
        : "unsupported";
    const order: ("missing" | "hidden" | "locked" | "unsupported")[] = ["locked", "missing", "hidden", "unsupported"];
    const groups = order.map((reason) => ({ reason, routines: skipped.filter((routine) => reasonOf(routine) === reason) }))
      .filter((group) => group.routines.length > 0);

    const lines = groups.map(({ reason, routines }) => {
      const names = routines.map((routine) => `${routine.database}.${routine.name}`).join(", ");
      const reasons = [...new Set(routines.map((routine) => routine.message))].join("; ");
      return t(`debug.skipped.${reason}.detail`, reason === "unsupported" ? { names, reasons } : { names });
    });

    const heading = groups.length === 1
      ? t(`debug.skipped.${groups[0].reason}.heading`, { count: skipped.length })
      : t("debug.skipped.heading", { count: skipped.length });
    this.workbench.note(heading, lines.join("\n"), "warning");
  }

  async resume(step: Step, target?: { unit: number; line: number }): Promise<void> {
    const current = this.snapshot;
    if (!current || current.status !== "paused" || this.busy) return;
    this.busy = true;
    try {
      this.accept(await api.continue(current.sessionId, step, target));
    } catch (error) {
      if (toSidecarError(error).kind === "NOT_PAUSED") {
        try {
          this.accept(await api.state(current.sessionId));
        } catch (stateError) {
          this.failed(stateError);
        }
      } else {
        this.failed(error);
      }
    } finally {
      this.busy = false;
    }
  }

  async pause(): Promise<void> {
    const current = this.snapshot;
    if (!current || current.status !== "running" || this.busy) return;
    this.busy = true;
    try {
      this.accept(await api.pause(current.sessionId));
    } catch (error) {
      this.failed(error);
    } finally {
      this.busy = false;
    }
  }

  async stop(): Promise<void> {
    const current = this.snapshot;
    if (!current || current.status === "ended") return;
    this.busy = true;
    try {
      this.accept(await api.stop(current.sessionId));
    } catch (error) {
      this.failed(error);
    } finally {
      this.busy = false;
    }
  }

  async restart(): Promise<void> {
    const entry = this.entry;
    const tab = entry ? this.workbench.tabFor(entry) : undefined;
    if (!tab || this.busy) return;
    if (tab.kind === "SCRIPT") {
      await this.stop();
      void this.startScript(tab, "continue");
      return;
    }
    if (!tab.unit) return;
    const given = this.given.get(tab.key);
    const saved = this.workbench.getRoutineParams(tab.key);
    await this.stop();
    if (tab.kind === "TRIGGER") {
      if (given?.triggerSql) void this.start(tab, "continue", {}, undefined, given.triggerSql);
      else if (saved?.preambleSql) void this.start(tab, "continue", {}, undefined, saved.preambleSql);
      else this.requestStart(tab, "continue");
      return;
    }
    if (given) void this.start(tab, "continue", given.args, given.preambleSql);
    else if (saved?.last) void this.start(tab, "continue", saved.last, saved.preambleSql);
    else this.requestStart(tab, "continue");
  }

  // ------------------------------------------------------------ breakpoints

  toggleBreakpoint(tab: SourceTab, line: number): void {
    const statement = statementAt(tab.unit, line);
    const targetLine = statement ? statement.line : (tab.kind === "SCRIPT" ? line : 0);
    if (targetLine <= 0) return;
    const idx = tab.breakpoints.findIndex((bp) => bp.line === targetLine);
    if (idx < 0) {
      tab.breakpoints = [...tab.breakpoints, { line: targetLine, enabled: true }].sort((a, b) => a.line - b.line);
    } else {
      tab.breakpoints = tab.breakpoints.filter((_, i) => i !== idx);
    }
    this.syncTabBreakpoints(tab);
  }

  setBreakpointEnabled(tab: SourceTab, line: number, enabled: boolean): void {
    tab.breakpoints = tab.breakpoints.map((bp) => (bp.line === line ? { ...bp, enabled } : bp));
    this.syncTabBreakpoints(tab);
  }

  setBreakpointCondition(tab: SourceTab, line: number, condition: string, hitCount: number | null, logMessage?: string): void {
    const cleanCond = condition.trim() || undefined;
    const cleanHits = hitCount && hitCount > 0 ? Math.floor(hitCount) : undefined;
    const cleanLog = logMessage !== undefined ? (logMessage.trim() || undefined) : undefined;
    tab.breakpoints = tab.breakpoints.map((bp) =>
      bp.line === line
        ? { ...bp, condition: cleanCond, hitCount: cleanHits, ...(logMessage !== undefined ? { logMessage: cleanLog } : {}) }
        : bp);
    this.syncTabBreakpoints(tab);
  }

  hasWatchpoint(name: string): boolean {
    const lower = name.toLowerCase();
    return this.watchpoints.some((w) => w.toLowerCase() === lower);
  }

  async toggleWatchpoint(name: string): Promise<void> {
    const clean = name.trim();
    if (!clean) return;
    const lower = clean.toLowerCase();
    const exists = this.watchpoints.some((w) => w.toLowerCase() === lower);
    const next = exists
      ? this.watchpoints.filter((w) => w.toLowerCase() !== lower)
      : [...this.watchpoints, clean];
    this.watchpoints = next;
    if (this.live && this.snapshot) {
      try {
        this.accept(await api.setWatchpoints(this.snapshot.sessionId, next));
      } catch (error) {
        this.failed(error);
      }
    }
  }

  setTabBreakpointsEnabled(tab: SourceTab, enabled: boolean): void {
    if (tab.breakpoints.length === 0) return;
    tab.breakpoints = tab.breakpoints.map((bp) => ({ ...bp, enabled }));
    this.syncTabBreakpoints(tab);
  }

  clearTabBreakpoints(tab: SourceTab): void {
    if (tab.breakpoints.length === 0) return;
    tab.breakpoints = [];
    this.syncTabBreakpoints(tab);
  }

  setAllBreakpointsEnabled(enabled: boolean): void {
    for (const tab of this.workbench.tabs) {
      if (tab.breakpoints.length === 0) continue;
      tab.breakpoints = tab.breakpoints.map((bp) => ({ ...bp, enabled }));
      this.workbench.persistBreakpointsFor(tab.key, tab.breakpoints);
    }
    // Also update persisted breakpoints for closed tabs.
    const nextSaved: Record<string, BreakpointSpec[]> = {};
    for (const [k, list] of Object.entries(this.workbench.savedBreakpoints)) {
      nextSaved[k] = list.map((bp) => ({ ...bp, enabled }));
    }
    this.workbench.savedBreakpoints = nextSaved;
    if (this.live && this.snapshot) {
      void api.enableBreakpoints(this.snapshot.sessionId, enabled)
        .then((snap) => this.accept(snap))
        .catch((error) => this.failed(error));
    }
  }

  clearAllBreakpoints(): void {
    for (const tab of this.workbench.tabs) {
      if (tab.breakpoints.length === 0) continue;
      tab.breakpoints = [];
      const session = this.live ? this.snapshot : null;
      const unit = session ? unitOf(session, tab) : null;
      if (session && unit) void this.sendBreakpoints(session.sessionId, unit.id, tab);
    }
    this.workbench.clearAllPersistedBreakpoints();
  }

  private syncTabBreakpoints(tab: SourceTab): void {
    if (tab.kind === "SCRIPT") {
      this.workbench.persistScripts();
    } else {
      this.workbench.persistBreakpointsFor(tab.key, tab.breakpoints);
    }
    const session = this.live ? this.snapshot : null;
    if (!session) return;
    const unit = unitOf(session, tab);
    if (unit) void this.sendBreakpoints(session.sessionId, unit.id, tab);
    else if (tab.kind === "PROCEDURE" || tab.kind === "FUNCTION" || tab.kind === "TRIGGER") {
      void this.sendRoutineBreakpoints(session.sessionId, tab);
    }
  }

  private async sendRoutineBreakpoints(sessionId: string, tab: SourceTab): Promise<void> {
    if (tab.kind !== "PROCEDURE" && tab.kind !== "FUNCTION" && tab.kind !== "TRIGGER") return;
    try {
      const next = await api.setRoutineBreakpoints(
        sessionId,
        tab.database,
        tab.name,
        tab.kind,
        tab.breakpoints.map((bp) => ({ ...bp })),
      );
      this.accept(next);
    } catch (error) {
      this.failed(error);
    }
  }

  private async sendBreakpoints(sessionId: string, unit: number, tab: SourceTab): Promise<void> {
    if (this.sending) {
      this.sendAgain = true;
      return;
    }
    this.sending = true;
    try {
      do {
        this.sendAgain = false;
        await api.setBreakpoints(sessionId, unit, tab.breakpoints.map((bp) => ({ ...bp })));
      } while (this.sendAgain);
    } catch (error) {
      this.failed(error);
    } finally {
      this.sending = false;
    }
  }

  // ------------------------------------------------------------ watches, variables & options

  async evaluateWatch(expression: string): Promise<void> {
    const current = this.paused ? this.snapshot : null;
    const frame = this.activeFrame;
    if (!current || !frame) return;
    this.watchResults = { ...this.watchResults, [expression]: "loading" };
    try {
      const result = await api.evaluate(current.sessionId, expression, frame.depth);
      if (this.snapshot?.sessionId === current.sessionId) {
        this.watchResults = { ...this.watchResults, [expression]: result };
      }
    } catch (error) {
      this.watchResults = {
        ...this.watchResults,
        [expression]: { value: null, isNull: true, type: "", error: toSidecarError(error).message },
      };
    }
  }

  async refreshWatches(expressions?: string[]): Promise<void> {
    if (!this.paused) return;
    const list = expressions ?? this.workbench.activeWatches;
    if (list.length === 0) return;
    const unique = [...new Set(list)];
    await Promise.all(unique.map((expr) => this.evaluateWatch(expr)));
  }

  async setVariable(name: string, value: string | null, isNull: boolean): Promise<boolean> {
    const current = this.paused ? this.snapshot : null;
    const frame = this.activeFrame;
    if (!current || !frame) return false;
    try {
      const next = await api.setVariable(current.sessionId, name, value, isNull, frame.depth);
      this.accept(next);
      return true;
    } catch (error) {
      this.failed(error);
      return false;
    }
  }

  async setPauseOnCaughtError(enabled: boolean): Promise<void> {
    const current = this.live ? this.snapshot : null;
    if (!current) return;
    try {
      this.accept(await api.setOptions(current.sessionId, { pauseOnCaughtError: enabled }));
    } catch (error) {
      this.failed(error);
    }
  }

  // ------------------------------------------------------------ run to cursor & command gating

  /** Runs to the cursor line in ANY routine that is part of the active debug session (entry or callee!). */
  runToCursor(tab: SourceTab): Promise<void> | undefined {
    const current = this.paused ? this.snapshot : null;
    if (!current) return undefined;
    const target = unitOf(current, tab);
    return target ? this.resume("runTo", { unit: target.id, line: tab.cursor }) : undefined;
  }

  /** Moves the execution pointer to a target line without executing intervening statements (direct script mode). */
  setNextStatement(tab: SourceTab, line: number): Promise<void> | undefined {
    const current = this.paused ? this.snapshot : null;
    if (!current) return undefined;
    const target = unitOf(current, tab);
    if (!target?.isDirectScript) return undefined;
    return this.resume("setNext", { unit: target.id, line });
  }

  canSetNext(tab: SourceTab | null, line: number): boolean {
    if (!this.paused || !this.snapshot || !tab) return false;
    const target = unitOf(this.snapshot, tab);
    if (!target?.isDirectScript) return false;
    const top = this.snapshot.pause?.stack[0];
    if (!top || top.unit !== target.id) return false;
    return !!statementAt(target, line);
  }

  private inActiveSession(tab: SourceTab | null): boolean {
    return tab !== null && this.snapshot !== null && unitOf(this.snapshot, tab) !== undefined;
  }

  private hasEntryTab(): boolean {
    const entry = this.entry;
    return entry !== null && this.workbench.tabFor(entry) !== undefined;
  }

  why(command: Command, tab: SourceTab | null): string {
    if (this.busy && command !== "toggleBreakpoint" && command !== "goToDefinition") return t("debug.busy");
    const live = this.live;
    const paused = this.paused;
    const notStopped = live
      ? t(this.snapshot?.status === "starting" ? "status.debug.starting" : "status.debug.running")
      : t("debug.noSession");
    switch (command) {
      case "run":
        if (paused) return "";
        if (live) return notStopped;
        if (tab?.kind === "SCRIPT") return tab.database ? "" : t("script.noDatabase");
        return first(
          !!tab?.issue && t("debug.notDebuggable"),
          !tab?.unit && t("debug.needRoutine"),
        );
      case "pause":
        return this.snapshot?.status === "running"
          ? ""
          : (paused ? t("debug.alreadyPaused") : t("debug.notRunning"));
      case "into":
        if (paused) return "";
        if (live) return notStopped;
        if (tab?.kind === "SCRIPT") return tab.database ? "" : t("script.noDatabase");
        return first(
          !!tab?.issue && t("debug.notDebuggable"),
          !tab?.unit && t("debug.needRoutine"),
        );
      case "over":
      case "out":
        return paused ? "" : notStopped;
      case "runTo":
        return first(
          !paused && notStopped,
          !this.inActiveSession(tab) && t("debug.isolated"),
          !statementAt(tab?.unit, tab?.cursor ?? 0) && t("debug.noStatement"),
        );
      case "restart":
        return first(!this.snapshot && t("debug.noSession"), !this.hasEntryTab() && t("debug.needRoutine"));
      case "stop":
        return live ? "" : t("debug.noSession");
      case "toggleBreakpoint":
        return first(
          !(tab && (statementAt(tab.unit, tab.cursor) || tab.kind === "SCRIPT")) && t("debug.noStatement"),
        );
      case "goToDefinition":
        return "";
    }
  }

  run(command: Command, tab: SourceTab | null): void {
    if (tab && this.why(command, tab)) return;
    switch (command) {
      case "run":
        if (tab) {
          if (this.paused) void this.resume("continue");
          else this.requestStart(tab, "continue");
        }
        break;
      case "pause":
        void this.pause();
        break;
      case "into":
        if (tab) {
          if (this.paused) void this.resume("into");
          else this.requestStart(tab, "into");
        }
        break;
      case "over":
        void this.resume("over");
        break;
      case "out":
        void this.resume("out");
        break;
      case "runTo":
        if (tab) void this.runToCursor(tab);
        break;
      case "restart":
        void this.restart();
        break;
      case "stop":
        void this.stop();
        break;
      case "toggleBreakpoint":
        if (tab) this.toggleBreakpoint(tab, tab.cursor);
        break;
      case "goToDefinition":
        if (tab) void this.workbench.goToDefinition(tab);
        break;
    }
  }
}
