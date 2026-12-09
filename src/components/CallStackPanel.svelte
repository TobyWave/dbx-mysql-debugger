<script lang="ts">
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  const stack = $derived(w.debug.paused ? w.debug.snapshot?.pause?.stack ?? [] : []);
  const selectedDepth = $derived(w.debug.activeFrame?.depth ?? null);
</script>

<section class="panel">
  <h2 class="panel-title">{t("panel.callStack")}</h2>
  {#if stack.length === 0}
    <p class="empty">{t("panel.callStack.none")}</p>
  {:else}
    <ul class="stack">
      {#each stack as frame, index (frame.depth)}
        <li>
          <button
            class="frame"
            class:top={index === 0}
            class:selected={frame.depth === selectedDepth}
            type="button"
            title={frame.message ?? undefined}
            onclick={() => w.debug.selectFrame(frame.depth)}
          >
            <span class="depth">{frame.depth}</span>
            <span class="routine">{frame.database}.{frame.name}</span>
            <span class="muted">{frame.line !== null ? t("panel.callStack.line", { line: frame.line }) : ""}</span>
          </button>
        </li>
      {/each}
    </ul>
  {/if}
</section>

<style>
  .stack {
    margin: 0;
    padding: 0 0 6px;
    list-style: none;
  }

  .frame {
    display: flex;
    align-items: baseline;
    gap: 8px;
    width: 100%;
    padding: 3px 10px;
    border: 0;
    background: transparent;
    text-align: left;
    font-size: 12px;
  }

  .frame:hover {
    background: var(--muted);
  }

  .frame.selected {
    background: color-mix(in srgb, var(--primary) 12%, transparent);
    box-shadow: inset 2px 0 0 var(--primary);
  }

  .frame.top .routine {
    color: var(--primary);
    font-weight: 600;
  }

  .depth {
    flex: none;
    width: 14px;
    color: var(--muted-fg);
    font-family: var(--mono);
    text-align: right;
  }

  .routine {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    font-family: var(--mono);
  }
</style>
