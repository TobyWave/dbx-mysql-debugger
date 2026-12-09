<script lang="ts">
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  let chosenDebugConn = $state("");

  /** Only offer unbound debugger connections (or the pending bound one) so we never suggest another server's bound connection. */
  const candidateConnections = $derived.by(() => {
    const pending = w.pendingNativeBinding;
    if (!pending) return [];
    const boundElsewhere = new Set(
      Object.entries(w.nativeBindings)
        .filter(([nid]) => nid !== pending.nativeId)
        .map(([, did]) => did),
    );
    return w.connections.filter((c) => c.id === pending.boundId || !boundElsewhere.has(c.id));
  });

  $effect(() => {
    const pending = w.pendingNativeBinding;
    if (!pending) {
      chosenDebugConn = "";
      return;
    }
    const valid = candidateConnections.some((c) => c.id === chosenDebugConn);
    if (valid) return;
    if (pending.boundId && candidateConnections.some((c) => c.id === pending.boundId)) {
      chosenDebugConn = pending.boundId;
    } else {
      chosenDebugConn = (candidateConnections.find((c) => c.active) ?? candidateConnections[0])?.id ?? "";
    }
  });
</script>

{#if w.pendingNativeBinding}
  <div class="bind-bar" class:warn={w.pendingNativeBinding.boundInactive} role="region" aria-label={t("connection.bindSave")}>
    <span class="bind-text">
      {#if w.pendingNativeBinding.boundInactive && w.pendingNativeBinding.boundName}
        {t("connection.bindBoundInactive", {
          name: w.pendingNativeBinding.nativeName,
          bound: w.pendingNativeBinding.boundName,
        })}
      {:else}
        {t("connection.bindBanner", { name: w.pendingNativeBinding.nativeName })}
      {/if}
    </span>
    {#if candidateConnections.length > 0}
      <select class="control" bind:value={chosenDebugConn}>
        {#each candidateConnections as conn (conn.id)}
          <option value={conn.id}>
            {conn.name || t("connection.unnamed")}{conn.active === false ? ` (${t("connection.inactiveTag")})` : ""}
          </option>
        {/each}
      </select>
      <button
        class="control primary"
        type="button"
        disabled={!chosenDebugConn || w.working > 0}
        onclick={() => void w.bindNativeConnection(chosenDebugConn)}
      >{t("connection.bindSave")}</button>
      <button
        class="control"
        type="button"
        disabled={w.working > 0}
        onclick={() => w.openNewQuickConnect({
          nativeId: w.pendingNativeBinding!.nativeId,
          nativeName: w.pendingNativeBinding!.nativeName,
          database: w.pendingNativeBinding!.database,
          host: w.pendingNativeBinding!.host,
          port: w.pendingNativeBinding!.port,
          username: w.pendingNativeBinding!.username,
          routine: w.pendingNativeBinding!.routine,
          routineType: w.pendingNativeBinding!.routineType,
          autoDebug: w.pendingNativeBinding!.autoDebug,
        })}
      >+ {t("connection.newQuick")}</button>
    {:else}
      <button
        class="control primary"
        type="button"
        disabled={w.working > 0}
        onclick={() => w.openNewQuickConnect({
          nativeId: w.pendingNativeBinding!.nativeId,
          nativeName: w.pendingNativeBinding!.nativeName,
          database: w.pendingNativeBinding!.database,
          host: w.pendingNativeBinding!.host,
          port: w.pendingNativeBinding!.port,
          username: w.pendingNativeBinding!.username,
          routine: w.pendingNativeBinding!.routine,
          routineType: w.pendingNativeBinding!.routineType,
          autoDebug: w.pendingNativeBinding!.autoDebug,
        })}
      >+ {t("connection.newQuick")}</button>
    {/if}
    <button
      class="control"
      type="button"
      disabled={w.working > 0}
      onclick={() => void w.reloadConnections()}
    >{t("connection.refreshConnections")}</button>
    <button class="control" type="button" onclick={() => w.dismissNativeBinding()}>{t("action.dismiss")}</button>
  </div>
{/if}

{#if w.notice}
  <div
    class="notice"
    class:warning={w.notice.level === "warning"}
    class:info={w.notice.level === "info"}
    role={w.notice.level === "error" ? "alert" : "status"}
  >
    <strong>{w.notice.heading}</strong>
    <span class="detail">{w.notice.detail}</span>
    <button
      class="control"
      type="button"
      onclick={() => w.dismiss()}>{t("action.dismiss")}</button>
  </div>
{/if}

<style>
  .bind-bar {
    flex: none;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 6px 12px;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--primary) 10%, var(--bg));
    font-size: 12px;
  }

  .bind-bar.warn {
    background: color-mix(in srgb, var(--warning) 10%, var(--bg));
  }

  .bind-text {
    color: var(--fg);
    font-weight: 500;
  }

  .primary {
    color: var(--primary-fg);
    background: var(--primary);
    border-color: var(--primary);
  }

  .notice {
    flex: none;
    display: flex;
    align-items: flex-start;
    gap: 10px;
    padding: 6px 12px;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--destructive) 9%, var(--bg));
    color: var(--destructive);
  }

  .notice.warning {
    background: color-mix(in srgb, var(--warning) 10%, var(--bg));
    color: var(--warning);
  }

  .notice.info {
    background: color-mix(in srgb, var(--success) 10%, var(--bg));
    color: var(--success);
  }

  strong {
    flex: none;
  }

  .detail {
    flex: 1;
    min-width: 0;
    overflow-wrap: anywhere;
    white-space: pre-line;
    font-family: var(--mono);
    font-size: 12px;
  }

  .control {
    flex: none;
    color: var(--fg);
  }

  .control.primary {
    color: var(--primary-fg);
  }
</style>
