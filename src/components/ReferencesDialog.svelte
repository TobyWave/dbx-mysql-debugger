<script lang="ts">
  import type { FindReferencesResponse, ReferenceItem } from "../lib/api";
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  interface Props {
    result: FindReferencesResponse;
  }

  let { result }: Props = $props();
  let tab = $state<"callers" | "callees">("callers");

  async function jump(item: ReferenceItem): Promise<void> {
    w.closeReferences();
    await w.open(item.type, item.database, item.name, "");
    const opened = w.tabs.find((tb) => tb.kind === item.type && tb.database === item.database && tb.name === item.name);
    if (opened) {
      w.activate(opened.key);
      if (item.line > 0) {
        opened.cursor = item.line;
        opened.column = -1;
      }
    }
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === "Escape") w.closeReferences();
  }}
/>

<div class="backdrop" role="presentation" onclick={() => w.closeReferences()}>
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
  <div class="dialog" role="dialog" aria-modal="true" tabindex="-1" onclick={(e) => e.stopPropagation()}>
    <header class="head">
      <div class="title-wrap">
        <h2>{t("refs.title", { target: `${result.database}.${result.name}` })}</h2>
        <div class="mode-tabs" role="tablist">
          <button
            type="button"
            role="tab"
            class="mode-btn"
            class:active={tab === "callers"}
            aria-selected={tab === "callers"}
            onclick={() => (tab = "callers")}
          >{t("refs.callers")} ({result.callers.length})</button>
          <button
            type="button"
            role="tab"
            class="mode-btn"
            class:active={tab === "callees"}
            aria-selected={tab === "callees"}
            onclick={() => (tab = "callees")}
          >{t("refs.callees")} ({result.callees.length})</button>
        </div>
      </div>
      <button class="control icon" type="button" aria-label={t("action.dismiss")} onclick={() => w.closeReferences()}>&times;</button>
    </header>

    <div class="body">
      {#if tab === "callers"}
        {#if result.callers.length === 0}
          <p class="empty">{t("refs.emptyCallers")}</p>
        {:else}
          <ul class="ref-list">
            {#each result.callers as item, idx (`c-${idx}-${item.name}-${item.line}`)}
              <li>
                <button type="button" class="ref-row" onclick={() => void jump(item)}>
                  <span class="badge kind-{item.type.toLowerCase()}">{item.type}</span>
                  <span class="ref-name">{item.database}.{item.name}</span>
                  <span class="ref-line">:{item.line}</span>
                  <code class="ref-snippet">{item.snippet}</code>
                </button>
              </li>
            {/each}
          </ul>
        {/if}
      {:else}
        {#if result.callees.length === 0}
          <p class="empty">{t("refs.emptyCallees")}</p>
        {:else}
          <ul class="ref-list">
            {#each result.callees as item, idx (`o-${idx}-${item.name}-${item.line}`)}
              <li>
                <button type="button" class="ref-row" onclick={() => void jump(item)}>
                  <span class="badge kind-{item.type.toLowerCase()}">{item.type}</span>
                  <span class="ref-name">{item.database}.{item.name}</span>
                  <span class="ref-line">:{item.line}</span>
                  <code class="ref-snippet">{item.snippet}</code>
                </button>
              </li>
            {/each}
          </ul>
        {/if}
      {/if}
    </div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 39;
    display: grid;
    place-items: center;
    padding: 20px;
    background: color-mix(in srgb, var(--fg) 30%, transparent);
  }

  .dialog {
    width: min(820px, calc(100vw - 40px));
    max-height: calc(100vh - 72px);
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
    flex-wrap: wrap;
  }

  h2 {
    margin: 0;
    font-size: 13px;
    font-weight: 600;
  }

  .mode-tabs {
    display: inline-flex;
    padding: 2px;
    border: var(--line);
    border-radius: 5px;
    background: var(--bg);
  }

  .mode-btn {
    height: 21px;
    padding: 0 8px;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11.5px;
  }

  .mode-btn.active {
    background: var(--muted);
    color: var(--fg);
    font-weight: 600;
  }

  .control {
    height: 24px;
    padding: 0 8px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-size: 12px;
  }

  .control.icon {
    width: 24px;
    padding: 0;
    font-size: 15px;
  }

  .body {
    flex: 1;
    min-height: 180px;
    overflow: auto;
    background: var(--bg);
  }

  .empty {
    margin: 0;
    padding: 20px 14px;
    color: var(--muted-fg);
    font-size: 12px;
  }

  .ref-list {
    margin: 0;
    padding: 6px;
    list-style: none;
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  .ref-row {
    width: 100%;
    display: grid;
    grid-template-columns: 78px minmax(140px, auto) 42px 1fr;
    align-items: center;
    gap: 8px;
    padding: 6px 8px;
    border: var(--line);
    border-radius: 5px;
    background: var(--card);
    text-align: left;
    font-size: 12px;
  }

  .ref-row:hover {
    background: var(--muted);
  }

  .badge {
    display: inline-block;
    text-align: center;
    padding: 1px 5px;
    border-radius: 3px;
    font-family: var(--mono);
    font-size: 10px;
    font-weight: 600;
    background: var(--muted);
  }

  .badge.kind-procedure { color: var(--kind-procedure); }
  .badge.kind-function { color: var(--kind-function); }
  .badge.kind-trigger { color: var(--kind-trigger); }
  .badge.kind-event { color: var(--kind-event); }
  .badge.kind-table { color: var(--kind-table); }
  .badge.kind-view { color: var(--kind-view); }

  .ref-name {
    font-family: var(--mono);
    font-weight: 600;
    white-space: nowrap;
  }

  .ref-line {
    font-family: var(--mono);
    color: var(--muted-fg);
    font-size: 11px;
  }

  .ref-snippet {
    font-family: var(--mono);
    font-size: 11.5px;
    color: var(--muted-fg);
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
</style>
