<script lang="ts">
  import { tick } from "svelte";
  import type { Action } from "svelte/action";
  import { api, type BreakpointSpec, type ScriptMode, type VariableInfo } from "../lib/api";
  import { isRoutineType, shortcutOf, statementAt } from "../lib/debug.svelte";
  import { t } from "../lib/i18n.svelte";
  import {
    checkSqlDiagnostics,
    findLocalRenameRanges,
    sameRef,
    segmentAt,
    variableOf,
    type ObjectRef,
  } from "../lib/sql";
  import { Workbench, workbench as w } from "../lib/workbench.svelte";
  import SqlCodeEditor, {
    type EditorBreakpointState,
    type EditorDiagnosticState,
    type EditorMarkerState,
    type EditorPointerPos,
    type EditorTimingState,
  } from "./SqlCodeEditor.svelte";

  const active = $derived(w.active);
  const lines = $derived(w.linesOf(active));

  function frameMatchesTab(frame: { type: string; database: string; name: string } | undefined, tab: typeof active): boolean {
    if (!frame || !tab) return false;
    if (tab.kind === "SCRIPT") return !!tab.scriptUnitName && frame.name === tab.scriptUnitName && frame.database === tab.database;
    return frame.type === tab.kind && frame.database === tab.database && frame.name === tab.name;
  }

  /** The top (innermost) stopped frame if it matches the currently shown tab. */
  const stopped = $derived.by(() => {
    const top = w.debug.paused ? w.debug.snapshot?.pause?.stack[0] : undefined;
    return top && frameMatchesTab(top, active) ? top : null;
  });

  /** The currently inspected frame (top or a parent frame clicked in CallStackPanel) if it matches this tab. */
  const inspectedFrame = $derived.by(() => {
    const frame = w.debug.activeFrame;
    return frame && frameMatchesTab(frame, active) ? frame : null;
  });

  /** Whether the currently active SCRIPT tab is actively running in a live debug session. */
  const scriptDebugging = $derived(
    active?.kind === "SCRIPT" && w.debug.live && !!active.scriptUnitName
      && !!w.debug.snapshot?.units?.some((u) => u.name === active.scriptUnitName && u.database === active.database),
  );

  // In-place edit & compile state
  let editing = $state(false);
  let editDraft = $state("");
  let saving = $state(false);
  let gotoOpen = $state(false);
  let gotoValue = $state("");
  let folded = $state(false);

  const isScriptEditable = $derived(active?.kind === "SCRIPT" && !scriptDebugging);
  const isEditable = $derived(editing || isScriptEditable);
  const editorValue = $derived(editing ? editDraft : (active?.source ?? ""));
  const editDirty = $derived(editing && active !== null && editDraft !== active.source);

  const editorSchemaTables = $derived.by(() => {
    const tables: Record<string, string[]> = {};
    const db = active?.database;
    if (!db || !w.objects) return tables;
    const cachedCols = w.tableColumnsByDb[db] ?? {};
    for (const tbl of w.objects.tables?.[db] ?? []) {
      tables[tbl.name] = cachedCols[tbl.name] ?? [];
    }
    for (const [tblName, cols] of Object.entries(cachedCols)) {
      if (!(tblName in tables)) tables[tblName] = cols;
    }
    return tables;
  });

  const editorSchemaRoutines = $derived.by(() => {
    const db = active?.database;
    if (!db || !w.objects) return [];
    return (w.objects.routines[db] ?? []).map((r) => r.name);
  });

  // Lazily fetch real table/view column metadata when entering editable mode.
  $effect(() => {
    if (isEditable && active?.database) {
      void w.ensureTableColumns(active.database);
    }
  });

  // Debounced script syntax/statement validation so script breakpoints snap cleanly to real statements.
  let scriptPrepTimer: ReturnType<typeof setTimeout> | null = null;
  function scheduleScriptPrepare(tab: typeof active): void {
    if (!tab || tab.kind !== "SCRIPT" || !tab.database || !w.connectionId) return;
    if (scriptPrepTimer) clearTimeout(scriptPrepTimer);
    const connId = w.connectionId;
    const key = tab.key;
    const db = tab.database;
    const text = tab.source;
    const name = tab.name;
    const mode = tab.scriptMode ?? w.options.scriptMode ?? "auto";
    scriptPrepTimer = setTimeout(() => {
      void api.prepareScript(connId, db, text, name, mode).then((res) => {
        const current = w.tabs.find((item) => item.key === key);
        if (!current || current.source !== text) return;
        current.unit = res.unit ?? null;
        current.issue = res.issue ?? null;
        current.resolvedScriptMode = res.resolvedScriptMode;
      }).catch(() => undefined);
    }, 400);
  }

  let fileInput: HTMLInputElement | undefined = $state();

  function exportScript(): void {
    if (!active || active.kind !== "SCRIPT") return;
    const blob = new Blob([active.source], { type: "text/sql;charset=utf-8" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = active.name.endsWith(".sql") ? active.name : `${active.name}.sql`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  async function importScriptFile(event: Event): Promise<void> {
    const input = event.currentTarget as HTMLInputElement;
    const file = input.files?.[0];
    input.value = "";
    if (!file || !active || active.kind !== "SCRIPT") return;
    const text = await file.text();
    active.source = text;
    if (file.name) active.name = file.name;
    active.unit = null;
    w.persistScripts(true);
    scheduleScriptPrepare(active);
  }

  // ------------------------------------------------------------ CM6 overlay projections

  function breakpointTitle(bp: BreakpointSpec): string {
    const parts: string[] = [t("debug.toggleBreakpoint")];
    if (!bp.enabled) parts.push("[disabled]");
    if (bp.logMessage) parts.push(`${t("panel.breakpoints.logTag")}: ${bp.logMessage}`);
    if (bp.condition) parts.push(`${t("panel.breakpoints.condition")}: ${bp.condition}`);
    if (bp.hitCount) parts.push(`${t("panel.breakpoints.hitCount")} ${bp.hitCount}`);
    return parts.join(" · ");
  }

  const editorBreakpoints = $derived.by((): EditorBreakpointState[] => {
    if (!active) return [];
    return active.breakpoints.map((bp) => {
      const stmt = statementAt(active.unit, bp.line);
      return {
        line: stmt ? stmt.line : bp.line,
        endLine: stmt ? stmt.endLine : bp.line,
        enabled: bp.enabled,
        conditional: !!bp.condition || !!bp.hitCount,
        logpoint: !!bp.logMessage,
        title: breakpointTitle(bp),
      };
    });
  });

  const editorMarker = $derived.by((): EditorMarkerState | null => {
    if (stopped?.line) return { line: stopped.line, kind: stopped.isError ? "error" : "current" };
    if (inspectedFrame?.line && !stopped) return { line: inspectedFrame.line, kind: "frame-call" };
    return null;
  });

  const editorTimings = $derived.by((): EditorTimingState[] => {
    const snap = w.debug.snapshot;
    if (!snap?.timings || !snap.units || !active || editing) return [];
    const unit = snap.units.find((u) => frameMatchesTab(u, active));
    if (!unit) return [];
    const map = new Map<number, EditorTimingState>();
    for (const item of snap.timings) {
      if (item.unit !== unit.id || item.line == null) continue;
      const existing = map.get(item.line);
      const totalMs = (existing?.totalMs ?? 0) + item.totalMs;
      const hits = (existing?.hits ?? 0) + item.hits;
      map.set(item.line, {
        line: item.line,
        totalMs,
        lastMs: item.lastMs,
        hits,
        title: `${t("panel.timings.total")}: ${totalMs} ms · ${t("panel.timings.last")}: ${item.lastMs} ms · ${t("panel.timings.hits")}: ${hits}`,
      });
    }
    return [...map.values()];
  });

  const editorDiagnostics = $derived.by((): EditorDiagnosticState[] => {
    if (!active) return [];
    const list: EditorDiagnosticState[] = [];
    if (isEditable) {
      const dbRoutines = w.objects?.routines[active.database];
      const knownProcs = dbRoutines
        ? new Set(dbRoutines.filter((r) => r.type === "PROCEDURE").map((r) => r.name.toLowerCase()))
        : null;
      list.push(...checkSqlDiagnostics(editorValue, active.ansiQuotes, knownProcs));
    }
    if (!editing && active.issue?.line) {
      list.push({ line: active.issue.line, message: active.issue.message });
    }
    return list;
  });

  const editorStatementLines = $derived(active?.unit ? active.unit.statements.map((s) => s.line) : null);

  // ------------------------------------------------------------ hover cards & context menu

  interface Spot {
    left: number;
    top: number;
    room: number;
  }

  interface MenuState extends Spot {
    ref: ObjectRef | null;
    variable: string | null;
    line: number;
    canRunTo: boolean;
    canSetNext: boolean;
    explainSql: string | null;
  }

  let hovered = $state<(Spot & { ref: ObjectRef | null; variable: string | null }) | null>(null);
  let menu = $state<MenuState | null>(null);
  let sourceBodyEl: HTMLDivElement | undefined = $state();
  let renameState = $state<{ name: string; ranges: { from: number; to: number }[]; nextName: string } | null>(null);

  function startLocalRename(): void {
    if (!active || !isEditable || !codeEditor) return;
    const offset = codeEditor.getCursorOffset();
    if (offset < 0) return;
    const found = findLocalRenameRanges(editorValue, offset, active.ansiQuotes);
    if (!found) return;
    renameState = { name: found.name, ranges: found.ranges, nextName: found.name };
  }

  function commitLocalRename(): void {
    if (!renameState || !codeEditor) return;
    const next = renameState.nextName.trim();
    if (!next || next === renameState.name || !/^[A-Za-z_][A-Za-z0-9_$]*$/.test(next)) {
      renameState = null;
      return;
    }
    codeEditor.applyRenameRanges(renameState.ranges, next);
    renameState = null;
  }
  let codeEditor: SqlCodeEditor | undefined = $state();

  const hasSavedPreamble = $derived(!!active && !!w.getRoutineParams(active.key)?.preambleSql?.trim());

  // Variable value from the inspected frame (supports top frame, caller frames, @user_vars, and trigger NEW/OLD columns).
  const watched = $derived.by((): VariableInfo | null => {
    const name = hovered?.variable;
    if (!name || !inspectedFrame) return null;
    const vars = inspectedFrame.variables ?? (stopped ? w.debug.snapshot?.pause?.variables : null) ?? [];
    return vars.find((variable) => variable.name.toLowerCase() === name) ?? null;
  });

  const ValueChars = 300;
  const ValueCardHeight = 160;

  function shownOf(variable: VariableInfo): { text: string | null; more: boolean } {
    const value = variable.value;
    if (value === null || value.length <= ValueChars) return { text: value, more: false };
    let end = ValueChars;
    if (value.charCodeAt(end) >= 0xdc00 && value.charCodeAt(end) <= 0xdfff) end -= 1;
    return { text: value.slice(0, end), more: true };
  }

  const valueCard = $derived.by(() => {
    const under = hovered;
    return under && watched ? { ...under, ...shownOf(watched), variable: watched } : null;
  });

  const definition = $derived.by(() => {
    const under = hovered;
    return under?.ref ? { ...under, ref: under.ref } : null;
  });

  function spotFromClient(clientX: number, clientY: number, height = 46): Spot {
    const pane = sourceBodyEl;
    if (!pane) return { left: 0, top: 0, room: 0 };
    const edge = pane.getBoundingClientRect();
    const under = clientY - edge.top + 14;
    return {
      left: clientX - edge.left,
      top: under + height > pane.clientHeight ? Math.max(4, clientY - edge.top - height - 6) : under,
      room: pane.clientWidth,
    };
  }

  function inside(spot: Spot, width: number): number {
    return Math.max(4, Math.min(spot.left, spot.room - width - 4));
  }

  const within: Action<HTMLElement, Spot> = (element, spot) => {
    const keep = (atSpot: Spot) => requestAnimationFrame(() => (element.style.left = `${inside(atSpot, element.offsetWidth)}px`));
    keep(spot);
    return { update: keep };
  };

  const focusInput: Action<HTMLInputElement> = (element) => {
    requestAnimationFrame(() => {
      element.focus();
      element.select();
    });
  };

  function handleHoverPos(pos: EditorPointerPos | null): void {
    if (menu || !pos || !active || editing) {
      if (hovered) hovered = null;
      return;
    }
    const seg = segmentAt(lines[pos.line - 1], pos.column);
    const ref = seg?.ref ?? null;
    const variable = ref ? null : variableOf(seg);
    if (sameRef(ref, hovered?.ref ?? null) && variable === hovered?.variable) return;
    hovered = ref || variable
      ? { ref, variable, ...spotFromClient(pos.clientX, pos.clientY, variable ? ValueCardHeight : 46) }
      : null;
  }

  function handleCtrlClick(line: number, column: number): void {
    const seg = segmentAt(lines[line - 1], column);
    if (seg?.ref) void w.open(seg.ref.kind, seg.ref.database, seg.ref.name, "");
  }

  function extractExplainableSqlAt(lineNo: number): string | null {
    if (!active || !active.database) return null;
    const stmt = statementAt(active.unit, lineNo);
    const allLines = editorValue.split("\n");
    const from = Math.max(0, (stmt ? stmt.line : lineNo) - 1);
    const to = Math.min(allLines.length, stmt ? stmt.endLine : lineNo);
    const slice = allLines.slice(from, to).join("\n").trim().replace(/;+$/, "").trim();
    return /^(?:SELECT|WITH|INSERT|UPDATE|DELETE|REPLACE)\b/i.test(slice) ? slice : null;
  }

  function handleContextMenu(pos: EditorPointerPos, event: MouseEvent): void {
    if (!active) return;
    const seg = segmentAt(lines[pos.line - 1], pos.column);
    const ref = seg?.ref ?? null;
    const variable = ref ? null : variableOf(seg);
    const canRunTo = w.debug.paused && w.debug.why("runTo", active) === "";
    const canSetNext = w.debug.canSetNext(active, pos.line);
    const explainSql = extractExplainableSqlAt(pos.line);
    if (!ref && !variable && !canRunTo && !canSetNext && !explainSql) {
      menu = null;
      return;
    }
    event.preventDefault();
    hovered = null;
    menu = {
      ref,
      variable,
      line: pos.line,
      canRunTo,
      canSetNext,
      explainSql,
      ...spotFromClient(pos.clientX, pos.clientY, 150),
    };
  }

  function explainFromMenu(sql: string): void {
    menu = null;
    if (active?.database) void w.explainSql(active.database, sql, false);
  }

  function go(ref: ObjectRef): void {
    menu = null;
    void w.open(ref.kind, ref.database, ref.name, "");
  }

  function previewRefTable(ref: ObjectRef): void {
    menu = null;
    void w.previewTable(ref.database, ref.name);
  }

  function addWatchFromMenu(name: string): void {
    menu = null;
    w.addWatch(name);
  }

  function runToFromMenu(): void {
    menu = null;
    if (active) void w.debug.runToCursor(active);
  }

  function setNextFromMenu(line: number): void {
    menu = null;
    if (active) void w.debug.setNextStatement(active, line);
  }

  // ------------------------------------------------------------ scrolling, goto & edit

  $effect(() => {
    const line = inspectedFrame?.line ?? stopped?.line;
    const tab = active?.key;
    if (!line || !tab || editing) return;
    void tick().then(() => codeEditor?.scrollToLine(line));
  });

  $effect(() => {
    const tab = active;
    void tab?.key;
    hovered = null;
    menu = null;
    folded = false;
    // Automatically enter edit mode for newly created unsaved routine templates.
    if (tab && isRoutineType(tab.kind) && tab.unit === null && tab.issue === null && tab.caption === t("tree.newUnsaved")) {
      editDraft = tab.source;
      editing = true;
    } else {
      editing = false;
    }
  });

  function applyGoto(): void {
    if (!active) return;
    const maxLines = editorValue.split("\n").length;
    const num = parseInt(gotoValue.trim(), 10);
    if (Number.isFinite(num) && num >= 1 && num <= maxLines) {
      active.cursor = num;
      active.column = -1;
      gotoOpen = false;
      gotoValue = "";
      codeEditor?.scrollToLine(num);
    }
  }

  function startEdit(): void {
    if (!active || !isRoutineType(active.kind) || w.debug.live) return;
    editDraft = active.source;
    editing = true;
    gotoOpen = false;
    hovered = null;
    menu = null;
    void tick().then(() => codeEditor?.focus());
  }

  function cancelEdit(): void {
    editing = false;
    editDraft = "";
  }

  function debugSelectedScript(initial: "continue" | "into"): void {
    if (!active || active.kind !== "SCRIPT") return;
    const sel = codeEditor?.getSelection() ?? null;
    if (!sel) {
      w.note(t("script.selectionEmptyTitle"), t("script.selectionEmptyDetail"), "warning");
      return;
    }
    void w.debug.startScript(active, initial, sel);
  }

  async function saveEdit(andDebug = false): Promise<void> {
    if (!active || saving) return;
    saving = true;
    const wasNew = active.caption === t("tree.newUnsaved");
    try {
      const ok = await w.saveTab(active, editDraft);
      if (ok) {
        if (wasNew) {
          active.caption = "";
          void w.refresh();
        }
        editing = false;
        if (andDebug && active.unit) {
          w.debug.requestStart(active, "continue");
        }
      }
    } finally {
      saving = false;
    }
  }

  function toggleFoldAll(): void {
    if (folded) {
      codeEditor?.unfoldAll();
      folded = false;
    } else {
      codeEditor?.foldAll();
      folded = true;
    }
  }

  function onWindowKeydown(event: KeyboardEvent): void {
    if (event.key === "Escape") {
      menu = null;
      if (gotoOpen) gotoOpen = false;
    }
    if (!active || w.debug.prompt || w.quickConnectPrompt) return;
    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === "g") {
      event.preventDefault();
      gotoOpen = true;
    }
  }
</script>

<svelte:window
  onkeydown={onWindowKeydown}
  onblur={() => {
    menu = null;
    hovered = null;
  }}
  onpointerdown={(event) => {
    if (!(event.target instanceof Element) || !event.target.closest(".token-menu")) menu = null;
  }}
/>

<section class="source-pane">
  {#if w.tabs.length > 0}
    <div class="tabs" role="tablist">
      {#each w.tabs as tab (tab.key)}
        {@const activeTab = tab.key === w.activeKey}
        <div
          class="tab"
          class:active={activeTab}
          role="tab"
          tabindex={activeTab ? 0 : -1}
          aria-selected={activeTab}
          onclick={() => w.activate(tab.key)}
          onkeydown={(event) => {
            if (event.key === "Enter") w.activate(tab.key);
          }}
        >
          <span class="tag {tab.kind.toLowerCase()}">{Workbench.tagOf(tab.kind)}</span>
          <span class="tab-name">{tab.name}</span>
          <button
            class="tab-close"
            type="button"
            title={t("action.dismiss")}
            aria-label={t("action.dismiss")}
            onclick={(event) => {
              event.stopPropagation();
              w.close(tab.key);
            }}
          >&times;</button>
        </div>
      {/each}
    </div>
  {/if}

  <div class="source-body" bind:this={sourceBodyEl}>
    {#if active}
      {#if active.kind === "SCRIPT" && !editing}
        <div class="edit-bar">
          <span class="edit-title">
            <span class="edit-label">{t("script.database")}:</span>
            <select
              class="control script-db"
              disabled={scriptDebugging}
              value={active.database}
              onchange={(e) => {
                if (active) {
                  active.database = e.currentTarget.value;
                  w.persistScripts(true);
                  scheduleScriptPrepare(active);
                }
              }}
            >
              {#if (w.objects?.databases.length ?? 0) === 0}
                <option value="">{t("tree.empty")}</option>
              {/if}
              {#each w.objects?.databases ?? [] as db (db)}
                <option value={db}>{db}</option>
              {/each}
            </select>
            <span class="edit-label mode-lbl">{t("script.mode")}:</span>
            <select
              class="control script-db"
              disabled={scriptDebugging}
              title={t("script.modeHint")}
              value={active.scriptMode ?? w.options.scriptMode ?? "auto"}
              onchange={(e) => {
                if (active) {
                  active.scriptMode = e.currentTarget.value as ScriptMode;
                  scheduleScriptPrepare(active);
                }
              }}
            >
              <option value="auto">{t("script.mode.auto")}</option>
              <option value="direct">{t("script.mode.direct")}</option>
              <option value="procedure">{t("script.mode.procedure")}</option>
            </select>
          </span>
          <div class="edit-actions">
            {#if !scriptDebugging}
              <input
                bind:this={fileInput}
                type="file"
                accept=".sql,.txt"
                style="display:none"
                onchange={(e) => void importScriptFile(e)}
              />
              <button class="control" type="button" onclick={() => fileInput?.click()}>{t("script.import")}</button>
              <button class="control" type="button" onclick={exportScript}>{t("script.export")}</button>
              <button class="control" type="button" title="Shift+Alt+F" onclick={() => codeEditor?.formatDocument()}>{t("source.formatSql")}</button>
              <button class="control" type="button" onclick={() => codeEditor?.openFindReplace()}>Ctrl+H</button>
              <button
                class="control primary"
                type="button"
                disabled={w.debug.live || w.debug.busy || !active.database}
                onclick={() => active && void w.debug.startScript(active, "continue")}
              >{t("script.debug")}</button>
              <button
                class="control"
                type="button"
                disabled={w.debug.live || w.debug.busy || !active.database}
                title={t("script.debugSelectionHint")}
                onclick={() => debugSelectedScript("into")}
              >{t("script.debugSelection")}</button>
              <button
                class="control"
                type="button"
                disabled={w.debug.live || w.debug.busy || !active.database}
                onclick={() => active && void w.debug.startScript(active, "into")}
              >{t("script.stepInto")}</button>
            {/if}
          </div>
        </div>
      {/if}

      {#if active.kind === "FUNCTION" && !editing}
        <div class="fn-banner" role="status">
          <span class="fn-msg">{t("source.functionBanner")}</span>
          <button
            class="control primary fn-run"
            type="button"
            disabled={w.debug.busy || w.debug.live || !active.unit}
            onclick={() => active && w.debug.requestStart(active, "into")}
          >{t("debug.into")}</button>
          <button
            class="control"
            type="button"
            disabled={w.debug.busy || w.debug.live || !active.unit}
            onclick={() => active && w.debug.openConfigPrompt(active, "continue")}
          >{t("source.runFunction")}</button>
        </div>
      {/if}

      {#if editing}
        <div class="edit-bar">
          <span class="edit-title" title={`${active.database}.${active.name}`}>
            <span class="edit-label">{t("source.editMode")}:</span>
            <strong>{active.database}.{active.name}</strong>
            {#if editDirty}<span class="dirty-dot" title="*">●</span>{/if}
          </span>
          <div class="edit-actions">
            <button class="control" type="button" title="Shift+Alt+F" onclick={() => codeEditor?.formatDocument()}>{t("source.formatSql")}</button>
            <button class="control" type="button" onclick={() => codeEditor?.openFindReplace()}>Ctrl+H</button>
            <button class="control" type="button" disabled={saving} onclick={cancelEdit}>{t("action.cancel")}</button>
            <button class="control primary" type="button" disabled={saving} onclick={() => void saveEdit(false)}>
              {saving ? t("source.saving") : t("source.compileSave")}
            </button>
            <button class="control" type="button" disabled={saving} onclick={() => void saveEdit(true)}>
              {t("source.saveAndDebug")}
            </button>
          </div>
        </div>
      {/if}

      {#if gotoOpen}
        <div class="float-bar">
          <input
            class="control goto-input"
            type="number"
            min="1"
            max={lines.length}
            use:focusInput
            placeholder={t("source.gotoPlaceholder", { max: lines.length })}
            bind:value={gotoValue}
            onkeydown={(e) => {
              if (e.key === "Enter") {
                e.preventDefault();
                applyGoto();
              }
            }}
          />
          <button class="control" type="button" onclick={applyGoto}>Go</button>
          <button class="control icon" type="button" onclick={() => (gotoOpen = false)}>&times;</button>
        </div>
      {/if}

      <div class="edit-wrap">
        <SqlCodeEditor
          bind:this={codeEditor}
          value={editorValue}
          readOnly={!isEditable}
          ansiQuotes={active.ansiQuotes}
          onchange={(next) => {
            if (editing) {
              editDraft = next;
            } else if (active?.kind === "SCRIPT") {
              active.source = next;
              active.unit = null;
              w.persistScripts();
              scheduleScriptPrepare(active);
            }
          }}
          schemaTables={editorSchemaTables}
          schemaRoutines={editorSchemaRoutines}
          breakpoints={editorBreakpoints}
          marker={editorMarker}
          timings={editorTimings}
          diagnostics={editorDiagnostics}
          statementLines={editorStatementLines}
          onToggleBreakpoint={(line) => active && w.debug.toggleBreakpoint(active, line)}
          onCursorChange={(line, col) => {
            if (active) {
              active.cursor = line;
              active.column = col;
            }
          }}
          onHoverPos={handleHoverPos}
          onCtrlClick={handleCtrlClick}
          onContextMenu={handleContextMenu}
          onOpenGoto={() => (gotoOpen = true)}
          onGoToDefinition={() => active && void w.goToDefinition(active)}
          onRenameRequest={isEditable ? startLocalRename : undefined}
          onSave={editing ? (andDebug) => void saveEdit(andDebug) : undefined}
          onRun={isScriptEditable ? (initial) => active && void w.debug.startScript(active, initial) : undefined}
        />
      </div>

      {#if renameState}
        <div class="rename-bar" role="dialog" aria-label={t("editor.rename")}>
          <span class="rename-label">{t("editor.renamePrompt", { name: renameState.name })}</span>
          <input
            class="rename-input"
            type="text"
            spellcheck="false"
            bind:value={renameState.nextName}
            onkeydown={(e) => {
              if (e.key === "Enter") { e.preventDefault(); commitLocalRename(); }
              else if (e.key === "Escape") renameState = null;
            }}
          />
          <button type="button" class="mini-act primary" onclick={commitLocalRename}>{t("action.save")}</button>
          <button type="button" class="mini-act" onclick={() => (renameState = null)}>{t("action.cancel")}</button>
        </div>
      {/if}

      {#if definition}
        <div class="token-card" role="tooltip" use:within={definition} style:top="{definition.top}px">
          <span class="tag {definition.ref.kind.toLowerCase()}">{Workbench.tagOf(definition.ref.kind)}</span>
          <span class="token-name">{definition.ref.database}.{definition.ref.name}</span>
          <span class="token-kind">{t(`tree.group.${definition.ref.kind}`)}</span>
          <span class="token-hint">{t("source.goToDefinitionHint", { shortcut: shortcutOf("goToDefinition") })}</span>
        </div>
      {:else if valueCard}
        <div class="token-card value" role="tooltip" use:within={valueCard} style:top="{valueCard.top}px">
          <span class="token-name">{valueCard.variable.name}</span>
          <span class="token-kind">{valueCard.variable.type}</span>
          <span class="token-value" class:null={valueCard.variable.value === null}>{valueCard.text ?? "NULL"}{#if valueCard.more}<span class="token-cut">…</span>{/if}</span>
          {#if valueCard.more}<span class="token-more">{t("source.valueCut")}</span>{/if}
        </div>
      {/if}

      {#if menu}
        {@const asked = menu}
        <div class="token-menu" role="menu" aria-label={t("source.code")} use:within={asked} style:top="{asked.top}px">
          {#if asked.ref}
            {@const refTarget = asked.ref}
            <button class="token-go" type="button" role="menuitem" onclick={() => go(refTarget)}>
              <span>{t("source.goToDefinition")}</span>
              <span class="token-hint">{shortcutOf("goToDefinition")}</span>
            </button>
            {#if refTarget.kind === "TABLE" || refTarget.kind === "VIEW"}
              <button class="token-go" type="button" role="menuitem" onclick={() => previewRefTable(refTarget)}>
                <span>{w.debug.paused ? t("preview.menuUncommitted") : t("preview.menu")}</span>
              </button>
            {/if}
            <button
              class="token-go"
              type="button"
              role="menuitem"
              onclick={() => { menu = null; void w.findReferences(refTarget.kind, refTarget.database, refTarget.name); }}
            >
              <span>{t("refs.find")}</span>
            </button>
          {/if}
          {#if isEditable}
            <button
              class="token-go"
              type="button"
              role="menuitem"
              onclick={() => { menu = null; startLocalRename(); }}
            >
              <span>{t("editor.rename")}</span>
            </button>
          {/if}
          {#if asked.variable}
            {@const varTarget = asked.variable}
            <button class="token-go" type="button" role="menuitem" onclick={() => addWatchFromMenu(varTarget)}>
              <span>{t("source.addWatch")}: {varTarget}</span>
            </button>
          {/if}
          {#if asked.canRunTo}
            <button class="token-go" type="button" role="menuitem" onclick={runToFromMenu}>
              <span>{t("source.runToHere")}</span>
              <span class="token-hint">{shortcutOf("runTo")}</span>
            </button>
          {/if}
          {#if asked.canSetNext}
            <button class="token-go" type="button" role="menuitem" onclick={() => setNextFromMenu(asked.line)}>
              <span>{t("source.setNextHere")}</span>
            </button>
          {/if}
          {#if asked.explainSql}
            {@const sqlToExplain = asked.explainSql}
            <button class="token-go" type="button" role="menuitem" onclick={() => explainFromMenu(sqlToExplain)}>
              <span>{t("explain.menu")}</span>
            </button>
          {/if}
        </div>
      {/if}

      <footer class="source-foot">
        <span class="foot-name" title={`${active.database}.${active.name}`}>{active.database}.{active.name}</span>
        {#if editorDiagnostics.length > 0}
          <span class="attention" title={editorDiagnostics[0].message}>
            ⚠ L{editorDiagnostics[0].line}: {editorDiagnostics[0].message}
          </span>
        {:else if editing}
          <span class="edit-hint" title={t("source.editShortcuts")}>{t("source.editShortcuts")}</span>
        {:else if active.issue}
          <span class="attention">{t("debug.notDebuggableDetail", { message: active.issue.message })}</span>
        {:else if active.caption}
          <span class="muted foot-caption">{active.caption}</span>
        {/if}
        <span class="spacer"></span>
        {#if (active.kind === "TABLE" || active.kind === "VIEW") && !editing}
          <button
            class="foot-btn"
            type="button"
            onclick={() => active && void w.previewTable(active.database, active.name)}
          >{w.debug.paused ? t("preview.menuUncommitted") : t("preview.menu")}</button>
        {/if}
        <button class="foot-btn" type="button" onclick={toggleFoldAll}>
          {folded ? t("source.unfoldAll") : t("source.foldAll")}
        </button>
        <button class="foot-btn" type="button" title="Ctrl+F" onclick={() => codeEditor?.openFindReplace()}>Ctrl+F</button>
        <button class="foot-btn" type="button" title="Ctrl+G" onclick={() => (gotoOpen = !gotoOpen)}>Ctrl+G</button>
        {#if isRoutineType(active.kind) && !editing}
          <button
            class="foot-btn"
            class:has-dot={hasSavedPreamble}
            type="button"
            disabled={w.debug.live || !active.unit}
            title={t("tree.menu.configParams")}
            onclick={() => active && w.debug.openConfigPrompt(active, "continue")}
          >{t("source.paramsConfig")}</button>
          <button
            class="foot-btn"
            type="button"
            disabled={w.debug.live}
            title={w.debug.live ? t("source.editDisabledLive") : t("source.editMode")}
            onclick={startEdit}
          >{t("source.editMode")}</button>
        {/if}
      </footer>
    {:else}
      <div class="placeholder">
        <p>{t("source.empty")}</p>
        <p class="muted">{t("source.hint")}</p>
      </div>
    {/if}
  </div>
</section>

<style>
  .source-pane {
    flex: 1;
    min-width: 0;
    min-height: 0;
    display: flex;
    flex-direction: column;
    background: var(--bg);
  }

  .tabs {
    flex: none;
    display: flex;
    min-height: 32px;
    overflow-x: auto;
    border-bottom: var(--line);
    background: var(--card);
  }

  .tab {
    flex: none;
    display: flex;
    align-items: center;
    gap: 6px;
    max-width: 220px;
    padding: 0 6px 0 10px;
    border-right: var(--line);
    color: var(--muted-fg);
    cursor: pointer;
    user-select: none;
  }

  .tab:hover {
    background: var(--muted);
  }

  .tab.active {
    background: var(--bg);
    color: var(--fg);
    box-shadow: inset 0 2px 0 var(--primary);
  }

  .tab-name {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: var(--mono);
    font-size: 12px;
  }

  .tab-close {
    flex: none;
    width: 18px;
    height: 18px;
    padding: 0;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 15px;
    line-height: 1;
  }

  .tab-close:hover {
    background: var(--border);
    color: var(--fg);
  }

  .source-body {
    position: relative;
    flex: 1;
    min-height: 0;
    display: flex;
    flex-direction: column;
  }

  .fn-banner {
    flex: none;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 5px 10px;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--warning) 10%, var(--bg));
    font-size: 12px;
  }

  .fn-msg {
    flex: 1;
    min-width: 180px;
    color: var(--fg);
  }

  .fn-run {
    color: var(--primary-fg);
    background: var(--primary);
    border-color: var(--primary);
  }

  .float-bar {
    position: absolute;
    top: 8px;
    right: 16px;
    z-index: 6;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 5px 8px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 8px 22px color-mix(in srgb, #000 18%, transparent);
  }

  .goto-input {
    width: 140px;
    font-family: var(--mono);
  }

  .edit-bar {
    flex: none;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px 10px;
    padding: 6px 10px;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--primary) 8%, var(--card));
    font-size: 12px;
    min-width: 0;
  }

  .edit-title {
    flex: 1 1 140px;
    min-width: 0;
    display: flex;
    align-items: center;
    gap: 5px;
    overflow: hidden;
  }

  .edit-label {
    flex: none;
    white-space: nowrap;
    color: var(--muted-fg);
  }

  .mode-lbl {
    margin-left: 6px;
  }

  .edit-title strong {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: var(--mono);
  }

  .edit-actions {
    flex: none;
    display: inline-flex;
    align-items: center;
    gap: 6px;
    margin-left: auto;
  }

  .dirty-dot {
    flex: none;
    margin-left: 2px;
    color: var(--warning);
    font-size: 10px;
    line-height: 1;
  }

  .edit-hint {
    min-width: 0;
    color: var(--muted-fg);
    font-family: var(--font);
    font-size: 11px;
    white-space: nowrap;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .edit-bar .primary {
    color: var(--primary-fg);
    background: var(--primary);
    border-color: var(--primary);
  }

  .script-db {
    height: 22px;
    font-size: 11.5px;
    padding: 0 6px;
  }

  .edit-wrap {
    flex: 1;
    min-height: 0;
    display: flex;
    overflow: hidden;
    background: var(--bg);
  }

  .token-card,
  .token-menu {
    position: absolute;
    z-index: 10;
    white-space: nowrap;
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .token-menu {
    z-index: 12;
    display: flex;
    flex-direction: column;
    padding: 4px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 8px 22px color-mix(in srgb, #000 18%, transparent);
  }

  .token-card {
    display: flex;
    align-items: center;
    gap: 6px;
    max-width: calc(100% - 8px);
    padding: 4px 8px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 6px 18px color-mix(in srgb, #000 16%, transparent);
    pointer-events: none;
  }

  .token-name {
    color: var(--fg);
  }

  .token-kind,
  .token-hint,
  .token-more,
  .token-cut {
    color: var(--muted-fg);
    font-family: var(--font);
  }

  .token-card.value {
    display: grid;
    grid-template-columns: max-content max-content minmax(0, 1fr);
    align-items: baseline;
    gap: 0 8px;
    width: max-content;
    max-width: min(524px, calc(100% - 8px));
    white-space: normal;
  }

  .token-value {
    color: var(--fg);
    white-space: pre-wrap;
    word-break: break-all;
  }

  .token-value.null {
    color: var(--muted-fg);
    font-style: italic;
  }

  .token-more {
    grid-column: 1 / -1;
  }

  .token-go {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 14px;
    padding: 4px 8px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--fg);
    font-family: var(--font);
    font-size: 12px;
    text-align: left;
  }

  .token-go:hover {
    background: var(--muted);
  }

  .source-foot {
    flex: none;
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
    overflow: hidden;
    padding: 3px 10px;
    border-top: var(--line);
    background: var(--card);
    color: var(--muted-fg);
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .foot-name,
  .foot-caption {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .foot-name {
    flex: 0 1 auto;
  }

  .source-foot .attention {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--warning);
  }

  .foot-btn {
    flex: none;
    white-space: nowrap;
    height: 20px;
    padding: 0 6px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg);
    color: var(--fg);
    font-family: var(--font);
    font-size: 11px;
  }

  .foot-btn:hover:not(:disabled) {
    background: var(--muted);
  }

  .foot-btn:disabled {
    opacity: 0.45;
    cursor: not-allowed;
  }

  .foot-btn.has-dot::after {
    content: "";
    display: inline-block;
    width: 6px;
    height: 6px;
    margin-left: 4px;
    border-radius: 50%;
    background: var(--primary);
    vertical-align: middle;
  }

  .placeholder {
    margin: auto;
    display: grid;
    gap: 6px;
    max-width: 420px;
    padding: 24px;
    text-align: center;
    color: var(--muted-fg);
  }

  .placeholder p:first-child {
    color: var(--fg);
  }

  .rename-bar {
    position: absolute;
    top: 42px;
    right: 16px;
    z-index: 25;
    display: flex;
    align-items: center;
    gap: 6px;
    padding: 6px 8px;
    border: var(--line);
    border-radius: 6px;
    background: var(--card);
    box-shadow: 0 8px 24px color-mix(in srgb, #000 22%, transparent);
    font-size: 12px;
  }

  .rename-label {
    color: var(--muted-fg);
    white-space: nowrap;
  }

  .rename-input {
    width: 140px;
    height: 22px;
    padding: 0 6px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-family: var(--mono);
    font-size: 12px;
  }

  .mini-act {
    height: 22px;
    padding: 0 8px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-size: 11.5px;
  }

  .mini-act.primary {
    border-color: var(--primary);
    background: var(--primary);
    color: var(--primary-fg);
  }
</style>
