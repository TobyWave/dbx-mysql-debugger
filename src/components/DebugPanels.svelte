<script lang="ts">
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";
  import BreakpointsPanel from "./BreakpointsPanel.svelte";
  import CallStackPanel from "./CallStackPanel.svelte";
  import VariablesPanel from "./VariablesPanel.svelte";
  import WatchesPanel from "./WatchesPanel.svelte";

  const session = $derived(w.debug.snapshot);
  const top = $derived(session?.pause?.stack[0] ?? null);

  const summary = $derived.by(() => {
    if (!session) return { text: t("status.debug.idle"), tone: "idle" };
    if (session.status === "paused") {
      return top
        ? { text: t(top.isError ? "debug.errorAt" : "debug.at", { line: top.line ?? "?" }), tone: top.isError ? "error" : "paused" }
        : { text: t("status.debug.paused"), tone: "paused" };
    }
    if (session.status === "ended") {
      return session.result
        ? { text: `${t("status.debug.stopped")}: ${t(`debug.outcome.${session.result.outcome}`)}`, tone: session.result.outcome }
        : { text: t("status.debug.stopped"), tone: "stopped" };
    }
    return { text: t(`status.debug.${session.status === "starting" ? "starting" : "running"}`), tone: session.status };
  });

  const error = $derived(top?.isError ? top : null);
</script>

<aside class="panels" style:flex-basis="{w.layout.panelWidth}px" aria-label={t("status.debug")}>
  <p class="session {summary.tone}">
    <span class="dot" aria-hidden="true"></span>
    <span class="text">{summary.text}</span>
    {#if session?.status === "paused" && (session.pause?.stack.length ?? 0) > 1}
      <span class="muted">{t("debug.frames", { count: session.pause?.stack.length ?? 0 })}</span>
    {/if}
    <button
      type="button"
      class="dock-switch"
      title={t("panel.dock.toBottom")}
      aria-label={t("panel.dock.toBottom")}
      onclick={() => w.updateLayout({ dockPosition: "bottom", bottomOpen: true })}
    >
      <svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.4" aria-hidden="true">
        <rect x="2" y="2.5" width="12" height="11" rx="1.5" />
        <path d="M2 9.5h12" />
      </svg>
    </button>
  </p>

  {#if error}
    <div class="error">
      {#if error.errorCode !== null}<span class="code">{error.errorCode} {error.sqlState}</span>{/if}
      <span>{error.message}</span>
      {#if w.aiAvailable}
        <button class="ai-err-btn" type="button" onclick={() => void w.diagnoseWithAi()}>
          ✦ {t("ai.diagnose")}
        </button>
      {/if}
    </div>
  {/if}

  <VariablesPanel />
  <WatchesPanel />
  <CallStackPanel />
  <BreakpointsPanel />
</aside>

<style>
  .panels {
    flex: 0 0 auto;
    display: flex;
    flex-direction: column;
    min-width: 220px;
    max-width: 600px;
    overflow-y: auto;
    background: var(--card);
  }

  .session {
    flex: none;
    display: flex;
    align-items: center;
    gap: 8px;
    margin: 0;
    padding: 6px 10px;
    border-bottom: var(--line);
    font-size: 12px;
    font-weight: 600;
  }

  .session .text {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .dot {
    flex: none;
    width: 8px;
    height: 8px;
    border-radius: 50%;
    background: var(--border);
  }

  .session.paused .dot {
    background: var(--warning);
  }

  .session.starting .dot,
  .session.running .dot {
    background: var(--primary);
    animation: pulse 1.2s ease-in-out infinite;
  }

  .session.finished .dot {
    background: var(--success);
  }

  .session.error .dot,
  .session.failed .dot {
    background: var(--destructive);
  }

  .session.stopped .dot,
  .session.notStarted .dot {
    background: var(--muted-fg);
  }

  .session.error,
  .session.failed {
    color: var(--destructive);
  }

  @keyframes pulse {
    50% {
      opacity: 0.35;
    }
  }

  .error {
    flex: none;
    display: flex;
    flex-direction: column;
    align-items: flex-start;
    gap: 4px;
    margin: 0;
    padding: 6px 10px;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--destructive) 9%, var(--card));
    color: var(--destructive);
    font-size: 12px;
    word-break: break-word;
  }

  .code {
    font-family: var(--mono);
    font-size: 11.5px;
  }

  .ai-err-btn {
    margin-top: 2px;
    height: 22px;
    padding: 0 8px;
    border: 1px solid color-mix(in srgb, var(--primary) 50%, var(--border));
    border-radius: 4px;
    background: var(--card);
    color: var(--primary);
    font-size: 11.5px;
  }

  .ai-err-btn:hover {
    background: var(--muted);
  }

  .dock-switch {
    flex: none;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 22px;
    height: 22px;
    padding: 0;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--muted-fg);
  }

  .dock-switch:hover {
    background: var(--muted);
    color: var(--fg);
  }
</style>
