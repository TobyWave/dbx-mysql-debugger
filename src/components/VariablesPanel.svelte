<script lang="ts">
  import type { VariableInfo } from "../lib/api";
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";
  import DataViewerDialog from "./DataViewerDialog.svelte";

  const frame = $derived(w.debug.activeFrame);
  const variables = $derived(w.debug.activeVariables);
  const canEdit = $derived(w.debug.isTopFrameSelected);
  const watchpointHit = $derived(w.debug.snapshot?.pause?.watchpointHit ?? null);

  let filter = $state("");
  let editingName = $state<string | null>(null);
  let editValue = $state("");
  let editNull = $state(false);
  let savingVar = $state(false);
  let viewing = $state<VariableInfo | null>(null);

  const filtered = $derived.by(() => {
    const q = filter.trim().toLowerCase();
    if (!q) return variables;
    return variables.filter((v) =>
      v.name.toLowerCase().includes(q)
      || (v.value ?? "null").toLowerCase().includes(q)
      || v.type.toLowerCase().includes(q));
  });

  function beginEdit(variable: VariableInfo): void {
    if (!canEdit) return;
    editingName = variable.name;
    editValue = variable.value ?? "";
    editNull = variable.value === null;
  }

  function cancelEdit(): void {
    editingName = null;
  }

  async function commitEdit(name: string): Promise<void> {
    if (savingVar) return;
    savingVar = true;
    try {
      const ok = await w.debug.setVariable(name, editNull ? null : editValue, editNull);
      if (ok) editingName = null;
    } finally {
      savingVar = false;
    }
  }

  function openViewer(variable: VariableInfo): void {
    viewing = variable;
  }
</script>

