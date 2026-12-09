<script lang="ts">
  import type { ExplainResponse } from "../lib/api";
  import { copyText } from "../lib/host";
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  interface Props {
    plan: ExplainResponse;
  }

  interface PlanNode {
    id: string;
    kind: string;
    label: string;
    accessType?: string;
    key?: string;
    rows?: number | string;
    filtered?: number | string;
    cost?: string;
    condition?: string;
    badges: { text: string; tone: "ok" | "warn" | "danger" }[];
    depth: number;
  }

  interface ProfileRun {
    id: number;
    durationMs: number;
    metrics: Record<string, number>;
  }

  let { plan }: Props = $props();
  let tab = $state<"table" | "tree" | "json" | "analyze" | "metrics">("table");
  let copied = $state(false);
  let runs = $state<ProfileRun[]>([]);
  let lastRecordedPlan: ExplainResponse | null = null;

  $effect(() => {
    if (plan !== lastRecordedPlan) {
      lastRecordedPlan = plan;
      if (plan.statusMetrics && typeof plan.durationMs === "number") {
        const nextId = runs.length + 1;
        runs = [...runs.slice(-9), { id: nextId, durationMs: plan.durationMs, metrics: { ...plan.statusMetrics } }];
      }
      if (plan.analyzeTree && tab !== "metrics") tab = "analyze";
      else if (!plan.analyzeTree && (tab === "analyze" || tab === "metrics")) tab = "table";
    }
  });

  function accessTone(access?: string): "ok" | "warn" | "danger" {
    const u = (access ?? "").toUpperCase();
    if (u === "ALL") return "danger";
    if (u === "INDEX") return "warn";
    return "ok";
  }

  function parseJsonPlanTree(raw: string | null | undefined): PlanNode[] {
    if (!raw) return [];
    let parsed: unknown;
    try {
      parsed = JSON.parse(raw);
    } catch {
      return [];
    }
    const out: PlanNode[] = [];
    let seq = 0;

    const visit = (node: unknown, depth: number): void => {
      if (!node || typeof node !== "object") return;
      const obj = node as Record<string, unknown>;

      if (obj.query_block && typeof obj.query_block === "object") {
        const qb = obj.query_block as Record<string, unknown>;
        const costInfo = qb.cost_info as Record<string, unknown> | undefined;
        out.push({
          id: `n-${seq++}`,
          kind: "QUERY",
          label: `Query Block #${qb.select_id ?? 1}`,
          cost: costInfo?.query_cost ? String(costInfo.query_cost) : undefined,
          badges: [],
          depth,
        });
        visit(qb, depth + 1);
        return;
      }

      if (obj.ordering_operation && typeof obj.ordering_operation === "object") {
        const ord = obj.ordering_operation as Record<string, unknown>;
        const badges: PlanNode["badges"] = [];
        if (ord.using_filesort) badges.push({ text: "Using filesort", tone: "warn" });
        if (ord.using_temporary_table) badges.push({ text: "Using temporary", tone: "warn" });
        out.push({ id: `n-${seq++}`, kind: "SORT", label: "ORDER BY", badges, depth });
        visit(ord, depth + 1);
        return;
      }

      if (obj.grouping_operation && typeof obj.grouping_operation === "object") {
        const grp = obj.grouping_operation as Record<string, unknown>;
        const badges: PlanNode["badges"] = [];
        if (grp.using_filesort) badges.push({ text: "Using filesort", tone: "warn" });
        if (grp.using_temporary_table) badges.push({ text: "Using temporary", tone: "warn" });
        out.push({ id: `n-${seq++}`, kind: "GROUP", label: "GROUP BY", badges, depth });
        visit(grp, depth + 1);
        return;
      }

      if (obj.duplicates_removal && typeof obj.duplicates_removal === "object") {
        const dup = obj.duplicates_removal as Record<string, unknown>;
        const badges: PlanNode["badges"] = [];
        if (dup.using_temporary_table) badges.push({ text: "Using temporary", tone: "warn" });
        out.push({ id: `n-${seq++}`, kind: "DISTINCT", label: "DISTINCT", badges, depth });
        visit(dup, depth + 1);
        return;
      }

      if (Array.isArray(obj.nested_loop)) {
        out.push({ id: `n-${seq++}`, kind: "JOIN", label: `Nested Loop (${obj.nested_loop.length})`, badges: [], depth });
        for (const child of obj.nested_loop) visit(child, depth + 1);
      }

      if (obj.table && typeof obj.table === "object") {
        const tbl = obj.table as Record<string, unknown>;
        const accessType = typeof tbl.access_type === "string" ? tbl.access_type : undefined;
        const badges: PlanNode["badges"] = [];
        if (accessType) badges.push({ text: accessType, tone: accessTone(accessType) });
        if (tbl.using_index) badges.push({ text: "Covering Index", tone: "ok" });
        if (tbl.using_join_buffer) badges.push({ text: `Join Buffer (${tbl.using_join_buffer})`, tone: "warn" });
        const costInfo = tbl.cost_info as Record<string, unknown> | undefined;
        out.push({
          id: `n-${seq++}`,
          kind: "TABLE",
          label: String(tbl.table_name ?? "table"),
          accessType,
          key: typeof tbl.key === "string" ? tbl.key : undefined,
          rows: typeof tbl.rows_examined_per_scan === "number" ? tbl.rows_examined_per_scan : (typeof tbl.rows_produced_per_join === "number" ? tbl.rows_produced_per_join : undefined),
          filtered: typeof tbl.filtered === "string" || typeof tbl.filtered === "number" ? tbl.filtered : undefined,
          cost: costInfo?.prefix_cost ? String(costInfo.prefix_cost) : (costInfo?.eval_cost ? String(costInfo.eval_cost) : undefined),
          condition: typeof tbl.attached_condition === "string" ? tbl.attached_condition : undefined,
          badges,
          depth,
        });
        if (tbl.materialized_from_subquery && typeof tbl.materialized_from_subquery === "object") {
          visit(tbl.materialized_from_subquery, depth + 1);
        }
      }

      if (Array.isArray(obj.attached_subqueries)) {
        for (const sub of obj.attached_subqueries) visit(sub, depth + 1);
      }
      if (obj.union_result && typeof obj.union_result === "object") {
        const ur = obj.union_result as Record<string, unknown>;
        out.push({ id: `n-${seq++}`, kind: "UNION", label: "UNION RESULT", badges: [], depth });
        if (Array.isArray(ur.query_specifications)) {
          for (const spec of ur.query_specifications) visit(spec, depth + 1);
        }
      }
    };

    visit(parsed, 0);
    return out;
  }

  const planNodes = $derived(parseJsonPlanTree(plan.jsonPlan));
  const currentRun = $derived(runs.length > 0 ? runs[runs.length - 1] : null);
  const previousRun = $derived(runs.length > 1 ? runs[runs.length - 2] : null);
  const metricNames = $derived.by(() => {
    const cur = currentRun?.metrics ?? {};
    const prev = previousRun?.metrics ?? {};
    const keys = new Set([...Object.keys(cur), ...Object.keys(prev)]);
    return [...keys].filter((k) => (cur[k] ?? 0) > 0 || (prev[k] ?? 0) > 0 || k.startsWith("Handler_read") || k.startsWith("Created_tmp") || k === "Innodb_rows_read");
  });

  const typeColIdx = $derived(plan.columns.findIndex((c) => c.toLowerCase() === "type"));
  const extraColIdx = $derived(plan.columns.findIndex((c) => c.toLowerCase() === "extra"));

  function cellTone(colIdx: number, val: string | null): "danger" | "warn" | "" {
    if (!val) return "";
    if (colIdx === typeColIdx) {
      const upper = val.toUpperCase();
      if (upper === "ALL") return "danger";
      if (upper === "INDEX") return "warn";
    }
    if (colIdx === extraColIdx) {
      if (/Using temporary|Using filesort/i.test(val)) return "warn";
    }
    return "";
  }

  async function copyPlan(): Promise<void> {
    const text = tab === "json"
      ? (plan.jsonPlan ?? "")
      : tab === "analyze"
        ? (plan.analyzeTree ?? "")
        : [plan.columns.join("\t"), ...plan.rows.map((r) => r.map((c) => c ?? "NULL").join("\t"))].join("\n");
    if (await copyText(text)) {
      copied = true;
      setTimeout(() => (copied = false), 1500);
    }
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === "Escape") w.closeExplain();
  }}
