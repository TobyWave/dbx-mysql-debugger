<script lang="ts">
  import { onMount } from "svelte";
  import BottomDebugDock from "./components/BottomDebugDock.svelte";
  import DebugPanels from "./components/DebugPanels.svelte";
  import ExplainDialog from "./components/ExplainDialog.svelte";
  import NoticeBar from "./components/NoticeBar.svelte";
  import ObjectTree from "./components/ObjectTree.svelte";
  import ParameterDialog from "./components/ParameterDialog.svelte";
  import QuickConnectDialog from "./components/QuickConnectDialog.svelte";
  import ReferencesDialog from "./components/ReferencesDialog.svelte";
  import ResultsPanel from "./components/ResultsPanel.svelte";
  import SourcePane from "./components/SourcePane.svelte";
  import StatusBar from "./components/StatusBar.svelte";
  import TablePreviewDialog from "./components/TablePreviewDialog.svelte";
  import Toolbar from "./components/Toolbar.svelte";
  import { commandFor } from "./lib/debug.svelte";
  import { t } from "./lib/i18n.svelte";
  import { workbench as w } from "./lib/workbench.svelte";

  const textControls = ["INPUT", "SELECT", "TEXTAREA"];

  function onKeydown(event: KeyboardEvent): void {
    const target = event.target;
    const typing = target instanceof HTMLElement
      && (target.isContentEditable || textControls.indexOf(target.tagName) >= 0);

    if ((event.ctrlKey || event.metaKey) && !event.shiftKey && !event.altKey && event.key.toLowerCase() === "b") {
      if (!w.debug.prompt && !w.quickConnectPrompt && !typing) {
        event.preventDefault();
        w.updateLayout({ treeCollapsed: !w.layout.treeCollapsed });
        return;
      }
    }

    const command = commandFor(event);
    if (!command) return;
    // A key of the debugger is never left to the host or the page: F5 would reload it.
    event.preventDefault();
    if (w.debug.prompt || w.quickConnectPrompt || typing) return;
    w.debug.run(command, w.active);
  }

  function resizeTree(event: PointerEvent): void {
    event.preventDefault();
    const startX = event.clientX;
    const startW = w.layout.treeWidth;
    const onMove = (e: PointerEvent) => {
      w.updateLayout({ treeWidth: Math.max(160, Math.min(520, startW + (e.clientX - startX))) });
    };
    const onUp = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
    };
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
  }

  function resizePanels(event: PointerEvent): void {
    event.preventDefault();
    const startX = event.clientX;
    const startW = w.layout.panelWidth;
    const onMove = (e: PointerEvent) => {
      w.updateLayout({ panelWidth: Math.max(220, Math.min(600, startW - (e.clientX - startX))) });
    };
    const onUp = () => {
      window.removeEventListener("pointermove", onMove);
      window.removeEventListener("pointerup", onUp);
    };
    window.addEventListener("pointermove", onMove);
    window.addEventListener("pointerup", onUp);
  }

  onMount(() => {
    void w.boot();
  });
</script>

<svelte:window onkeydown={onKeydown} />

<svelte:head><title>{t("app.title")}</title></svelte:head>

{#if !w.inHost}
  <div class="gate"><p>{t("app.noHost")}</p></div>
{:else if !w.ready}
  <div class="gate" role="status">
    <p>{w.bootFailure || t("app.loading")}</p>
  </div>
{:else}
  <div class="shell">
    <Toolbar />
    <NoticeBar />
    <main class="workspace">
      {#if !w.layout.treeCollapsed}
        <ObjectTree />
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <div class="splitter" onpointerdown={resizeTree}></div>
      {:else}
        <div class="tree-rail">
          <button
            type="button"
            class="rail-btn"
            title={t("tree.showHint")}
            aria-label={t("tree.showHint")}
            onclick={() => w.updateLayout({ treeCollapsed: false })}
          >»</button>
        </div>
      {/if}
      <div class="center-col">
        <SourcePane />
        {#if w.layout.dockPosition === "bottom"}
          <BottomDebugDock />
        {:else}
          <ResultsPanel />
        {/if}
      </div>
      {#if w.layout.dockPosition === "right"}
        <!-- svelte-ignore a11y_no_static_element_interactions -->
        <div class="splitter" onpointerdown={resizePanels}></div>
        <DebugPanels />
      {/if}
    </main>
    <StatusBar />
  </div>
  {#if w.debug.prompt}
    {#key w.debug.prompt}
      <ParameterDialog prompt={w.debug.prompt} />
    {/key}
  {/if}
  {#if w.quickConnectPrompt}
    {#key w.quickConnectPrompt}
      <QuickConnectDialog prompt={w.quickConnectPrompt} />
    {/key}
  {/if}
  {#if w.tablePreview}
    <TablePreviewDialog preview={w.tablePreview} />
  {/if}
  {#if w.explainPlan}
    <ExplainDialog plan={w.explainPlan} />
  {/if}
  {#if w.referencesResult}
    <ReferencesDialog result={w.referencesResult} />
  {/if}
{/if}
