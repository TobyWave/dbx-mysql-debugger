<script lang="ts">
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";
  import BreakpointsPanel from "./BreakpointsPanel.svelte";
  import CallStackPanel from "./CallStackPanel.svelte";
  import ResultsPanel from "./ResultsPanel.svelte";
  import VariablesPanel from "./VariablesPanel.svelte";
  import WatchesPanel from "./WatchesPanel.svelte";

  type LeftTab = "variables" | "watches" | "results";
  type RightTab = "breakpoints" | "callStack";

  let leftTab = $state<LeftTab>("variables");
  let rightTab = $state<RightTab>("breakpoints");
  let splitContainer: HTMLDivElement | undefined = $state();

  const session = $derived(w.debug.snapshot);
  const top = $derived(session?.pause?.stack[0] ?? null);
  const error = $derived(top?.isError ? top : null);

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
    if (session.status === "listening") {
      const entry = session.units?.find((u) => u.id === 1);
      return {
        text: entry ? t("debug.attachListening", { routine: `${entry.database}.${entry.name}` }) : t("status.debug.listening"),
        tone: "listening",
      };
    }
    return { text: t(`status.debug.${session.status === "starting" ? "starting" : "running"}`), tone: session.status };
  });

  const varCount = $derived(w.debug.activeVariables.length);
  const watchCount = $derived(w.activeWatches.length);
  const stackCount = $derived(w.debug.paused ? (session?.pause?.stack.length ?? 0) : 0);
  const bpCount = $derived.by(() => {
    const seen = new Set<string>();
    let total = 0;
    for (const tab of w.tabs) {
      seen.add(tab.key);
      total += tab.breakpoints.length;
    }
    for (const [k, list] of Object.entries(w.savedBreakpoints)) {
      if (!seen.has(k)) total += list.length;
    }
    return total;
  });
  const resultCount = $derived(
    (session?.result?.results.length ?? session?.liveResults?.length ?? 0)
    + (session?.result?.outputs.length ?? 0)
    + ((session?.timings?.length ?? 0) > 0 ? 1 : 0),
  );

  // Auto-switch tabs smartly on pause / finish just like dbForge.
  let lastStatus = "";
  let lastSeq = -1;
  $effect(() => {
    const st = session?.status ?? "";
    const seq = session?.seq ?? -1;
    if (st === lastStatus && seq === lastSeq) return;
    const prev = lastStatus;
    lastStatus = st;
    lastSeq = seq;

    if (st === "paused") {
      if (leftTab === "results") leftTab = "variables";
      if ((session?.pause?.stack.length ?? 0) > 1) rightTab = "callStack";
    } else if (st === "ended" && prev !== "ended" && session?.result) {
      const r = session.result;
      if (r.results.length > 0 || r.outputs.length > 0 || r.outcome === "failed" || (session.timings?.length ?? 0) > 0) {
        leftTab = "results";
      }
    }
  });

  function startResizeHeight(event: PointerEvent): void {
    event.preventDefault();
    const startY = event.clientY;
    const startHeight = w.layout.bottomHeight;
    const onMove = (e: PointerEvent) => {
      const next = Math.max(130, Math.min(560, startHeight - (e.clientY - startY)));
      w.updateLayout({ bottomHeight: next, bottomOpen: true });
    };
    const onUp = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
    };
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
  }

  function startResizeSplit(event: PointerEvent): void {
    event.preventDefault();
    if (!splitContainer) return;
    const rect = splitContainer.getBoundingClientRect();
    const onMove = (e: PointerEvent) => {
      if (rect.width <= 0) return;
      const ratio = (e.clientX - rect.left) / rect.width;
      w.updateLayout({ bottomSplitRatio: Math.max(0.25, Math.min(0.75, ratio)) });
    };
    const onUp = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
    };
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
  }
</script>

