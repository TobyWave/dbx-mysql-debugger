<script lang="ts">
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  let focused = $state(typeof document === "undefined" ? false : document.hasFocus());

  const debugText = $derived.by(() => {
    const session = w.debug.snapshot;
    if (!session) return t("status.debug.idle");
    if (session.status === "paused") {
      const top = session.pause?.stack[0];
      const base = top ? t(top.isError ? "debug.errorAt" : "debug.at", { line: top.line ?? "?" }) : t("status.debug.paused");
      const stepMs = session.pause?.stepElapsedMs;
      return typeof stepMs === "number" ? `${base} · ${t("debug.stepElapsed", { ms: stepMs })}` : base;
    }
    if (session.status === "ended") {
      return `${t("status.debug.stopped")}: ${session.result ? t(`debug.outcome.${session.result.outcome}`) : ""}`;
    }
    if (session.progress) {
      const { phase, current, total, detail } = session.progress;
      if (phase === "replacing") {
        return t("status.debug.progress.replacing", { current, total, detail: detail ?? "" });
      }
      if (phase === "loading_callee") {
        return t("status.debug.progress.loadingCallee", { detail: detail ?? "" });
      }
    }
    if (session.status === "listening") {
      const entry = session.units?.find((u) => u.id === 1);
      return entry
        ? t("debug.attachListening", { routine: `${entry.database}.${entry.name}` })
        : t("status.debug.listening");
    }
    return t(session.status === "starting" ? "status.debug.starting" : "status.debug.running");
  });
</script>

<svelte:window onfocus={() => (focused = true)} onblur={() => (focused = false)} />

<footer class="statusbar">
  <span class="spinner" class:visible={w.working > 0 || w.debug.busy} aria-hidden="true"></span>
  <span role="status">{w.working > 0 || w.debug.busy ? t("status.working") : t("status.ready")}</span>
  {#if w.debug.live && !focused}
    <span class="sep" aria-hidden="true"></span>
    <span class="unfocused">{t("status.unfocused")}</span>
  {/if}
  {#if w.server}
    <span class="sep" aria-hidden="true"></span>
    <span>{t("status.server")}: {w.server.dialect === "mariadb" ? "MariaDB" : "MySQL"} {w.server.version}</span>
    <span class="sep" aria-hidden="true"></span>
    <span class="truncate">{w.server.currentUser}</span>
    {#if w.server.logBin}<span class="flag attention">{t("status.logBin")}</span>{/if}
    {#if w.server.readOnly}<span class="flag">{t("status.readOnly")}</span>{/if}
  {/if}
  {#if w.options.rollbackOnFinish}
    <span class="flag sandbox">{t("status.rollbackOn")}</span>
  {/if}
  {#if w.debug.snapshot}
    <span class="sep" aria-hidden="true"></span>
    <span class="debug {w.debug.snapshot.status}">{t("status.debug")}: {debugText}</span>
  {/if}
</footer>

<style>
  .statusbar {
    flex: none;
    display: flex;
    align-items: center;
    gap: 10px;
    height: 24px;
    padding: 0 12px;
    border-top: var(--line);
    background: var(--card);
    color: var(--muted-fg);
    font-size: 11.5px;
    white-space: nowrap;
  }

  .spinner {
    flex: none;
    width: 10px;
    height: 10px;
    border: 1.5px solid var(--border);
    border-top-color: var(--primary);
    border-radius: 50%;
    opacity: 0;
  }

  .spinner.visible {
    opacity: 1;
    animation: spin 700ms linear infinite;
  }

  @keyframes spin {
    to {
      transform: rotate(360deg);
    }
  }

  .sep {
    width: 1px;
    height: 12px;
    background: var(--border);
  }

  .truncate {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .flag.sandbox {
    color: var(--primary);
    background: color-mix(in srgb, var(--primary) 15%, transparent);
  }

  .debug {
    margin-left: auto;
    color: var(--fg);
  }

  .debug.paused {
    color: var(--warning);
  }

  .debug.listening {
    color: var(--primary);
    font-weight: 500;
  }

  .unfocused {
    color: var(--warning);
  }
</style>
