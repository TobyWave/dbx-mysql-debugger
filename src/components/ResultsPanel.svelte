<script lang="ts">
  import type { TableInfo } from "../lib/api";
  import { copyText } from "../lib/host";
  import { headingFor, reasonFor, t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";
  import DataViewerDialog from "./DataViewerDialog.svelte";

  let { embedded = false }: { embedded?: boolean } = $props();

  const result = $derived(w.debug.snapshot?.result ?? null);
  const liveResults = $derived(result ? [] : (w.debug.snapshot?.liveResults ?? []));
  const traceLogs = $derived(w.debug.snapshot?.traceLogs ?? []);
  const displayResults = $derived(result ? result.results : liveResults);
  const isLiveStream = $derived(!result && liveResults.length > 0);

  interface TimingRow {
    key: string;
    unitId: number;
    type: "PROCEDURE" | "FUNCTION" | "TRIGGER" | "EVENT";
    database: string;
    name: string;
    displayName: string;
    line: number | null;
    endLine: number | null;
    sql: string | null;
    hits: number;
    lastMs: number;
    totalMs: number;
  }

  function extractStatementSql(source: string | undefined, line: number | null, endLine: number | null): string | null {
    if (!source || !line) return null;
    const allLines = source.split("\n");
    const from = Math.max(0, line - 1);
    const to = Math.min(allLines.length, (endLine ?? line));
    const slice = allLines.slice(from, to).join("\n").trim().replace(/;+$/, "").trim();
    if (/^(?:SELECT|WITH|INSERT|UPDATE|DELETE|REPLACE)\b/i.test(slice)) return slice;
    return null;
  }

  const timingRows = $derived.by((): TimingRow[] => {
    const snap = w.debug.snapshot;
    if (!snap?.timings || !snap.units || snap.timings.length === 0) return [];
    const byId = new Map(snap.units.map((u) => [u.id, u]));
    return snap.timings
      .map((item) => {
        const unit = byId.get(item.unit);
        const tab = unit ? w.tabFor(unit) : undefined;
        const stmt = unit?.statements.find((s) => s.id === item.statementId);
        const sql = extractStatementSql(unit?.source ?? tab?.source, item.line, stmt?.endLine ?? item.line);
        return {
          key: `${item.unit}:${item.statementId}`,
          unitId: item.unit,
          type: unit?.type ?? "PROCEDURE",
          database: unit?.database ?? "",
          name: unit?.name ?? `#${item.unit}`,
          displayName: tab ? (tab.kind === "SCRIPT" ? tab.name : `${tab.database}.${tab.name}`) : (unit ? `${unit.database}.${unit.name}` : `#${item.unit}`),
          line: item.line,
          endLine: stmt?.endLine ?? item.line,
          sql,
          hits: item.hits,
          lastMs: item.lastMs,
          totalMs: item.totalMs,
        };
      })
      .sort((a, b) => b.totalMs - a.totalMs || b.hits - a.hits);
  });

  const maxTimingMs = $derived(timingRows.reduce((m, r) => Math.max(m, r.totalMs), 1));

  const verdict = $derived.by(() => {
    if (!result) return null;
    const outcome = t(`debug.outcome.${result.outcome}`);
    const said = result.reason ? reasonFor(result.reason) : null;
    const detail = said
      ?? (result.outcome === "failed"
        ? `${result.message ?? ""}${result.errorCode === null ? "" : ` (${result.errorCode}${result.sqlState ? ` ${result.sqlState}` : ""})`}`
        : result.outcome === "notStarted" && result.errorKind
          ? `${headingFor(result.errorKind)} ${result.message ?? ""}`
          : (result.message ?? ""));
    return { outcome, detail: detail.trim(), tone: result.outcome };
  });

  /** Active tab inside the results dock: "outputs", "set-0", ..., or "timings" */
  let activeTab = $state("outputs");
  let copiedKey = $state("");
  let rowFilter = $state("");
  let sortCol = $state<number | null>(null);
  let sortDir = $state<"asc" | "desc">("asc");
  let cellViewer = $state<{ title: string; value: string | null } | null>(null);

  $effect(() => {
    if (result) {
      if (result.results.length > 0 && result.outputs.length === 0) activeTab = "set-0";
      else if (result.outputs.length > 0) activeTab = "outputs";
      else if (timingRows.length > 0) activeTab = "timings";
      else activeTab = "summary";
      sortCol = null;
      rowFilter = "";
    } else if (liveResults.length > 0 && !activeTab.startsWith("set-") && activeTab !== "timings" && activeTab !== "trace") {
      activeTab = "set-0";
    } else if (traceLogs.length > 0 && !result && liveResults.length === 0 && activeTab !== "timings") {
      activeTab = "trace";
    }
  });

  const activeTable = $derived.by((): TableInfo | null => {
    if (!activeTab.startsWith("set-")) return null;
    const idx = Number(activeTab.slice(4));
    return displayResults[idx] ?? null;
  });

  const displayedRows = $derived.by(() => {
    const tbl = activeTable;
    if (!tbl) return [];
    const q = rowFilter.trim().toLowerCase();
    let list = q
      ? tbl.rows.filter((row) => row.some((cell) => (cell ?? "null").toLowerCase().includes(q)))
      : tbl.rows;
    if (sortCol !== null && sortCol >= 0 && sortCol < tbl.columns.length) {
      const col = sortCol;
      const mult = sortDir === "asc" ? 1 : -1;
      list = [...list].sort((a, b) => {
        const av = a[col];
        const bv = b[col];
        if (av === null && bv === null) return 0;
        if (av === null) return -1 * mult;
        if (bv === null) return 1 * mult;
        const an = Number(av);
        const bn = Number(bv);
        if (av !== "" && bv !== "" && !Number.isNaN(an) && !Number.isNaN(bn)) {
          return (an - bn) * mult;
        }
        return av.localeCompare(bv) * mult;
      });
    }
    return list;
  });

  function toggleSort(colIdx: number): void {
    if (sortCol === colIdx) {
      if (sortDir === "asc") sortDir = "desc";
      else sortCol = null;
    } else {
      sortCol = colIdx;
      sortDir = "asc";
    }
  }

  function downloadText(filename: string, content: string, mime: string): void {
    const blob = new Blob([content], { type: mime });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = filename;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  }

  function csvEscape(cell: string | null): string {
    if (cell === null) return "";
    if (/[",\r\n]/.test(cell)) return `"${cell.replaceAll('"', '""')}"`;
    return cell;
  }

  function sqlValueLiteral(cell: string | null): string {
    if (cell === null) return "NULL";
    if (/^-?\d+(?:\.\d+)?$/.test(cell)) return cell;
    return `'${cell.replaceAll("\\", "\\\\").replaceAll("'", "''")}'`;
  }

  async function copyTableTsv(table: TableInfo, key: string): Promise<void> {
    const header = table.columns.join("\t");
    const body = displayedRows.map((row) => row.map((cell) => (cell ?? "NULL").replaceAll("\t", " ").replaceAll("\n", " ")).join("\t"));
    if (await copyText([header, ...body].join("\n"))) {
      copiedKey = key;
      setTimeout(() => { if (copiedKey === key) copiedKey = ""; }, 1500);
    }
  }

  function exportCsv(table: TableInfo): void {
    const header = table.columns.map(csvEscape).join(",");
    const body = displayedRows.map((row) => row.map(csvEscape).join(","));
    downloadText(`result-${activeTab}.csv`, [header, ...body].join("\r\n"), "text/csv;charset=utf-8");
  }

  function exportJson(table: TableInfo): void {
    const objs = displayedRows.map((row) => {
      const rec: Record<string, string | null> = {};
      table.columns.forEach((col, idx) => { rec[col] = row[idx] ?? null; });
      return rec;
    });
    downloadText(`result-${activeTab}.json`, JSON.stringify(objs, null, 2), "application/json;charset=utf-8");
  }

  async function copySqlInsert(table: TableInfo): Promise<void> {
    const cols = table.columns.map((c) => `\`${c.replaceAll("`", "``")}\``).join(", ");
    const stmts = displayedRows.map((row) =>
      `INSERT INTO \`result_table\` (${cols}) VALUES (${row.map(sqlValueLiteral).join(", ")});`,
    );
    if (await copyText(stmts.join("\n"))) {
      copiedKey = "insert";
      setTimeout(() => { if (copiedKey === "insert") copiedKey = ""; }, 1500);
    }
  }

  function startResize(event: PointerEvent): void {
    event.preventDefault();
    const startY = event.clientY;
    const startHeight = w.layout.resultsHeight;
    const onMove = (e: PointerEvent) => {
      const next = Math.max(110, Math.min(520, startHeight - (e.clientY - startY)));
      w.updateLayout({ resultsHeight: next, resultsOpen: true });
    };
    const onUp = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
    };
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
  }
</script>

<section class="results-dock" class:embedded class:open={embedded || w.layout.resultsOpen}>
  {#if !embedded && w.layout.resultsOpen}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div class="resizer-h" onpointerdown={startResize}></div>
  {/if}

  <header class="dock-head">
    {#if !embedded}
      <button
        type="button"
        class="dock-toggle"
        title={t("panel.results.toggle")}
        onclick={() => w.updateLayout({ resultsOpen: !w.layout.resultsOpen })}
      >
        <span class="arrow">{w.layout.resultsOpen ? "▾" : "▸"}</span>
        <span class="dock-title">{t("panel.results")}</span>
      </button>
    {/if}

    {#if verdict && result}
      <span class="pill {verdict.tone}">{verdict.outcome}</span>
      {#if result.rolledBack}
        <span class="pill rollback">{t("debug.rolledBack")}</span>
      {/if}
      {#if typeof result.elapsedMs === "number" && result.elapsedMs > 0}
        <span class="meta">{t("debug.elapsed", { ms: result.elapsedMs })}</span>
      {/if}
    {:else if isLiveStream}
      <span class="pill live">{t("panel.results.liveTag")}</span>
    {/if}

    {#if (result && (result.outputs.length > 0 || result.results.length > 0)) || liveResults.length > 0 || timingRows.length > 0 || traceLogs.length > 0}
      <div class="dock-tabs" role="tablist">
        {#if result && result.outputs.length > 0}
          <button
            type="button"
            role="tab"
            class="dock-tab"
            class:active={activeTab === "outputs"}
            aria-selected={activeTab === "outputs"}
            onclick={() => { activeTab = "outputs"; w.updateLayout({ resultsOpen: true }); }}
          >{t("panel.outputs")} ({result.outputs.length})</button>
        {/if}
        {#each displayResults as table, idx (idx)}
          <button
            type="button"
            role="tab"
            class="dock-tab"
            class:active={activeTab === `set-${idx}`}
            aria-selected={activeTab === `set-${idx}`}
            onclick={() => { activeTab = `set-${idx}`; sortCol = null; rowFilter = ""; w.updateLayout({ resultsOpen: true }); }}
          >{t("panel.resultSet", { number: idx + 1 })} ({table.rows.length}{#if table.truncated}+{/if})</button>
        {/each}
        {#if timingRows.length > 0}
          <button
            type="button"
            role="tab"
            class="dock-tab"
            class:active={activeTab === "timings"}
            aria-selected={activeTab === "timings"}
            onclick={() => { activeTab = "timings"; w.updateLayout({ resultsOpen: true }); }}
          >{t("panel.timings")} ({timingRows.length})</button>
        {/if}
        {#if traceLogs.length > 0}
          <button
            type="button"
            role="tab"
            class="dock-tab"
            class:active={activeTab === "trace"}
            aria-selected={activeTab === "trace"}
            onclick={() => { activeTab = "trace"; w.updateLayout({ resultsOpen: true }); }}
          >{t("panel.trace")} ({traceLogs.length})</button>
        {/if}
      </div>
    {/if}

    <span class="spacer"></span>

    {#if result && result.outcome === "failed" && w.aiAvailable}
      <button type="button" class="mini-btn ai" onclick={() => void w.diagnoseWithAi()}>
        ✦ {t("ai.diagnose")}
      </button>
    {/if}

    {#if (embedded || w.layout.resultsOpen) && activeTable}
      <input
        class="grid-filter"
        type="search"
        placeholder={t("panel.results.filter")}
        bind:value={rowFilter}
      />
      <button type="button" class="mini-btn" onclick={() => activeTable && void copyTableTsv(activeTable, activeTab)}>
        {copiedKey === activeTab ? t("action.copied") : t("panel.results.copyTsv")}
      </button>
      <button type="button" class="mini-btn" onclick={() => activeTable && exportCsv(activeTable)}>CSV</button>
      <button type="button" class="mini-btn" onclick={() => activeTable && exportJson(activeTable)}>JSON</button>
      <button type="button" class="mini-btn" onclick={() => activeTable && void copySqlInsert(activeTable)}>
        {copiedKey === "insert" ? t("action.copied") : "SQL"}
      </button>
    {:else if (embedded || w.layout.resultsOpen) && activeTab === "trace" && traceLogs.length > 0}
      <button
        type="button"
        class="mini-btn"
        onclick={async () => {
          const text = traceLogs.map((l) => `[${l.timestamp}] [${l.kind.toUpperCase()}] ${l.routine}${l.line ? `:${l.line}` : ""} ${l.message}`).join("\n");
          if (await copyText(text)) {
            copiedKey = "trace";
            setTimeout(() => { if (copiedKey === "trace") copiedKey = ""; }, 1500);
          }
        }}
      >{copiedKey === "trace" ? t("action.copied") : t("panel.trace.copyAll")}</button>
    {/if}
  </header>

  {#if embedded || w.layout.resultsOpen}
    <div class="dock-body" style:height={embedded ? undefined : `${w.layout.resultsHeight}px`}>
      {#if verdict && result && verdict.detail}
        <p class="detail-line {verdict.tone}">{verdict.detail}</p>
      {/if}

      {#if activeTab === "outputs" && result && result.outputs.length > 0}
        <div class="table-scroll">
          <table class="grid">
            <thead>
              <tr><th>Parameter</th><th>Value</th></tr>
            </thead>
            <tbody>
              {#each result.outputs as output (output.name)}
                <tr ondblclick={() => (cellViewer = { title: output.name, value: output.value })}>
                  <td class="out-name">{output.name}</td>
                  <td class:null={output.value === null} title={t("panel.results.cellHint")}>{output.value ?? "NULL"}</td>
                </tr>
              {/each}
            </tbody>
          </table>
        </div>
      {:else if activeTable}
        <div class="table-scroll">
          <table class="grid">
            <thead>
              <tr>
                {#each activeTable.columns as column, ci (`${ci}-${column}`)}
                  <th class="sortable" onclick={() => toggleSort(ci)}>
                    <span>{column}</span>
                    {#if sortCol === ci}<span class="sort-mark">{sortDir === "asc" ? " ▲" : " ▼"}</span>{/if}
                  </th>
                {/each}
              </tr>
            </thead>
            <tbody>
              {#each displayedRows as row, ri (ri)}
                <tr>
                  {#each row as cell, ci (ci)}
                    <td
                      class:null={cell === null}
                      title={`${cell ?? "NULL"}\n${t("panel.results.cellHint")}`}
                      ondblclick={() => (cellViewer = { title: activeTable.columns[ci] ?? `col_${ci}`, value: cell })}
                    >{cell ?? "NULL"}</td>
                  {/each}
                </tr>
              {/each}
            </tbody>
          </table>
          {#if displayedRows.length === 0}<p class="empty">{t("panel.emptyTable")}</p>{/if}
        </div>
      {:else if activeTab === "timings" && timingRows.length > 0}
        <div class="table-scroll">
          <table class="grid">
            <thead>
              <tr>
                <th>{t("panel.timings.routine")}</th>
                <th>{t("panel.timings.line")}</th>
                <th>{t("panel.timings.hits")}</th>
                <th>{t("panel.timings.last")}</th>
                <th>{t("panel.timings.total")}</th>
                <th></th>
              </tr>
            </thead>
            <tbody>
              {#each timingRows as row (row.key)}
                <tr
                  class="timing-row"
                  onclick={() => void w.locate({ type: row.type, database: row.database, name: row.name }, row.line)}
                >
                  <td>{row.displayName}</td>
                  <td>{row.line ?? "?"}</td>
                  <td>×{row.hits}</td>
                  <td>{row.lastMs}</td>
                  <td>
                    <div class="timing-bar-cell">
                      <span>{row.totalMs}</span>
                      <span class="timing-bar" style:width="{Math.max(4, Math.round((row.totalMs / maxTimingMs) * 100))}%"></span>
                    </div>
                  </td>
                  <td>
                    {#if row.sql && row.database}
                      <button
                        type="button"
                        class="mini-btn"
                        onclick={(e) => {
                          e.stopPropagation();
                          if (row.sql) void w.explainSql(row.database, row.sql, false);
                        }}
                      >{t("explain.btn")}</button>
                    {/if}
                  </td>
                </tr>
              {/each}
            </tbody>
          </table>
        </div>
      {:else if activeTab === "trace"}
        <div class="table-scroll">
          {#if traceLogs.length === 0}
            <p class="empty">{t("panel.trace.empty")}</p>
          {:else}
            <div class="trace-list">
              {#each traceLogs as entry (entry.seq)}
                <div class="trace-row" class:wp={entry.kind === "watchpoint"}>
                  <span class="trace-time">{entry.timestamp}</span>
                  <span class="trace-kind">{entry.kind === "watchpoint" ? "⚡ WP" : "◆ LOG"}</span>
                  <span class="trace-loc">{entry.routine}{entry.line ? `:${entry.line}` : ""}</span>
                  <span class="trace-msg">{entry.message}</span>
                </div>
              {/each}
            </div>
          {/if}
        </div>
      {:else if verdict && !verdict.detail}
        <p class="empty">{verdict.outcome}</p>
      {:else}
        <p class="empty">{t("panel.results.none")}</p>
      {/if}
    </div>
  {/if}
</section>

{#if cellViewer}
  <DataViewerDialog
    title={cellViewer.title}
    value={cellViewer.value}
    onclose={() => (cellViewer = null)}
  />
{/if}

<style>
  .results-dock {
    flex: none;
    display: flex;
    flex-direction: column;
    border-top: var(--line);
    background: var(--card);
    min-height: 0;
  }

  .results-dock.embedded {
    flex: 1;
    border-top: 0;
    height: 100%;
  }

  .results-dock.embedded .dock-body {
    flex: 1;
    min-height: 0;
  }

  .resizer-h {
    height: 4px;
    cursor: row-resize;
    background: transparent;
    margin-top: -2px;
  }

  .resizer-h:hover {
    background: color-mix(in srgb, var(--primary) 55%, transparent);
  }

  .dock-head {
    flex: none;
    display: flex;
    align-items: center;
    gap: 6px;
    height: 28px;
    padding: 0 10px;
    background: var(--card);
    border-bottom: var(--line);
    overflow-x: auto;
  }

  .results-dock:not(.open) .dock-head {
    border-bottom: 0;
  }

  .dock-toggle {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    padding: 0;
    border: 0;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11px;
    font-weight: 600;
    letter-spacing: 0.05em;
    text-transform: uppercase;
  }

  .dock-toggle:hover {
    color: var(--fg);
  }

  .arrow {
    font-size: 12px;
    line-height: 1;
  }

  .pill {
    display: inline-flex;
    align-items: center;
    height: 18px;
    padding: 0 7px;
    border-radius: 999px;
    font-size: 11px;
    font-weight: 600;
    background: var(--muted);
    color: var(--fg);
    white-space: nowrap;
  }

  .pill.finished,
  .pill.live {
    color: var(--success);
    background: color-mix(in srgb, var(--success) 15%, transparent);
  }

  .pill.failed {
    color: var(--destructive);
    background: color-mix(in srgb, var(--destructive) 15%, transparent);
  }

  .pill.stopped,
  .pill.notStarted {
    color: var(--warning);
    background: color-mix(in srgb, var(--warning) 16%, transparent);
  }

  .pill.rollback {
    color: var(--primary);
    background: color-mix(in srgb, var(--primary) 14%, transparent);
  }

  .meta {
    color: var(--muted-fg);
    font-family: var(--mono);
    font-size: 11px;
    white-space: nowrap;
  }

  .dock-tabs {
    display: flex;
    align-items: center;
    gap: 4px;
    margin-left: 4px;
  }

  .dock-tab {
    height: 20px;
    padding: 0 8px;
    border: 1px solid transparent;
    border-radius: 4px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11.5px;
    white-space: nowrap;
  }

  .dock-tab:hover {
    background: var(--muted);
    color: var(--fg);
  }

  .dock-tab.active {
    background: var(--bg);
    border-color: var(--border);
    color: var(--fg);
    font-weight: 500;
  }

  .grid-filter {
    width: 116px;
    height: 20px;
    padding: 0 6px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-size: 11px;
  }

  .mini-btn {
    height: 20px;
    padding: 0 7px;
    border: 1px solid var(--border);
    border-radius: 4px;
    background: var(--bg);
    color: var(--fg);
    font-size: 11px;
    white-space: nowrap;
  }

  .mini-btn:hover {
    background: var(--muted);
  }

  .mini-btn.ai {
    color: var(--primary);
    border-color: color-mix(in srgb, var(--primary) 40%, var(--border));
  }

  .dock-body {
    display: flex;
    flex-direction: column;
    overflow: hidden;
    background: var(--bg);
  }

  .detail-line {
    flex: none;
    margin: 0;
    padding: 6px 12px;
    border-bottom: var(--line);
    font-family: var(--mono);
    font-size: 12px;
    word-break: break-word;
    color: var(--muted-fg);
  }

  .detail-line.failed {
    color: var(--destructive);
    background: color-mix(in srgb, var(--destructive) 8%, var(--bg));
  }

  .table-scroll {
    flex: 1;
    min-height: 0;
    overflow: auto;
  }

  .grid {
    width: 100%;
    border-collapse: collapse;
    font-family: var(--mono);
    font-size: 12px;
    white-space: pre;
  }

  .grid th,
  .grid td {
    max-width: 380px;
    padding: 4px 10px;
    border-bottom: var(--line);
    border-right: var(--line);
    text-align: left;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .grid th {
    position: sticky;
    top: 0;
    z-index: 1;
    background: var(--card);
    color: var(--muted-fg);
    font-weight: 600;
  }

  .grid th.sortable {
    cursor: pointer;
    user-select: none;
  }

  .grid th.sortable:hover {
    color: var(--fg);
    background: var(--muted);
  }

  .sort-mark {
    color: var(--primary);
    font-size: 10px;
  }

  .out-name {
    color: var(--muted-fg);
    width: 220px;
  }

  .null {
    color: var(--muted-fg);
    font-style: italic;
  }

  .timing-row {
    cursor: pointer;
  }

  .timing-row:hover {
    background: var(--muted);
  }

  .timing-bar-cell {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 110px;
  }

  .timing-bar {
    display: inline-block;
    height: 6px;
    border-radius: 3px;
    background: color-mix(in srgb, var(--primary) 65%, transparent);
    max-width: 140px;
  }

  .trace-list {
    display: flex;
    flex-direction: column;
    font-family: var(--mono);
    font-size: 11.5px;
    padding: 4px 0;
  }

  .trace-row {
    display: grid;
    grid-template-columns: 78px 54px minmax(110px, 200px) 1fr;
    gap: 8px;
    padding: 3px 10px;
    border-bottom: 1px solid color-mix(in srgb, var(--border) 50%, transparent);
    align-items: baseline;
  }

  .trace-row.wp {
    background: color-mix(in srgb, var(--warning) 8%, transparent);
  }

  .trace-time {
    color: var(--muted-fg);
    font-size: 10.5px;
  }

  .trace-kind {
    color: var(--warning);
    font-weight: 600;
    font-size: 10.5px;
  }

  .trace-loc {
    color: var(--primary);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .trace-msg {
    color: var(--fg);
    white-space: pre-wrap;
    word-break: break-word;
  }
</style>