/>

<div class="backdrop" role="presentation" onclick={() => w.closeExplain()}>
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
  <div class="dialog" role="dialog" aria-modal="true" tabindex="-1" onclick={(e) => e.stopPropagation()}>
    <header class="head">
      <div class="title-wrap">
        <h2>{t("explain.title")}</h2>
        <span class="meta">{plan.database}</span>
        <div class="mode-tabs" role="tablist">
          <button type="button" role="tab" class="mode-btn" class:active={tab === "table"} aria-selected={tab === "table"} onclick={() => (tab = "table")}>{t("explain.tabTable")}</button>
          {#if plan.jsonPlan}
            <button type="button" role="tab" class="mode-btn" class:active={tab === "tree"} aria-selected={tab === "tree"} onclick={() => (tab = "tree")}>{t("explain.tabTree")}</button>
            <button type="button" role="tab" class="mode-btn" class:active={tab === "json"} aria-selected={tab === "json"} onclick={() => (tab = "json")}>JSON</button>
          {/if}
          {#if plan.analyzeTree}
            <button type="button" role="tab" class="mode-btn" class:active={tab === "analyze"} aria-selected={tab === "analyze"} onclick={() => (tab = "analyze")}>ANALYZE</button>
          {/if}
          <button type="button" role="tab" class="mode-btn" class:active={tab === "metrics"} aria-selected={tab === "metrics"} onclick={() => (tab = "metrics")}>{t("explain.tabMetrics")}{#if runs.length > 0} ({runs.length}){/if}</button>
        </div>
      </div>
      <div class="actions">
        <button
          class="control"
          type="button"
          disabled={w.explainLoading}
          title={t("explain.analyzeHint")}
          onclick={() => void w.explainSql(plan.database, plan.sql, true)}
        >{w.explainLoading ? t("status.working") : (plan.analyzeTree ? t("explain.runAgain") : t("explain.runAnalyze"))}</button>
        {#if w.aiAvailable}
          <button class="control ai-btn" type="button" onclick={() => void w.optimizeExplainWithAi(plan)}>
            ✦ {t("explain.aiOptimize")}
          </button>
        {/if}
        <button class="control" type="button" onclick={() => void copyPlan()}>{copied ? t("action.copied") : t("action.copy")}</button>
        <button class="control icon" type="button" aria-label={t("action.dismiss")} onclick={() => w.closeExplain()}>&times;</button>
      </div>
    </header>

    <pre class="sql-preview">{plan.sql}</pre>

    {#if plan.warnings && plan.warnings.length > 0}
      <div class="warn-strip">{plan.warnings.join(" · ")}</div>
    {/if}

    <div class="body">
      {#if tab === "table"}
        <table class="grid">
          <thead>
            <tr>
              {#each plan.columns as col, ci (`${ci}-${col}`)}
                <th>{col}</th>
              {/each}
            </tr>
          </thead>
          <tbody>
            {#each plan.rows as row, ri (ri)}
              <tr>
                {#each row as cell, ci (ci)}
                  {@const tone = cellTone(ci, cell)}
                  <td class:null={cell === null} class:danger={tone === "danger"} class:warn={tone === "warn"} title={cell ?? "NULL"}>
                    {cell ?? "NULL"}
                  </td>
                {/each}
              </tr>
            {/each}
          </tbody>
        </table>
      {:else if tab === "tree"}
        {#if planNodes.length === 0}
          <p class="empty-msg">{t("explain.treeEmpty")}</p>
        {:else}
          <div class="plan-tree">
            {#each planNodes as node (node.id)}
              <div class="plan-node" style:margin-left={`${node.depth * 22}px`}>
                <div class="node-head">
                  <span class="node-kind">{node.kind}</span>
                  <strong class="node-label">{node.label}</strong>
                  {#each node.badges as badge, bi (bi)}
                    <span class="node-badge {badge.tone}">{badge.text}</span>
                  {/each}
                  <span class="spacer"></span>
                  {#if node.cost}<span class="node-stat">cost {node.cost}</span>{/if}
                  {#if node.rows !== undefined}<span class="node-stat">rows {node.rows}</span>{/if}
                  {#if node.filtered !== undefined}<span class="node-stat">{node.filtered}%</span>{/if}
                </div>
                {#if node.key || node.condition}
                  <div class="node-meta">
                    {#if node.key}<span>key: <code>{node.key}</code></span>{/if}
                    {#if node.condition}<span>filter: <code>{node.condition}</code></span>{/if}
                  </div>
                {/if}
              </div>
            {/each}
          </div>
        {/if}
      {:else if tab === "metrics"}
        {#if !currentRun}
          <p class="empty-msg">{t("explain.metricsEmpty")}</p>
        {:else}
          <table class="grid">
            <thead>
              <tr>
                <th>{t("explain.metricName")}</th>
                <th>{t("explain.metricCurrent")} (#{currentRun.id})</th>
                {#if previousRun}
                  <th>{t("explain.metricPrev")} (#{previousRun.id})</th>
                  <th>{t("explain.metricDelta")}</th>
                {/if}
              </tr>
            </thead>
            <tbody>
              <tr>
                <td><strong>{t("explain.duration")}</strong></td>
                <td>{currentRun.durationMs} ms</td>
                {#if previousRun}
                  {@const diffMs = Math.round((currentRun.durationMs - previousRun.durationMs) * 100) / 100}
                  <td>{previousRun.durationMs} ms</td>
                  <td class:metric-better={diffMs < 0} class:metric-worse={diffMs > 0}>
                    {diffMs > 0 ? `+${diffMs}` : diffMs} ms
                  </td>
                {/if}
              </tr>
              {#each metricNames as name (name)}
                {@const cur = currentRun.metrics[name] ?? 0}
                {@const prev = previousRun?.metrics[name] ?? 0}
                {@const diff = cur - prev}
                <tr>
                  <td><code>{name}</code></td>
                  <td>{cur}</td>
                  {#if previousRun}
                    <td>{prev}</td>
                    <td class:metric-better={diff < 0} class:metric-worse={diff > 0}>
                      {diff > 0 ? `+${diff}` : diff}
                    </td>
                  {/if}
                </tr>
              {/each}
            </tbody>
          </table>
        {/if}
      {:else if tab === "json"}
        <pre class="plan-pre">{plan.jsonPlan ?? ""}</pre>
      {:else}
        <pre class="plan-pre">{plan.analyzeTree ?? ""}</pre>
      {/if}
    </div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 38;
    display: grid;
    place-items: center;
    padding: 20px;
    background: color-mix(in srgb, var(--fg) 30%, transparent);
  }

  .dialog {
    width: min(980px, calc(100vw - 40px));
    max-height: calc(100vh - 56px);
    display: flex;
    flex-direction: column;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 18px 46px color-mix(in srgb, #000 32%, transparent);
    overflow: hidden;
  }

  .head {
    flex: none;
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 10px;
    padding: 8px 12px;
    border-bottom: var(--line);
  }

  .title-wrap {
    display: flex;
    align-items: center;
    gap: 10px;
    min-width: 0;
  }

  h2 {
    margin: 0;
    font-size: 13px;
    font-weight: 600;
    white-space: nowrap;
  }

  .meta {
    font-family: var(--mono);
    font-size: 11.5px;
    color: var(--muted-fg);
  }

  .mode-tabs {
    display: inline-flex;
    padding: 2px;
    border: var(--line);
    border-radius: 5px;
    background: var(--bg);
  }

  .mode-btn {
    height: 20px;
    padding: 0 8px;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .mode-btn.active {
    background: var(--primary);
    color: var(--primary-fg);
    font-weight: 600;
  }

  .actions {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .ai-btn {
    color: var(--primary);
    border-color: color-mix(in srgb, var(--primary) 45%, var(--border));
  }

  .sql-preview {
    flex: none;
    margin: 0;
    padding: 8px 12px;
    max-height: 92px;
    overflow: auto;
    border-bottom: var(--line);
    background: var(--muted);
    font-family: var(--mono);
    font-size: 11.5px;
    white-space: pre-wrap;
    word-break: break-word;
  }

  .warn-strip {
    flex: none;
    padding: 5px 12px;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--warning) 12%, var(--card));
    color: var(--warning);
    font-size: 11.5px;
  }

  .body {
    flex: 1;
    min-height: 180px;
    overflow: auto;
    background: var(--bg);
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
    max-width: 320px;
    padding: 5px 10px;
    border-bottom: var(--line);
    border-right: var(--line);
    text-align: left;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .grid th {
    position: sticky;
    top: 0;
    background: var(--card);
    color: var(--muted-fg);
    font-weight: 600;
  }

  .grid td.danger {
    color: var(--destructive);
    font-weight: 600;
    background: color-mix(in srgb, var(--destructive) 10%, transparent);
  }

  .grid td.warn {
    color: var(--warning);
    font-weight: 500;
    background: color-mix(in srgb, var(--warning) 10%, transparent);
  }

  .null {
    color: var(--muted-fg);
    font-style: italic;
  }

  .plan-pre {
    margin: 0;
    padding: 12px;
    font-family: var(--mono);
    font-size: 12px;
    line-height: 1.5;
    white-space: pre-wrap;
    word-break: break-word;
  }

  .empty-msg {
    margin: 0;
    padding: 18px 14px;
    color: var(--muted-fg);
    font-size: 12px;
  }

  .plan-tree {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 12px;
  }

  .plan-node {
    padding: 7px 10px;
    border: var(--line);
    border-left: 3px solid var(--primary);
    border-radius: 5px;
    background: var(--card);
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  .node-head {
    display: flex;
    align-items: center;
    gap: 6px;
    flex-wrap: wrap;
    font-size: 12px;
  }

  .node-kind {
    padding: 1px 5px;
    border-radius: 3px;
    background: var(--muted);
    color: var(--muted-fg);
    font-family: var(--mono);
    font-size: 10px;
    font-weight: 600;
  }

  .node-label {
    font-family: var(--mono);
    font-size: 12px;
  }

  .node-badge {
    padding: 1px 6px;
    border-radius: 999px;
    font-family: var(--mono);
    font-size: 10.5px;
    font-weight: 600;
  }

  .node-badge.ok {
    background: color-mix(in srgb, var(--success) 14%, transparent);
    color: var(--success);
  }

  .node-badge.warn {
    background: color-mix(in srgb, var(--warning) 16%, transparent);
    color: var(--warning);
  }

  .node-badge.danger {
    background: color-mix(in srgb, var(--destructive) 16%, transparent);
    color: var(--destructive);
  }

  .node-stat {
    color: var(--muted-fg);
    font-family: var(--mono);
    font-size: 11px;
  }

  .node-meta {
    display: flex;
    flex-wrap: wrap;
    gap: 12px;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .node-meta code {
    color: var(--fg);
    font-family: var(--mono);
  }

  .metric-better {
    color: var(--success);
    font-weight: 600;
  }

  .metric-worse {
    color: var(--destructive);
    font-weight: 600;
  }
</style>
