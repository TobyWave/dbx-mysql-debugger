<script lang="ts">
  import { t } from "../lib/i18n.svelte";
  import { Workbench, workbench as w } from "../lib/workbench.svelte";

  interface WatchRow {
    id: string;
    tabKey: string;
    routineLabel: string;
    expr: string;
  }

  let expr = $state("");
  let scope = $state<"current" | "all">("current");
  let editingId = $state<string | null>(null);
  let editExpr = $state("");

  const activeKey = $derived(w.activeWatchKey);

  function startEdit(row: WatchRow): void {
    editingId = row.id;
    editExpr = row.expr;
  }

  function commitEdit(row: WatchRow): void {
    const trimmed = editExpr.trim();
    if (trimmed && trimmed !== row.expr) {
      w.updateWatch(row.expr, trimmed, row.tabKey);
    }
    editingId = null;
  }

  function cancelEdit(): void {
    editingId = null;
  }

  const currentRows = $derived.by((): WatchRow[] => {
    if (!activeKey) return [];
    const list = w.watchesByRoutine[activeKey] ?? [];
    const parsed = Workbench.parseKey(activeKey);
    const routineLabel = parsed ? `${parsed.database}.${parsed.name}` : t("panel.watches.global");
    return list.map((item) => ({ id: `${activeKey}\u0000${item}`, tabKey: activeKey, routineLabel, expr: item }));
  });

  const allRows = $derived.by((): WatchRow[] => {
    const result: WatchRow[] = [];
    for (const [tabKey, list] of Object.entries(w.watchesByRoutine)) {
      const parsed = Workbench.parseKey(tabKey);
      const routineLabel = parsed ? `${parsed.database}.${parsed.name}` : t("panel.watches.global");
      for (const item of list) {
        result.push({ id: `${tabKey}\u0000${item}`, tabKey, routineLabel, expr: item });
      }
    }
    return result;
  });

  const rows = $derived(scope === "current" ? currentRows : allRows);

  function add(): void {
    if (!expr.trim()) return;
    w.addWatch(expr, activeKey || "*");
    expr = "";
  }

  function clearShown(): void {
    if (scope === "current") {
      if (activeKey) w.clearWatches(activeKey);
    } else {
      w.clearWatches();
    }
  }

  function refreshShown(): void {
    void w.debug.refreshWatches(rows.map((r) => r.expr));
  }

  function openRoutine(tabKey: string): void {
    const parsed = Workbench.parseKey(tabKey);
    if (parsed) void w.open(parsed.kind, parsed.database, parsed.name, "");
  }
</script>

