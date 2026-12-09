<script lang="ts">
  import type { BreakpointSpec, ObjectKind } from "../lib/api";
  import { t } from "../lib/i18n.svelte";
  import { Workbench, workbench as w, type SourceTab } from "../lib/workbench.svelte";

  interface BpRow {
    key: string;
    tabKey: string;
    database: string;
    name: string;
    kind: ObjectKind;
    tab: SourceTab | null;
    bp: BreakpointSpec;
  }

  /** Default to showing only the active tab's breakpoints; user can toggle to "all" when needed. */
  let scope = $state<"current" | "all">("current");

  const allRows = $derived.by((): BpRow[] => {
    const byTabKey = new Map<string, BpRow[]>();
    for (const tab of w.tabs) {
      if (tab.breakpoints.length === 0) continue;
      byTabKey.set(tab.key, tab.breakpoints.map((bp) => ({
        key: `${tab.key}\u0000${bp.line}`,
        tabKey: tab.key,
        database: tab.database,
        name: tab.name,
        kind: tab.kind,
        tab,
        bp,
      })));
    }
    for (const [tabKey, list] of Object.entries(w.savedBreakpoints)) {
      if (byTabKey.has(tabKey) || list.length === 0) continue;
      const parsed = Workbench.parseKey(tabKey);
      if (!parsed) continue;
      byTabKey.set(tabKey, list.map((bp) => ({
        key: `${tabKey}\u0000${bp.line}`,
        tabKey,
        database: parsed.database,
        name: parsed.name,
        kind: parsed.kind,
        tab: null,
        bp,
      })));
    }
    return [...byTabKey.values()].flat();
  });

  const currentRows = $derived.by((): BpRow[] => {
    const active = w.active;
    if (!active) return [];
    return active.breakpoints.map((bp) => ({
      key: `${active.key}\u0000${bp.line}`,
      tabKey: active.key,
      database: active.database,
      name: active.name,
      kind: active.kind,
      tab: active,
      bp,
    }));
  });

  const rows = $derived(scope === "current" ? currentRows : allRows);

  const liveHitsByKey = $derived.by(() => {
    const map = new Map<string, number>();
    const snap = w.debug.snapshot;
    if (!snap || !snap.units) return map;
    const byId = new Map(snap.units.map((u) => [u.id, u]));
    for (const bp of snap.breakpoints) {
      if (bp.line == null || !bp.currentHits) continue;
      const unit = byId.get(bp.unit);
      if (!unit) continue;
      const key = `${unit.type}:${unit.database}.${unit.name}\u0000${bp.line}`;
      map.set(key, bp.currentHits);
    }
    return map;
  });

  function currentHitsFor(row: BpRow): number {
    return liveHitsByKey.get(`${row.kind}:${row.database}.${row.name}\u0000${row.bp.line}`) ?? 0;
  }

  let editingKey = $state<string | null>(null);
  let editCondition = $state("");
  let editHitCount = $state("");
  let editLogMessage = $state("");

  async function show(row: BpRow): Promise<void> {
    const tab = row.tab ?? (await w.open(row.kind, row.database, row.name, ""));
    if (!tab) return;
    w.activate(tab.key);
    tab.cursor = row.bp.line;
    tab.column = -1;
  }

  async function toggleEnabled(row: BpRow, enabled: boolean): Promise<void> {
    if (row.tab) {
      w.debug.setBreakpointEnabled(row.tab, row.bp.line, enabled);
    } else {
      const next = (w.savedBreakpoints[row.tabKey] ?? []).map((b) =>
        b.line === row.bp.line ? { ...b, enabled } : b);
      w.persistBreakpointsFor(row.tabKey, next);
    }
  }

  async function remove(row: BpRow): Promise<void> {
    if (row.tab) {
      w.debug.toggleBreakpoint(row.tab, row.bp.line);
    } else {
      const next = (w.savedBreakpoints[row.tabKey] ?? []).filter((b) => b.line !== row.bp.line);
      w.persistBreakpointsFor(row.tabKey, next);
    }
  }

  function enableShown(enabled: boolean): void {
    if (scope === "current") {
      if (w.active) w.debug.setTabBreakpointsEnabled(w.active, enabled);
    } else {
      w.debug.setAllBreakpointsEnabled(enabled);
    }
  }

  function clearShown(): void {
    if (scope === "current") {
      if (w.active) w.debug.clearTabBreakpoints(w.active);
    } else {
      w.debug.clearAllBreakpoints();
    }
  }

  function startEditCond(row: BpRow): void {
    editingKey = row.key;
    editCondition = row.bp.condition ?? "";
    editHitCount = row.bp.hitCount ? String(row.bp.hitCount) : "";
    editLogMessage = row.bp.logMessage ?? "";
  }

  function saveCond(row: BpRow): void {
    const hits = editHitCount.trim() ? parseInt(editHitCount.trim(), 10) : null;
    const validHits = hits && Number.isFinite(hits) && hits > 0 ? hits : null;
    if (row.tab) {
      w.debug.setBreakpointCondition(row.tab, row.bp.line, editCondition, validHits, editLogMessage);
    } else {
      const next = (w.savedBreakpoints[row.tabKey] ?? []).map((b) =>
        b.line === row.bp.line
          ? {
            ...b,
            condition: editCondition.trim() || undefined,
            hitCount: validHits ?? undefined,
            logMessage: editLogMessage.trim() || undefined,
          }
          : b);
      w.persistBreakpointsFor(row.tabKey, next);
    }
    editingKey = null;
  }
