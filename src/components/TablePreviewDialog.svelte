<script lang="ts">
  import type { TablePreviewResponse } from "../lib/api";
  import { copyText } from "../lib/host";
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  let { preview }: { preview: TablePreviewResponse } = $props();
  let copied = $state(false);

  async function copyTsv(): Promise<void> {
    const header = preview.columns.join("\t");
    const body = preview.rows.map((row) =>
      row.map((cell) => (cell ?? "NULL").replaceAll("\t", " ").replaceAll("\n", " ")).join("\t"),
    );
    if (await copyText([header, ...body].join("\n"))) {
      copied = true;
      setTimeout(() => (copied = false), 1500);
    }
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === "Escape") w.closeTablePreview();
  }}
/>

<div class="backdrop" role="presentation" onclick={() => w.closeTablePreview()}>
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
  <div class="dialog" role="dialog" aria-modal="true" tabindex="-1" onclick={(e) => e.stopPropagation()}>
    <header class="head">
      <div class="title-wrap">
        <h2>{preview.database}.{preview.name}</h2>
        <span class="meta">{preview.rows.length}{#if preview.truncated}+{/if} {t("preview.rows")}</span>
        {#if preview.uncommitted}
          <span class="pill uncommitted" title={t("preview.uncommittedHint")}>{t("preview.uncommitted")}</span>
        {/if}
      </div>
      <div class="actions">
        <button
          class="control"
          type="button"
          disabled={w.tablePreviewLoading}
          onclick={() => void w.previewTable(preview.database, preview.name)}
        >&#x27F3; {t("action.refresh")}</button>
        <button class="control" type="button" onclick={() => void copyTsv()}>
          {copied ? t("action.copied") : t("panel.results.copyTsv")}
        </button>
        <button class="control icon" type="button" aria-label={t("action.dismiss")} onclick={() => w.closeTablePreview()}>&times;</button>
      </div>
    </header>

    <div class="table-wrap">
      {#if preview.columns.length === 0 || preview.rows.length === 0}
        <p class="empty">{t("panel.emptyTable")}</p>
      {:else}
        <table class="grid">
          <thead>
            <tr>
              {#each preview.columns as col, ci (`${ci}-${col}`)}
                <th>{col}</th>
              {/each}
            </tr>
          </thead>
          <tbody>
            {#each preview.rows as row, ri (ri)}
              <tr>
                {#each row as cell, ci (ci)}
                  <td class:null={cell === null} title={cell ?? "NULL"}>{cell ?? "NULL"}</td>
                {/each}
              </tr>
            {/each}
          </tbody>
        </table>
      {/if}
    </div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 36;
    display: grid;
    place-items: center;
    padding: 20px;
    background: color-mix(in srgb, var(--fg) 30%, transparent);
  }

  .dialog {
    width: min(920px, calc(100vw - 40px));
    max-height: calc(100vh - 56px);
    display: flex;
    flex-direction: column;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 16px 42px color-mix(in srgb, #000 32%, transparent);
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
    background: var(--card);
  }

  .title-wrap {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
  }

  h2 {
    margin: 0;
    font-family: var(--mono);
    font-size: 13px;
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .meta {
    color: var(--muted-fg);
    font-family: var(--mono);
    font-size: 11.5px;
    white-space: nowrap;
  }

  .pill.uncommitted {
    padding: 1px 7px;
    border-radius: 999px;
    background: color-mix(in srgb, var(--primary) 15%, transparent);
    color: var(--primary);
    font-size: 11px;
    font-weight: 500;
    white-space: nowrap;
  }

  .actions {
    display: flex;
    align-items: center;
    gap: 6px;
    flex: none;
  }

  .table-wrap {
    flex: 1;
    min-height: 160px;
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
    max-width: 340px;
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

  .null {
    color: var(--muted-fg);
    font-style: italic;
  }

  .empty {
    padding: 20px;
    text-align: center;
    color: var(--muted-fg);
  }
</style>