<section class="panel">
  <div class="panel-head">
    <h2 class="panel-title">{t("panel.watches")}</h2>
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
          onclick={() => {
            scope = "all";
            if (w.debug.paused) void w.debug.refreshWatches(allRows.map((r) => r.expr));
          }}
        >{t("panel.breakpoints.scopeAll")} ({allRows.length})</button>
      </div>
    {/if}
    <span class="spacer"></span>
    <div class="watch-tools">
      {#if w.debug.paused && rows.length > 0}
        <button
          type="button"
          class="head-btn"
          title={t("action.refresh")}
          onclick={refreshShown}
        >&#x27F3;</button>
      {/if}
      {#if rows.length > 0}
        <button
          type="button"
          class="head-btn danger"
          title={t("panel.watches.clearAll")}
          onclick={clearShown}
        >✕</button>
      {/if}
    </div>
  </div>

  <div class="watch-add">
    <input
      class="watch-input"
      type="text"
      spellcheck="false"
      placeholder={t("panel.watches.placeholder")}
      bind:value={expr}
      onkeydown={(e) => {
        if (e.key === "Enter") {
          e.preventDefault();
          add();
        }
      }}
    />
    <button class="watch-btn" type="button" disabled={!expr.trim()} onclick={add}>{t("action.add")}</button>
  </div>

  {#if rows.length === 0}
    <p class="empty">{activeKey && scope === "current" && allRows.length > 0 ? t("panel.watches.noneCurrent") : t("panel.watches.none")}</p>
  {:else}
    <ul class="watches">
      {#each rows as row (row.id)}
        {@const res = w.debug.paused ? w.debug.watchResults[row.expr] : undefined}
        <li class="watch" ondblclick={() => startEdit(row)}>
          <div class="watch-top">
            {#if editingId === row.id}
              <input
                class="watch-edit"
                type="text"
                spellcheck="false"
                bind:value={editExpr}
                onkeydown={(e) => {
                  if (e.key === "Enter") { e.preventDefault(); commitEdit(row); }
                  else if (e.key === "Escape") cancelEdit();
                }}
              />
              <button type="button" class="del" title={t("action.save")} onclick={() => commitEdit(row)}>✓</button>
              <button type="button" class="del" title={t("action.cancel")} onclick={cancelEdit}>&times;</button>
            {:else}
              <span class="expr" title={`${row.expr} — ${t("panel.watches.editHint")}`}>{row.expr}</span>
              {#if scope === "all"}
                <button type="button" class="owner" title={row.routineLabel} onclick={() => openRoutine(row.tabKey)}>
                  {row.routineLabel}
                </button>
              {/if}
              <button
                type="button"
                class="del"
                title={t("action.edit")}
                aria-label={t("action.edit")}
                onclick={() => startEdit(row)}
              >✎</button>
              <button
                type="button"
                class="del"
                title={t("action.delete")}
                aria-label={t("action.delete")}
                onclick={() => w.removeWatch(row.expr, row.tabKey)}
              >&times;</button>
            {/if}
          </div>
          <div class="watch-val">
            {#if !w.debug.paused}
              <span class="muted">{t("panel.watches.pausedOnly")}</span>
            {:else if res === "loading" || res === undefined}
              <span class="muted">…</span>
            {:else if res.error}
              <span class="err" title={res.error}>{res.error}</span>
            {:else}
              <span class="val" class:null={res.isNull}>{res.isNull ? "NULL" : (res.value ?? "")}</span>
              {#if res.type && !(res.isNull && res.type.toUpperCase() === "NULL")}<span class="wtype">{res.type}</span>{/if}
            {/if}
          </div>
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

  .watch-tools {
    display: flex;
    gap: 2px;
  }

  .head-btn {
    width: 20px;
    height: 20px;
    padding: 0;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .head-btn:hover {
    background: var(--muted);
    color: var(--fg);
  }

  .head-btn.danger:hover {
    color: var(--destructive);
  }

  .watch-add {
    display: flex;
    gap: 4px;
    padding: 2px 10px 6px;
  }

  .watch-input {
    flex: 1;
    min-width: 0;
    height: 22px;
    padding: 0 6px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .watch-btn {
    flex: none;
    height: 22px;
    padding: 0 8px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-size: 11px;
  }

  .watch-btn:hover:not(:disabled) {
    background: var(--muted);
  }

  .watch-btn:disabled {
    opacity: 0.45;
  }

  .watches {
    margin: 0;
    padding: 0 0 6px;
    list-style: none;
    max-height: 180px;
    overflow-y: auto;
  }

  .watch {
    padding: 3px 6px 3px 10px;
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .watch:hover {
    background: var(--muted);
  }

  .watch-top {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .expr {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--muted-fg);
  }

  .watch-edit {
    flex: 1;
    min-width: 0;
    height: 20px;
    padding: 0 5px;
    border: 1px solid var(--primary);
    border-radius: 3px;
    background: var(--bg);
    color: var(--fg);
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .owner {
    flex: none;
    max-width: 110px;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    padding: 0 4px;
    border: 0;
    border-radius: 3px;
    background: var(--muted);
    color: var(--muted-fg);
    font-family: var(--mono);
    font-size: 10px;
  }

  .owner:hover {
    color: var(--primary);
  }

  .watch-val {
    display: flex;
    align-items: baseline;
    gap: 6px;
    padding-left: 6px;
    word-break: break-all;
  }

  .val {
    color: var(--fg);
  }

  .val.null {
    color: var(--muted-fg);
    font-style: italic;
  }

  .wtype {
    color: var(--muted-fg);
    font-size: 10.5px;
  }

  .err {
    color: var(--destructive);
    font-size: 11px;
  }

  .del {
    flex: none;
    width: 18px;
    height: 18px;
    padding: 0;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 14px;
    line-height: 1;
  }

  .del:hover {
    background: var(--border);
    color: var(--fg);
  }
</style>
