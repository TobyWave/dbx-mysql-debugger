<script lang="ts">
  import type { InstrumentScope } from "../lib/api";
  import { shortcutOf, type Command } from "../lib/debug.svelte";
  import { t, type MessageKey } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  let optionsOpen = $state(false);

  const engineLabel = $derived.by(() => {
    const engine = w.engine;
    if (!engine) return "";
    if (!engine.installed || !engine.version) return t("engine.missing");
    return engine.upToDate
      ? t("engine.installed", { version: engine.version })
      : t("engine.outdated", { version: engine.version, latest: engine.latest });
  });

  const engineBehind = $derived(w.engine !== null && (!w.engine.installed || !w.engine.upToDate));

  const entries: { command: Command; label: MessageKey; hint: MessageKey }[] = [
    { command: "run", label: "debug.startOrContinue", hint: "debug.canStart" },
    { command: "pause", label: "debug.pause", hint: "debug.canPause" },
    { command: "into", label: "debug.into", hint: "debug.canInto" },
    { command: "over", label: "debug.over", hint: "debug.canOver" },
    { command: "out", label: "debug.out", hint: "debug.canOut" },
    { command: "runTo", label: "debug.runTo", hint: "debug.canRunTo" },
    { command: "restart", label: "debug.restart", hint: "debug.canRestart" },
    { command: "stop", label: "debug.stop", hint: "debug.canStop" },
  ];

  const goingOn = $derived(w.debug.paused);

  const commands = $derived(entries.map((entry) => ({
    command: entry.command,
    label: t(entry.label),
    hint: entry.command === "run"
      ? (goingOn ? t("debug.canContinue") : t(entry.hint))
      : t(entry.hint),
    shortcut: shortcutOf(entry.command, goingOn),
    why: w.debug.why(entry.command, w.active),
  })));

  const canDiagnose = $derived(
    w.aiAvailable && (w.debug.paused || w.debug.snapshot?.result?.outcome === "failed" || !!w.active),
  );
  const canAttach = $derived(
    !w.debug.live && !w.debug.busy && !!w.active?.unit
    && (w.active.kind === "PROCEDURE" || w.active.kind === "FUNCTION" || w.active.kind === "TRIGGER"),
  );
  const currentIsQuick = $derived(
    !!w.connectionId && w.connections.some((c) => c.id === w.connectionId && c.quick),
  );
</script>

<svelte:window
  onpointerdown={(event) => {
    if (!(event.target instanceof Element) || !event.target.closest(".options-wrap")) optionsOpen = false;
  }}
  onkeydown={(event) => {
    if (event.key === "Escape") optionsOpen = false;
  }}
/>