<section class="bottom-dock" class:open={w.layout.bottomOpen} aria-label={t("status.debug")}>
  {#if w.layout.bottomOpen}
    <!-- svelte-ignore a11y_no_static_element_interactions -->
    <div class="resizer-h" onpointerdown={startResizeHeight}></div>
  {/if}

  <header class="dock-bar">
    <button
      type="button"
      class="dock-toggle"
      title={t("panel.dock.toggle")}
      onclick={() => w.updateLayout({ bottomOpen: !w.layout.bottomOpen })}
    >
      <span class="arrow">{w.layout.bottomOpen ? "▾" : "▸"}</span>
    </button>

    <span class="session {summary.tone}">
      <span class="dot" aria-hidden="true"></span>
      <span class="text">{summary.text}</span>
      {#if session?.status === "paused" && stackCount > 1}
        <span class="muted">{t("debug.frames", { count: stackCount })}</span>
      {/if}
    </span>

    {#if !w.layout.bottomOpen}
      <div class="collapsed-tabs">
        <button type="button" class="mini-tab" onclick={() => { leftTab = "variables"; w.updateLayout({ bottomOpen: true }); }}>
          {t("panel.variables")}{#if varCount > 0} ({varCount}){/if}
        </button>
        <button type="button" class="mini-tab" onclick={() => { leftTab = "watches"; w.updateLayout({ bottomOpen: true }); }}>
          {t("panel.watches")}{#if watchCount > 0} ({watchCount}){/if}
        </button>
        <button type="button" class="mini-tab" onclick={() => { leftTab = "results"; w.updateLayout({ bottomOpen: true }); }}>
          {t("panel.results")}{#if resultCount > 0} ({resultCount}){/if}
        </button>
        <button type="button" class="mini-tab" onclick={() => { rightTab = "breakpoints"; w.updateLayout({ bottomOpen: true }); }}>
          {t("panel.breakpoints")}{#if bpCount > 0} ({bpCount}){/if}
        </button>
        <button type="button" class="mini-tab" onclick={() => { rightTab = "callStack"; w.updateLayout({ bottomOpen: true }); }}>
          {t("panel.callStack")}{#if stackCount > 0} ({stackCount}){/if}
        </button>
      </div>
    {/if}

    <span class="spacer"></span>

    <button
      type="button"
      class="layout-btn"
      title={t("panel.dock.toRight")}
      aria-label={t("panel.dock.toRight")}
      onclick={() => w.updateLayout({ dockPosition: "right" })}
    >
      <svg viewBox="0 0 16 16" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.4" aria-hidden="true">
        <rect x="2" y="2.5" width="12" height="11" rx="1.5" />
        <path d="M10 2.5v11" />
      </svg>
    </button>
  </header>

  {#if w.layout.bottomOpen}
    {#if error}
      <div class="error-strip">
        {#if error.errorCode !== null}<span class="code">{error.errorCode} {error.sqlState}</span>{/if}
        <span class="err-msg">{error.message}</span>
        {#if w.aiAvailable}
          <button class="ai-err-btn" type="button" onclick={() => void w.diagnoseWithAi()}>
            ✦ {t("ai.diagnose")}
          </button>
        {/if}
      </div>
    {/if}

    <div
      class="split-body"
      bind:this={splitContainer}
      style:height="{w.layout.bottomHeight}px"
    >
      <div class="pane pane-left" style:flex-basis="{Math.round(w.layout.bottomSplitRatio * 1000) / 10}%">
        <div class="pane-tabs" role="tablist">
          <button
            type="button"
            role="tab"
            class="pane-tab"
            class:active={leftTab === "variables"}
            aria-selected={leftTab === "variables"}
            onclick={() => (leftTab = "variables")}
          >
            {t("panel.variables")}
            {#if w.debug.paused}<span class="cnt">{varCount}</span>{/if}
          </button>
          <button
            type="button"
            role="tab"
            class="pane-tab"
            class:active={leftTab === "watches"}
            aria-selected={leftTab === "watches"}
            onclick={() => (leftTab = "watches")}
          >
            {t("panel.watches")}
            {#if watchCount > 0}<span class="cnt">{watchCount}</span>{/if}
          </button>
          <button
            type="button"
            role="tab"
            class="pane-tab"
            class:active={leftTab === "results"}
            aria-selected={leftTab === "results"}
            onclick={() => (leftTab = "results")}
          >
            {t("panel.results")}
            {#if resultCount > 0}<span class="cnt">{resultCount}</span>{/if}
          </button>
        </div>
        <div class="pane-content" class:no-scroll={leftTab === "results"}>
          {#if leftTab === "variables"}
            <VariablesPanel />
          {:else if leftTab === "watches"}
            <WatchesPanel />
          {:else}
            <ResultsPanel embedded />
          {/if}
        </div>
      </div>

      <!-- svelte-ignore a11y_no_static_element_interactions -->
      <div class="split-v" onpointerdown={startResizeSplit}></div>

      <div class="pane pane-right">
        <div class="pane-tabs" role="tablist">
          <button
            type="button"
            role="tab"
            class="pane-tab"
            class:active={rightTab === "breakpoints"}
            aria-selected={rightTab === "breakpoints"}
            onclick={() => (rightTab = "breakpoints")}
          >
            {t("panel.breakpoints")}
            {#if bpCount > 0}<span class="cnt">{bpCount}</span>{/if}
          </button>
          <button
            type="button"
            role="tab"
            class="pane-tab"
            class:active={rightTab === "callStack"}
            aria-selected={rightTab === "callStack"}
            onclick={() => (rightTab = "callStack")}
          >
            {t("panel.callStack")}
            {#if stackCount > 0}<span class="cnt">{stackCount}</span>{/if}
          </button>
        </div>
        <div class="pane-content">
          {#if rightTab === "breakpoints"}
            <BreakpointsPanel />
          {:else}
            <CallStackPanel />
          {/if}
        </div>
      </div>
    </div>
  {/if}
</section>

<style>
  .bottom-dock {
    flex: none;
    display: flex;
    flex-direction: column;
    border-top: var(--line);
    background: var(--card);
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

  .dock-bar {
    flex: none;
    display: flex;
    align-items: center;
    gap: 8px;
    height: 27px;
    padding: 0 8px;
    background: var(--card);
    border-bottom: var(--line);
  }

  .bottom-dock:not(.open) .dock-bar {
    border-bottom: 0;
  }

  .dock-toggle,
  .layout-btn {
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

  .dock-toggle:hover,
  .layout-btn:hover {
    background: var(--muted);
    color: var(--fg);
  }

  .arrow {
    font-size: 12px;
    line-height: 1;
  }

  .session {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    font-size: 12px;
    font-weight: 600;
    min-width: 0;
  }

  .session .text {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .dot {
    flex: none;
    width: 7px;
    height: 7px;
    border-radius: 50%;
    background: var(--border);
  }

  .session.paused .dot { background: var(--warning); }
  .session.starting .dot,
  .session.running .dot { background: var(--primary); }
  .session.finished .dot { background: var(--success); }
  .session.error .dot,
  .session.failed .dot { background: var(--destructive); }
  .session.error,
  .session.failed { color: var(--destructive); }

  .collapsed-tabs {
    display: flex;
    align-items: center;
    gap: 4px;
    margin-left: 6px;
  }

  .mini-tab {
    height: 20px;
    padding: 0 7px;
    border: 1px solid transparent;
    border-radius: 4px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .mini-tab:hover {
    background: var(--muted);
    color: var(--fg);
  }

  .error-strip {
    flex: none;
    display: flex;
    align-items: center;
    gap: 8px;
    padding: 4px 10px;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--destructive) 9%, var(--card));
    color: var(--destructive);
    font-size: 12px;
  }

  .error-strip .code {
    flex: none;
    font-family: var(--mono);
    font-size: 11.5px;
    font-weight: 600;
  }

  .err-msg {
    flex: 1;
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .ai-err-btn {
    flex: none;
    height: 20px;
    padding: 0 7px;
    border: 1px solid color-mix(in srgb, var(--primary) 50%, var(--border));
    border-radius: 4px;
    background: var(--card);
    color: var(--primary);
    font-size: 11px;
  }

  .split-body {
    display: flex;
    min-height: 0;
    overflow: hidden;
    background: var(--bg);
  }

  .pane {
    min-width: 0;
    min-height: 0;
    display: flex;
    flex-direction: column;
    background: var(--card);
  }

  .pane-left {
    flex: 0 0 auto;
  }

  .pane-right {
    flex: 1 1 0;
  }

  .split-v {
    flex: 0 0 4px;
    cursor: col-resize;
    background: var(--border);
    background-clip: content-box;
    padding: 0 1.5px;
  }

  .split-v:hover {
    background: var(--primary);
    padding: 0 1px;
  }

  .pane-tabs {
    flex: none;
    display: flex;
    align-items: center;
    gap: 2px;
    height: 27px;
    padding: 0 6px;
    border-bottom: var(--line);
    background: var(--bg);
  }

  .pane-tab {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    height: 26px;
    padding: 0 9px;
    border: 0;
    border-bottom: 2px solid transparent;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11.5px;
    font-weight: 500;
  }

  .pane-tab:hover {
    color: var(--fg);
  }

  .pane-tab.active {
    color: var(--fg);
    font-weight: 600;
    border-bottom-color: var(--primary);
    background: var(--card);
  }

  .cnt {
    padding: 0 5px;
    border-radius: 999px;
    background: var(--muted);
    color: var(--muted-fg);
    font-size: 10px;
    font-family: var(--mono);
  }

  .pane-content {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    display: flex;
    flex-direction: column;
  }

  .pane-content.no-scroll {
    overflow: hidden;
  }

  /* Inside bottom dock tabs, hide the redundant uppercase h2 title on single-panel tabs where tabs already name them,
     while keeping toolbars (filter input, current/all scope switch, enable/clear buttons) visible! */
  .pane-content :global(.panel) {
    border-bottom: 0;
    flex: 1;
    display: flex;
    flex-direction: column;
    min-height: 0;
  }
</style>