<section class="panel">
  <div class="panel-head">
    <h2 class="panel-title">{t("panel.variables")} {#if frame}({variables.length}){/if}</h2>
    {#if frame && variables.length > 6}
      <input
        class="mini-filter"
        type="search"
        placeholder={t("panel.variables.filter")}
        bind:value={filter}
      />
    {/if}
  </div>

  {#if frame}
    <p class="panel-caption" title={canEdit ? t("panel.variables.editHint") : undefined}>
      {t("panel.variables.of", { routine: `${frame.database}.${frame.name}`, depth: frame.depth })}
    </p>
    {#if watchpointHit}
      <div class="wp-banner" role="status">
        ⚡ {t("panel.variables.watchpointHit", {
          name: watchpointHit.name,
          old: watchpointHit.oldValue ?? "NULL",
          next: watchpointHit.newValue ?? "NULL",
        })}
      </div>
    {/if}
    {#if filtered.length === 0}
      <p class="empty">{t("panel.emptyTable")}</p>
    {:else}
      <ul class="variables">
        {#each filtered as variable (variable.name)}
          {@const changed = !!w.debug.changedVariables[variable.name.toLowerCase()] && canEdit}
          {@const isWp = w.debug.hasWatchpoint(variable.name)}
          <li
            class="variable"
            class:changed
            class:wp-active={isWp}
            class:user-var={variable.name.startsWith("@")}
            title={`${variable.name}: ${variable.type || "unknown"}${canEdit ? ` — ${t("panel.variables.editHint")}` : ""}`}
            ondblclick={() => beginEdit(variable)}
          >
            <span class="name">{#if isWp}<span class="wp-pin" title={t("panel.variables.watchpointRemove")}>⚡</span>{/if}{variable.name}</span>
            {#if editingName === variable.name}
              <div class="edit-inline">
                <input
                  class="edit-val"
                  type="text"
                  bind:value={editValue}
                  disabled={savingVar}
                  oninput={() => (editNull = false)}
                  onkeydown={(e) => {
                    if (e.key === "Enter") { e.preventDefault(); void commitEdit(variable.name); }
                    else if (e.key === "Escape") cancelEdit();
                  }}
                />
                <label class="null-chk">
                  <input type="checkbox" bind:checked={editNull} />
                  NULL
                </label>
                <button type="button" class="act" disabled={savingVar} onclick={() => void commitEdit(variable.name)}>✓</button>
                <button type="button" class="act" disabled={savingVar} onclick={cancelEdit}>&times;</button>
              </div>
            {:else}
              <span class="value" class:null={variable.value === null}>
                {variable.value ?? "NULL"}{#if variable.truncated}<span class="truncated"> {t("debug.truncated")}</span>{/if}
              </span>
              <span class="row-actions">
                <button
                  type="button"
                  class="act"
                  class:wp-on={isWp}
                  title={isWp ? t("panel.variables.watchpointRemove") : t("panel.variables.watchpointAdd")}
                  onclick={() => void w.debug.toggleWatchpoint(variable.name)}
                >⚡</button>
                {#if canEdit}
                  <button type="button" class="act" title={t("action.edit")} onclick={() => beginEdit(variable)}>✎</button>
                {/if}
                {#if variable.value !== null && variable.value.length > 0}
                  <button type="button" class="act" title={t("panel.variables.viewFull")} onclick={() => openViewer(variable)}>⤢</button>
                {/if}
                <button type="button" class="act" title={t("source.addWatch")} onclick={() => w.addWatch(variable.name)}>+</button>
              </span>
            {/if}
          </li>
        {/each}
      </ul>
    {/if}
  {:else}
    <p class="empty">{t("panel.variables.none")}</p>
  {/if}
</section>

{#if viewing}
  <DataViewerDialog
    title={viewing.name}
    type={viewing.type}
    value={viewing.value}
    onclose={() => (viewing = null)}
  />
{/if}

<style>
  .panel-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 6px;
    padding-right: 8px;
  }

  .wp-banner {
    margin: 2px 8px 4px;
    padding: 4px 8px;
    border-radius: 4px;
    border: 1px solid color-mix(in srgb, var(--warning) 45%, var(--border));
    background: color-mix(in srgb, var(--warning) 12%, var(--card));
    color: var(--fg);
    font-size: 11.5px;
    font-family: var(--mono);
  }

  .wp-pin {
    color: var(--warning);
    margin-right: 3px;
    font-size: 10.5px;
  }

  .act.wp-on {
    color: var(--warning);
    opacity: 1;
  }

  .variable.wp-active {
    background: color-mix(in srgb, var(--warning) 6%, transparent);
  }

  .mini-filter {
    width: 110px;
    height: 20px;
    padding: 0 6px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-size: 11px;
  }

  .variables {
    margin: 0;
    padding: 0 0 6px;
    list-style: none;
    max-height: 280px;
    overflow-y: auto;
  }

  .variable {
    position: relative;
    display: grid;
    grid-template-columns: minmax(76px, 38%) 1fr auto;
    align-items: start;
    gap: 6px;
    padding: 2px 6px 2px 10px;
    font-family: var(--mono);
    font-size: 12px;
    line-height: 1.45;
  }

  .variable:hover {
    background: var(--muted);
  }

  .variable.changed {
    background: color-mix(in srgb, var(--warning) 14%, transparent);
    box-shadow: inset 2px 0 0 var(--warning);
  }

  .variable.user-var .name {
    color: var(--sql-variable);
  }

  .name {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--muted-fg);
  }

  .value {
    min-width: 0;
    max-height: 4.5em;
    overflow: auto;
    white-space: pre-wrap;
    word-break: break-all;
  }

  .value.null {
    color: var(--muted-fg);
    font-style: italic;
  }

  .truncated {
    color: var(--warning);
    font-family: var(--font);
    font-size: 11px;
  }

  .row-actions {
    display: flex;
    gap: 2px;
    opacity: 0;
  }

  .variable:hover .row-actions {
    opacity: 1;
  }

  .act {
    width: 18px;
    height: 18px;
    padding: 0;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 12px;
    line-height: 1;
  }

  .act:hover {
    background: var(--border);
    color: var(--fg);
  }

  .edit-inline {
    grid-column: 2 / -1;
    display: flex;
    align-items: center;
    gap: 4px;
  }

  .edit-val {
    flex: 1;
    min-width: 0;
    height: 20px;
    padding: 0 5px;
    border: 1px solid var(--primary);
    border-radius: 3px;
    background: var(--bg);
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .null-chk {
    display: inline-flex;
    align-items: center;
    gap: 2px;
    font-family: var(--font);
    font-size: 10.5px;
    color: var(--muted-fg);
  }
</style>