{#snippet sign(command: Command)}
  <svg
    class="sign"
    viewBox="0 0 16 16"
    width="14"
    height="14"
    aria-hidden="true"
    fill="none"
    stroke="currentColor"
    stroke-width="1.6"
    stroke-linecap="round"
    stroke-linejoin="round"
  >
    {#if command === "run"}
      <path d="M4.5 2.5 12.5 8l-8 5.5z" fill="currentColor" stroke="none" />
    {:else if command === "pause"}
      <rect x="4" y="3" width="2.8" height="10" rx="0.8" fill="currentColor" stroke="none" />
      <rect x="9.2" y="3" width="2.8" height="10" rx="0.8" fill="currentColor" stroke="none" />
    {:else if command === "stop"}
      <rect x="3.5" y="3.5" width="9" height="9" rx="1.5" fill="currentColor" stroke="none" />
    {:else if command === "into"}
      <path d="M8 2.5v6.8M5.2 6.7 8 9.5l2.8-2.8" />
      <circle cx="8" cy="13" r="1.6" fill="currentColor" stroke="none" />
    {:else if command === "over"}
      <path d="M2.5 9.5c0-5.6 2.5-6.6 5.5-6.6s5.5 1 5.5 6.6M11.3 7.4l2.2 2.3 2.2-2.3" />
      <circle cx="8" cy="13" r="1.6" fill="currentColor" stroke="none" />
    {:else if command === "out"}
      <path d="M8 9.6V3.2M5.2 5.9 8 3.1l2.8 2.8" />
      <circle cx="8" cy="13" r="1.6" fill="currentColor" stroke="none" />
    {:else if command === "runTo"}
      <path d="M2.5 8h8.6M8.4 5.3 11.3 8l-2.9 2.7M13.8 3.5v9" />
    {:else if command === "restart"}
      <path d="M12.9 5.1A5.4 5.4 0 1 0 13.4 8.6M13.2 1.9v3.4H9.8" />
    {/if}
  </svg>
{/snippet}

<header class="toolbar">
  <button
    class="control icon"
    class:active-opt={!w.layout.treeCollapsed}
    type="button"
    title={w.layout.treeCollapsed ? t("tree.showHint") : t("tree.hideHint")}
    aria-label={w.layout.treeCollapsed ? t("tree.showHint") : t("tree.hideHint")}
    aria-pressed={!w.layout.treeCollapsed}
    onclick={() => w.updateLayout({ treeCollapsed: !w.layout.treeCollapsed })}
  >
    <svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true">
      <rect x="2" y="2.5" width="12" height="11" rx="1.5" />
      <path d="M6 2.5v11" />
    </svg>
  </button>

  <h1 class="brand">{t("app.title")}</h1>

  <label class="field">
    <span class="field-label">{t("connection.label")}</span>
    <select
      class="control"
      value={w.connectionId}
      onchange={(event) => void w.useConnection(event.currentTarget.value)}
    >
      {#if w.connections.length === 0}
        <option value="">{t("connection.none")}</option>
      {/if}
      {#each w.connections as connection (connection.id)}
        <option value={connection.id}>
          {connection.name || t("connection.unnamed")}{connection.active === false ? ` (${t("connection.inactiveTag")})` : ""}
        </option>
      {/each}
    </select>
  </label>

  <button
    class="control icon"
    type="button"
    title={t("connection.newQuick")}
    aria-label={t("connection.newQuick")}
    disabled={w.working > 0}
    onclick={() => w.openNewQuickConnect(w.pendingNativeBinding ? {
      nativeId: w.pendingNativeBinding.nativeId,
      nativeName: w.pendingNativeBinding.nativeName,
      database: w.pendingNativeBinding.database,
      host: w.pendingNativeBinding.host,
      port: w.pendingNativeBinding.port,
      username: w.pendingNativeBinding.username,
      routine: w.pendingNativeBinding.routine,
      routineType: w.pendingNativeBinding.routineType,
      autoDebug: w.pendingNativeBinding.autoDebug,
    } : undefined)}
  >+</button>

  {#if currentIsQuick}
    <button
      class="control icon"
      type="button"
      title={t("connection.editQuick")}
      aria-label={t("connection.editQuick")}
      disabled={w.working > 0}
      onclick={() => w.openEditQuickConnect(w.connectionId, "edit")}
    >&#x270E;</button>
  {/if}

  <button
    class="control icon"
    type="button"
    title={t("action.refresh")}
    aria-label={t("action.refresh")}
    disabled={w.working > 0}
    onclick={() => void w.reloadConnections()}
  >&#x27F3;</button>

  <button
    class="control debug"
    type="button"
    title={t("script.newHint")}
    disabled={!w.connectionId || w.working > 0}
    onclick={() => w.newScript()}
  >
    <span aria-hidden="true">+</span>
    <span class="label">{t("script.new")}</span>
  </button>

  {#if engineLabel}
    <span class="badge" class:attention={engineBehind}>
      {engineLabel}
    </span>
    {#if engineBehind}
      <button
        class="control"
        type="button"
        title={t("engine.installHint")}
        disabled={w.working > 0}
        onclick={() => void w.deployEngine()}
      >{w.engine?.installed ? t("engine.upgrade") : t("engine.install")}</button>
    {/if}
  {/if}

  <span class="spacer"></span>

  <div class="options-wrap">
    <button
      class="control debug"
      class:active-opt={w.options.rollbackOnFinish || w.options.pauseOnCaughtError === false || (w.options.instrumentScope && w.options.instrumentScope !== "lazy")}
      type="button"
      title={t("debug.options")}
      onclick={() => (optionsOpen = !optionsOpen)}
    >
      <svg class="sign" viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true">
        <circle cx="8" cy="8" r="2.4" />
        <path d="M8 1.8v1.6M8 12.6v1.6M1.8 8h1.6M12.6 8h1.6M3.6 3.6l1.1 1.1M11.3 11.3l1.1 1.1M12.4 3.6l-1.1 1.1M4.7 11.3l-1.1 1.1" />
      </svg>
      <span class="label">{t("debug.options")}</span>
    </button>

    {#if optionsOpen}
      <div class="options-pop" role="dialog" aria-label={t("debug.options")}>
        <label class="opt-item" title={t("debug.options.pauseCaughtHint")}>
          <input
            type="checkbox"
            checked={w.options.pauseOnCaughtError !== false}
            onchange={(e) => w.updateOptions({ pauseOnCaughtError: e.currentTarget.checked })}
          />
          <div>
            <div class="opt-name">{t("debug.options.pauseCaught")}</div>
            <div class="opt-desc">{t("debug.options.pauseCaughtHint")}</div>
          </div>
        </label>

        <label class="opt-item" title={t("debug.options.pauseExitHint")}>
          <input
            type="checkbox"
            checked={w.options.pauseOnExit !== false}
            onchange={(e) => w.updateOptions({ pauseOnExit: e.currentTarget.checked })}
          />
          <div>
            <div class="opt-name">{t("debug.options.pauseExit")}</div>
            <div class="opt-desc">{t("debug.options.pauseExitHint")}</div>
          </div>
        </label>

        <label class="opt-item" title={t("debug.options.rollbackHint")}>
          <input
            type="checkbox"
            checked={w.options.rollbackOnFinish === true}
            onchange={(e) => w.updateOptions({ rollbackOnFinish: e.currentTarget.checked })}
          />
          <div>
            <div class="opt-name">{t("debug.options.rollback")}</div>
            <div class="opt-desc">{t("debug.options.rollbackHint")}</div>
          </div>
        </label>

        <div class="opt-block">
          <span class="opt-name">{t("debug.options.scope")}</span>
          <select
            class="control full"
            value={w.options.instrumentScope ?? "lazy"}
            onchange={(e) => w.updateOptions({ instrumentScope: e.currentTarget.value as InstrumentScope })}
          >
            <option value="lazy">{t("debug.options.scope.lazy")}</option>
            <option value="all">{t("debug.options.scope.all")}</option>
            <option value="breakpoints">{t("debug.options.scope.breakpoints")}</option>
            <option value="entry">{t("debug.options.scope.entry")}</option>
          </select>
        </div>

        <div class="opt-block">
          <span class="opt-name">{t("debug.options.maxRows")}</span>
          <select
            class="control full"
            value={String(w.options.maxResultRows ?? 500)}
            onchange={(e) => w.updateOptions({ maxResultRows: Number(e.currentTarget.value) || 500 })}
          >
            <option value="500">500</option>
            <option value="1000">1000</option>
            <option value="2000">2000</option>
            <option value="5000">5000</option>
          </select>
        </div>

        {#if w.active?.unit && !w.debug.live}
          <div class="opt-block">
            <button
              class="control full"
              type="button"
              onclick={() => {
                optionsOpen = false;
                if (w.active) w.debug.openConfigPrompt(w.active);
              }}
            >{t("tree.menu.configParams")}</button>
          </div>
        {/if}

        {#if w.engine?.installed && !w.debug.live}
          <div class="opt-block">
            <button
              class="control full danger-btn"
              type="button"
              disabled={w.working > 0}
              title={t("engine.uninstallHint")}
              onclick={() => {
                optionsOpen = false;
                void w.uninstallEngine();
              }}
            >{t("engine.uninstall", { schema: w.engine.schema })}</button>
          </div>
        {/if}
      </div>
    {/if}
  </div>

  {#if canAttach}
    <button
      class="control debug attach-btn"
      type="button"
      title={t("debug.attachHint")}
      onclick={() => w.active && void w.debug.startAttach(w.active, "continue")}
    >
      <svg class="sign" viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.5" aria-hidden="true">
        <circle cx="8" cy="8" r="2.2" fill="currentColor" stroke="none" />
        <path d="M4.6 4.6a4.8 4.8 0 0 0 0 6.8M11.4 4.6a4.8 4.8 0 0 1 0 6.8" />
        <path d="M2.5 2.5a7.8 7.8 0 0 0 0 11M13.5 2.5a7.8 7.8 0 0 1 0 11" />
      </svg>
      <span class="label">{t("debug.attach")}</span>
    </button>
  {/if}

  {#if canDiagnose}
    <button
      class="control debug ai-btn"
      type="button"
      title={t("ai.diagnoseHint")}
      onclick={() => void w.diagnoseWithAi()}
    >
      <span aria-hidden="true">✦</span>
      <span class="label">{t("ai.diagnose")}</span>
    </button>
  {/if}

  <div class="debug-bar" role="toolbar" aria-label={t("debug.commands")}>
    {#each commands as item (item.command)}
      <button
        class="control debug"
        class:run={item.command === "run"}
        type="button"
        disabled={item.why !== ""}
        title="{item.hint} ({item.shortcut}){item.why ? `\n${item.why}` : ''}"
        onclick={() => w.debug.run(item.command, w.active)}
      >
        {@render sign(item.command)}
        <span class="label">{item.label}</span>
      </button>
    {/each}
  </div>
</header>

<style>
  .toolbar {
    flex: none;
    display: flex;
    align-items: center;
    gap: 8px;
    height: 42px;
    padding: 0 10px;
    border-bottom: var(--line);
    background: var(--card);
  }

  .brand {
    margin-right: 4px;
    font-size: 13px;
    font-weight: 600;
    white-space: nowrap;
  }

  .field {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
  }

  .field-label {
    color: var(--muted-fg);
    font-size: 12px;
    white-space: nowrap;
  }

  .options-wrap {
    position: relative;
    flex: none;
  }

  .active-opt {
    border-color: color-mix(in srgb, var(--primary) 55%, var(--border));
    color: var(--primary);
  }

  .options-pop {
    position: absolute;
    right: 0;
    top: calc(100% + 6px);
    z-index: 25;
    width: 310px;
    padding: 10px 12px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 12px 30px color-mix(in srgb, #000 22%, transparent);
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .opt-item {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    cursor: pointer;
  }

  .opt-item input {
    margin-top: 2px;
    accent-color: var(--primary);
  }

  .opt-name {
    font-size: 12px;
    font-weight: 500;
    color: var(--fg);
  }

  .opt-desc {
    margin-top: 2px;
    font-size: 11px;
    line-height: 1.35;
    color: var(--muted-fg);
  }

  .opt-block {
    display: flex;
    flex-direction: column;
    gap: 4px;
    padding-top: 6px;
    border-top: var(--line);
  }

  .full {
    width: 100%;
    max-width: none;
  }

  .danger-btn {
    color: var(--destructive);
    border-color: color-mix(in srgb, var(--destructive) 40%, var(--border));
  }

  .ai-btn {
    border-color: color-mix(in srgb, var(--primary) 40%, var(--border));
    color: var(--primary);
  }

  .attach-btn {
    border-color: color-mix(in srgb, var(--warning) 45%, var(--border));
    color: var(--warning);
  }

  .debug-bar {
    flex: none;
    display: flex;
    align-items: center;
    gap: 4px;
    padding-left: 8px;
    border-left: var(--line);
  }

  .debug {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    white-space: nowrap;
  }

  .debug.run:not(:disabled) {
    color: var(--primary-fg);
    background: var(--primary);
    border-color: var(--primary);
  }

  .debug.run:not(:disabled):hover {
    background: color-mix(in srgb, var(--primary) 86%, var(--fg));
  }

  .sign {
    flex: none;
  }

  @media (max-width: 1260px) {
    .label {
      display: none;
    }
  }
</style>