</script>

<section class="panel">
  <div class="panel-head">
    <h2 class="panel-title">{t("panel.breakpoints")}</h2>
    {#if allRows.length > 0}
      <div class="scope-switch" role="tablist">
        <button
          type="button"
          role="tab"
          class="scope-btn"
          class:active={scope === "current"}
          aria-selected={scope === "current"}
          onclick={() => (scope = "current")}
        >{t("panel.breakpoints.scopeCurrent")} ({currentRows.length})</button>
        <button
          type="button"
          role="tab"
          class="scope-btn"
          class:active={scope === "all"}
          aria-selected={scope === "all"}
          onclick={() => (scope = "all")}
        >{t("panel.breakpoints.scopeAll")} ({allRows.length})</button>
      </div>
    {/if}
    <span class="spacer"></span>
    {#if rows.length > 0}
      <div class="bp-tools">
        <button type="button" class="tool-btn" title={t("panel.breakpoints.enableAll")} onclick={() => enableShown(true)}>●</button>
        <button type="button" class="tool-btn" title={t("panel.breakpoints.disableAll")} onclick={() => enableShown(false)}>○</button>
        <button type="button" class="tool-btn danger" title={t("panel.breakpoints.clearAll")} onclick={clearShown}>✕</button>
      </div>
    {/if}
  </div>

  {#if rows.length === 0}
    <p class="empty">{w.active && scope === "current" && allRows.length > 0 ? t("panel.breakpoints.noneCurrent") : t("panel.breakpoints.none")}</p>
  {:else}
    <ul class="breakpoints">
      {#each rows as row (row.key)}
        {@const hits = currentHitsFor(row)}
        <li class="bp-item" class:disabled={!row.bp.enabled}>
          <div class="breakpoint">
            <input
              type="checkbox"
              class="bp-chk"
              checked={row.bp.enabled}
              onchange={(e) => void toggleEnabled(row, e.currentTarget.checked)}
            />
            <button class="goto" type="button" onclick={() => void show(row)}>
              <span class="dot" class:disabled={!row.bp.enabled} class:cond={!!row.bp.condition || !!row.bp.hitCount} class:log={!!row.bp.logMessage} aria-hidden="true"></span>
              {#if scope === "all"}
                <span class="routine">{row.database}.{row.name}</span>
                <span class="muted">{t("panel.callStack.line", { line: row.bp.line })}</span>
              {:else}
                <span class="line-only">{t("panel.callStack.line", { line: row.bp.line })}</span>
                <span class="muted routine-sub">{row.name}</span>
              {/if}
            </button>
            <button
              class="act"
              type="button"
              title={t("panel.breakpoints.editCondition")}
              onclick={() => (editingKey === row.key ? (editingKey = null) : startEditCond(row))}
            >?</button>
            <button
              class="remove"
              type="button"
              title={t("debug.toggleBreakpoint")}
              aria-label={t("debug.toggleBreakpoint")}
              onclick={() => void remove(row)}
            >&times;</button>
          </div>

          {#if row.bp.condition || row.bp.hitCount || row.bp.logMessage || hits > 0}
            <div class="cond-tag">
              {#if row.bp.logMessage}<span class="log-badge">{t("panel.breakpoints.logTag")}: {row.bp.logMessage}</span>{/if}
              {#if row.bp.condition}<span>if {row.bp.condition}</span>{/if}
              {#if row.bp.hitCount}<span>hit ≥ {row.bp.hitCount}</span>{/if}
              {#if hits > 0}<span class="hit-badge" title={t("panel.breakpoints.hits", { count: hits })}>×{hits}</span>{/if}
            </div>
          {/if}

          {#if editingKey === row.key}
            <div class="cond-editor">
              <input
                class="cond-input"
                type="text"
                spellcheck="false"
                placeholder={t("panel.breakpoints.conditionPlaceholder")}
                bind:value={editCondition}
                onkeydown={(e) => {
                  if (e.key === "Enter") { e.preventDefault(); saveCond(row); }
                  else if (e.key === "Escape") editingKey = null;
                }}
              />
              <input
                class="cond-input"
                type="text"
                spellcheck="false"
                placeholder={t("panel.breakpoints.logPlaceholder")}
                bind:value={editLogMessage}
                onkeydown={(e) => {
                  if (e.key === "Enter") { e.preventDefault(); saveCond(row); }
                  else if (e.key === "Escape") editingKey = null;
                }}
              />
              <div class="cond-row">
                <label class="hit-label">
                  {t("panel.breakpoints.hitCount")}
                  <input
                    class="hit-input"
                    type="number"
                    min="1"
                    bind:value={editHitCount}
                    onkeydown={(e) => { if (e.key === "Enter") { e.preventDefault(); saveCond(row); } }}
                  />
                </label>
                <span class="spacer"></span>
                <button type="button" class="mini" onclick={() => (editingKey = null)}>{t("action.cancel")}</button>
                <button type="button" class="mini primary" onclick={() => saveCond(row)}>{t("action.save")}</button>
              </div>
            </div>
          {/if}
        </li>
      {/each}
    </ul>
  {/if}
</section>

<style>
  .panel-head {
    display: flex;
    align-items: center;
    gap: 6px;
    padding-right: 6px;
  }

  .scope-switch {
    display: inline-flex;
    align-items: center;
    padding: 1px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
  }

  .scope-btn {
    height: 17px;
    padding: 0 6px;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 10.5px;
    line-height: 1;
  }

  .scope-btn:hover {
    color: var(--fg);
  }

  .scope-btn.active {
    background: var(--muted);
    color: var(--fg);
    font-weight: 600;
  }

  .bp-tools {
    display: flex;
    gap: 2px;
  }

  .tool-btn {
    width: 20px;
    height: 20px;
    padding: 0;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .tool-btn:hover {
    background: var(--muted);
    color: var(--fg);
  }

  .tool-btn.danger:hover {
    color: var(--destructive);
  }

  .breakpoints {
    margin: 0;
    padding: 0 0 6px;
    list-style: none;
  }

  .bp-item.disabled .routine,
  .bp-item.disabled .line-only {
    opacity: 0.55;
    text-decoration: line-through;
  }

  .breakpoint {
    display: flex;
    align-items: center;
    padding: 0 6px 0 8px;
  }

  .breakpoint:hover {
    background: var(--muted);
  }

  .bp-chk {
    flex: none;
    margin: 0 4px 0 0;
    accent-color: var(--primary);
  }

  .goto {
    flex: 1;
    min-width: 0;
    display: flex;
    align-items: baseline;
    gap: 6px;
    padding: 3px 0;
    border: 0;
    background: transparent;
    text-align: left;
    font-size: 12px;
  }

  .dot {
    flex: none;
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--destructive);
  }

  .dot.log {
    border-radius: 2px;
    transform: rotate(45deg);
    background: var(--warning);
  }

  .log-badge {
    color: var(--warning);
    font-weight: 600;
  }

  .dot.disabled {
    background: transparent;
    border: 1.5px solid var(--destructive);
    opacity: 0.6;
  }

  .dot.cond {
    box-shadow: 0 0 0 1.5px var(--warning);
  }

  .line-only {
    flex: none;
    font-family: var(--mono);
    font-weight: 500;
    color: var(--fg);
  }

  .routine,
  .routine-sub {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: var(--mono);
  }

  .routine-sub {
    font-size: 11px;
  }

  .act,
  .remove {
    flex: none;
    width: 20px;
    height: 20px;
    padding: 0;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 13px;
    line-height: 1;
  }

  .remove {
    font-size: 15px;
  }

  .act:hover,
  .remove:hover {
    background: var(--border);
    color: var(--fg);
  }

  .cond-tag {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 6px;
    padding: 0 10px 4px 32px;
    color: var(--warning);
    font-family: var(--mono);
    font-size: 11px;
  }

  .hit-badge {
    padding: 0 5px;
    border-radius: 999px;
    background: color-mix(in srgb, var(--primary) 16%, transparent);
    color: var(--primary);
    font-weight: 600;
    font-size: 10.5px;
  }

  .cond-editor {
    display: flex;
    flex-direction: column;
    gap: 5px;
    margin: 2px 8px 6px 26px;
    padding: 6px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
  }

  .cond-input {
    width: 100%;
    height: 22px;
    padding: 0 6px;
    border: var(--line);
    border-radius: 3px;
    background: var(--card);
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .cond-row {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .hit-label {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    font-size: 11px;
    color: var(--muted-fg);
  }

  .hit-input {
    width: 48px;
    height: 20px;
    padding: 0 4px;
    border: var(--line);
    border-radius: 3px;
    background: var(--card);
    font-family: var(--mono);
    font-size: 11px;
  }

  .mini {
    height: 20px;
    padding: 0 7px;
    border: var(--line);
    border-radius: 3px;
    background: var(--card);
    font-size: 11px;
  }

  .mini.primary {
    background: var(--primary);
    color: var(--primary-fg);
    border-color: var(--primary);
  }
</style>
