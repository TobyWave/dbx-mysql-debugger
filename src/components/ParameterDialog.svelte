<script lang="ts">
  import type { Action } from "svelte/action";
  import type { InstrumentScope, ParameterSpec } from "../lib/api";
  import { mapParsedCallToArguments, parseCallStatement } from "../lib/callParser";
  import type { Arguments, StartPrompt } from "../lib/debug.svelte";
  import { t } from "../lib/i18n.svelte";
  import { workbench as w } from "../lib/workbench.svelte";

  let { prompt }: { prompt: StartPrompt } = $props();

  interface Field {
    parameter: ParameterSpec;
    text: string;
    isNull: boolean;
  }

  const isFunction = $derived(prompt.tab.kind === "FUNCTION");
  const isTrigger = $derived(prompt.tab.kind === "TRIGGER");
  const allParams = $derived(prompt.tab.unit?.parameters ?? []);
  const outputs = $derived(allParams.filter((parameter) => parameter.direction === "out"));
  const savedStore = $derived(w.getRoutineParams(prompt.tab.key));

  function defaultTriggerSql(): string {
    const saved = w.getRoutineParams(prompt.tab.key)?.preambleSql;
    if (saved?.trim()) return saved;
    const trg = w.objects?.triggers[prompt.tab.database]?.find((item) => item.name === prompt.tab.name);
    if (!trg) return "UPDATE `table_name` SET `col` = 'val' WHERE id = 1;";
    const tbl = `\`${trg.table}\``;
    const ev = trg.event.toUpperCase();
    if (ev === "INSERT") return `INSERT INTO ${tbl} () VALUES ();`;
    if (ev === "DELETE") return `DELETE FROM ${tbl} WHERE id = 1;`;
    return `UPDATE ${tbl} SET \`col\` = \`col\` WHERE id = 1;`;
  }

  function initialFields(): Field[] {
    const last = w.getRoutineParams(prompt.tab.key)?.last;
    return (prompt.tab.unit?.parameters ?? [])
      .filter((parameter) => parameter.direction !== "out")
      .map((parameter) => {
        if (last && parameter.name in last) {
          const val = last[parameter.name];
          return { parameter, text: val ?? "", isNull: val === null };
        }
        return { parameter, text: "", isNull: true };
      });
  }

  function initialPreamble(): string {
    return prompt.tab.kind === "TRIGGER" ? "" : (w.getRoutineParams(prompt.tab.key)?.preambleSql ?? "");
  }

  function initialTriggerSql(): string {
    return prompt.tab.kind === "TRIGGER" ? defaultTriggerSql() : "";
  }

  function initialPreambleOpen(): boolean {
    return initialPreamble().trim().length > 0 || (prompt.tab.kind !== "TRIGGER" && initialFields().length === 0);
  }

  const fields = $state<Field[]>(initialFields());
  let pasteOpen = $state(false);
  let pasteText = $state("");
  let pasteError = $state("");
  let presetName = $state("");
  let savingPreset = $state(false);
  let preambleSql = $state(initialPreamble());
  let triggerSql = $state(initialTriggerSql());
  let preambleOpen = $state(initialPreambleOpen());

  const argumentsOf = (): Arguments => Object.fromEntries(
    fields.map((field) => [field.parameter.name, field.isNull ? null : field.text]),
  );

  function applyArgs(args: Arguments): void {
    for (const field of fields) {
      if (field.parameter.name in args) {
        const val = args[field.parameter.name];
        field.text = val ?? "";
        field.isNull = val === null;
      }
    }
  }

  function applyPastedCall(): void {
    const parsed = parseCallStatement(pasteText);
    if (!parsed) {
      pasteError = t("params.pasteInvalid");
      return;
    }
    pasteError = "";
    applyArgs(mapParsedCallToArguments(parsed, allParams));
    pasteOpen = false;
    pasteText = "";
  }

  function saveCurrentPreset(): void {
    if (!presetName.trim()) return;
    w.saveParamPreset(prompt.tab.key, presetName, argumentsOf());
    presetName = "";
    savingPreset = false;
  }

  function formatHistoryPreview(args: Arguments): string {
    const vals = Object.values(args).slice(0, 3).map((v) => (v === null ? "NULL" : v === "" ? "''" : v.slice(0, 14)));
    return vals.join(", ") + (Object.keys(args).length > 3 ? ", …" : "");
  }

  const debug = w.debug;
  const start = () => {
    if (isTrigger) void debug.start(prompt.tab, prompt.initial, {}, preambleSql, triggerSql);
    else void debug.start(prompt.tab, prompt.initial, argumentsOf(), preambleSql);
  };
  const runDirectFn = () => {
    void debug.runFunction(prompt.tab, argumentsOf(), preambleSql);
  };
  const saveOnly = () => debug.saveConfigOnly(prompt.tab, argumentsOf(), isTrigger ? triggerSql : preambleSql);

  const focusFirst: Action<HTMLElement, boolean> = (element, enabled) => {
    if (enabled) element.focus();
  };

  const startOnEnter: Action<HTMLElement> = (element) => {
    const onKeydown = (event: KeyboardEvent) => {
      if (event.key !== "Enter" || debug.busy) return;
      const target = event.target;
      // Allow newlines in textarea and Enter in paste/preset inputs.
      if (target instanceof HTMLTextAreaElement) return;
      if (target instanceof HTMLInputElement && target.dataset.subinput === "true") return;
      event.preventDefault();
      start();
    };
    element.addEventListener("keydown", onKeydown);
    return {
      destroy() {
        element.removeEventListener("keydown", onKeydown);
      },
    };
  };
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === "Escape") debug.cancelPrompt();
  }}
/>

<div class="backdrop">
  <div
    class="dialog"
    role="dialog"
    aria-modal="true"
    aria-labelledby="params-title"
    use:startOnEnter
  >
    <div class="dialog-head">
      <h2 id="params-title">{isTrigger ? t("params.titleTrigger") : isFunction ? t("params.titleFunction") : t("params.title")}</h2>
      {#if fields.length > 0}
        <div class="head-actions">
          <button class="mini" type="button" onclick={() => { pasteOpen = !pasteOpen; pasteError = ""; }}>
            {t("params.pasteCall")}
          </button>
          <button class="mini" type="button" onclick={() => (savingPreset = !savingPreset)}>
            {t("params.savePreset")}
          </button>
        </div>
      {/if}
    </div>
    <p class="intro">
      {t(isTrigger ? "params.introTrigger" : isFunction ? "params.introFunction" : "params.intro", { routine: `${prompt.tab.database}.${prompt.tab.name}` })}
    </p>

    {#if pasteOpen}
      <div class="sub-box">
        <div class="sub-row">
          <input
            class="control flex1"
            type="text"
            data-subinput="true"
            placeholder={t("params.pastePlaceholder")}
            bind:value={pasteText}
            onkeydown={(e) => { if (e.key === "Enter") { e.preventDefault(); applyPastedCall(); } }}
          />
          <button class="control primary" type="button" onclick={applyPastedCall}>{t("params.pasteApply")}</button>
        </div>
        {#if pasteError}<p class="sub-err">{pasteError}</p>{/if}
      </div>
    {/if}

    {#if savingPreset}
      <div class="sub-box">
        <div class="sub-row">
          <input
            class="control flex1"
            type="text"
            data-subinput="true"
            placeholder={t("params.presetName")}
            bind:value={presetName}
            onkeydown={(e) => { if (e.key === "Enter") { e.preventDefault(); saveCurrentPreset(); } }}
          />
          <button class="control primary" type="button" onclick={saveCurrentPreset}>{t("action.save")}</button>
        </div>
      </div>
    {/if}

    {#if (savedStore?.presets.length ?? 0) > 0 || (savedStore?.history.length ?? 0) > 0}
      <div class="chips-bar">
        {#if (savedStore?.presets.length ?? 0) > 0}
          <span class="chips-label">{t("params.presets")}:</span>
          {#each savedStore!.presets as preset (preset.id)}
            <span class="chip preset">
              <button type="button" class="chip-btn" onclick={() => applyArgs(preset.args)}>{preset.name}</button>
              <button
                type="button"
                class="chip-del"
                aria-label={t("action.delete")}
                onclick={() => w.deleteParamPreset(prompt.tab.key, preset.id)}
              >&times;</button>
            </span>
          {/each}
        {/if}
        {#if (savedStore?.history.length ?? 0) > 0}
          <span class="chips-label">{t("params.history")}:</span>
          {#each savedStore!.history as item, idx (item.at + "-" + idx)}
            <button type="button" class="chip history" onclick={() => applyArgs(item.args)} title={JSON.stringify(item.args)}>
              {formatHistoryPreview(item.args)}
            </button>
          {/each}
        {/if}
      </div>
    {/if}

    {#if isTrigger}
      <div class="preamble-section">
        <label class="link-toggle" for="trigger-sql-input">{t("params.triggerSql")}</label>
        <textarea
          id="trigger-sql-input"
          class="preamble-input"
          rows="4"
          spellcheck="false"
          use:focusFirst={true}
          placeholder={t("params.triggerSqlPlaceholder")}
          bind:value={triggerSql}
        ></textarea>
      </div>
    {:else}
      <div class="fields-scroll">
        {#each fields as field, index (field.parameter.name)}
          <div class="row">
            <label class="name" for="argument-{index}">
              {field.parameter.name}<span class="type">{field.parameter.type}</span>
            </label>
            <input
              id="argument-{index}"
              class="control value"
              class:null={field.isNull}
              type="text"
              spellcheck="false"
              use:focusFirst={index === 0}
              bind:value={field.text}
              oninput={() => (field.isNull = false)}
            />
            <label class="null">
              <input type="checkbox" bind:checked={field.isNull} />
              {t("params.null")}
            </label>
          </div>
        {:else}
          <p class="muted">{t("params.noInput")}</p>
        {/each}

        {#each outputs as parameter (parameter.name)}
          <div class="row">
            <span class="name">{parameter.name}<span class="type">{parameter.type}</span></span>
            <span class="muted output">{t("params.output")}</span>
          </div>
        {/each}
      </div>
    {/if}

    <div class="preamble-section">
      <button type="button" class="link-toggle" onclick={() => (preambleOpen = !preambleOpen)}>
        {preambleOpen ? "▾" : "▸"} {t("params.preamble")}
      </button>
      {#if preambleOpen}
        <textarea
          class="preamble-input"
          rows="3"
          spellcheck="false"
          placeholder={t("params.preamblePlaceholder")}
          bind:value={preambleSql}
        ></textarea>
      {/if}
    </div>

    {#if !isFunction && !isTrigger}
      <div class="opts-inline">
        <label class="opt-check" title={t("debug.options.rollbackHint")}>
          <input
            type="checkbox"
            checked={w.options.rollbackOnFinish === true}
            onchange={(e) => w.updateOptions({ rollbackOnFinish: e.currentTarget.checked })}
          />
          {t("debug.options.rollback")}
        </label>
        <label class="opt-scope">
          <span class="muted">{t("debug.options.scope")}:</span>
          <select
            class="control mini-select"
            value={w.options.instrumentScope ?? "lazy"}
            onchange={(e) => w.updateOptions({ instrumentScope: e.currentTarget.value as InstrumentScope })}
          >
            <option value="lazy">{t("debug.options.scope.lazy")}</option>
            <option value="all">{t("debug.options.scope.all")}</option>
            <option value="breakpoints">{t("debug.options.scope.breakpoints")}</option>
            <option value="entry">{t("debug.options.scope.entry")}</option>
          </select>
        </label>
      </div>
    {:else}
      <div class="opts-inline">
        <label class="opt-check" title={t("debug.options.rollbackHint")}>
          <input
            type="checkbox"
            checked={w.options.rollbackOnFinish === true}
            onchange={(e) => w.updateOptions({ rollbackOnFinish: e.currentTarget.checked })}
          />
          {t("debug.options.rollback")}
        </label>
      </div>
    {/if}

    {#if debug.failure}
      <p class="failure" role="alert">{debug.failure}</p>
    {/if}

    <div class="buttons">
      <button class="control" type="button" disabled={debug.busy} onclick={saveOnly}>
        {t("params.saveOnly")}
      </button>
      <span class="spacer"></span>
      <button class="control" type="button" disabled={debug.busy} onclick={() => debug.cancelPrompt()}>
        {t("params.cancel")}
      </button>
      {#if isFunction}
        <button class="control" type="button" disabled={debug.busy} onclick={runDirectFn}>
          {t("params.runFunction")}
        </button>
      {/if}
      <button class="control primary" type="button" disabled={debug.busy} onclick={start}>
        {debug.busy ? t("status.debug.starting") : t("params.start")}
      </button>
    </div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 20;
    display: grid;
    place-items: center;
    background: color-mix(in srgb, var(--fg) 30%, transparent);
  }

  .dialog {
    width: min(580px, calc(100vw - 32px));
    max-height: calc(100vh - 32px);
    display: flex;
    flex-direction: column;
    overflow: hidden;
    padding: 14px 16px 12px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 14px 36px color-mix(in srgb, #000 32%, transparent);
  }

  .dialog-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
  }

  .head-actions {
    display: flex;
    gap: 6px;
  }

  .mini {
    height: 22px;
    padding: 0 8px;
    border: 1px solid var(--border);
    border-radius: var(--radius);
    background: var(--bg);
    font-size: 11.5px;
    color: var(--fg);
  }

  .mini:hover {
    background: var(--muted);
  }

  h2 {
    margin: 0;
    font-size: 14px;
    font-weight: 600;
  }

  .intro {
    margin: 4px 0 8px;
    color: var(--muted-fg);
    font-size: 12px;
  }

  .sub-box {
    margin-bottom: 8px;
    padding: 8px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--bg);
  }

  .sub-row {
    display: flex;
    gap: 6px;
  }

  .flex1 {
    flex: 1;
    min-width: 0;
    font-family: var(--mono);
  }

  .sub-err {
    margin-top: 4px;
    color: var(--destructive);
    font-size: 11.5px;
  }

  .chips-bar {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 5px;
    margin-bottom: 8px;
    padding: 6px 8px;
    border-radius: var(--radius);
    background: var(--muted);
    font-size: 11.5px;
  }

  .chips-label {
    color: var(--muted-fg);
    font-weight: 600;
  }

  .chip {
    display: inline-flex;
    align-items: center;
    border: 1px solid var(--border);
    border-radius: 999px;
    background: var(--card);
    font-family: var(--mono);
    font-size: 11px;
    overflow: hidden;
  }

  .chip.preset {
    border-color: color-mix(in srgb, var(--primary) 45%, var(--border));
  }

  .chip.history {
    padding: 1px 8px;
    color: var(--fg);
  }

  .chip.history:hover,
  .chip-btn:hover {
    background: color-mix(in srgb, var(--primary) 12%, var(--card));
  }

  .chip-btn {
    border: 0;
    padding: 1px 6px 1px 8px;
    background: transparent;
    color: var(--primary);
    font-family: var(--font);
    font-weight: 500;
  }

  .chip-del {
    border: 0;
    padding: 1px 6px 1px 2px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 13px;
    line-height: 1;
  }

  .chip-del:hover {
    color: var(--destructive);
  }

  .fields-scroll {
    flex: 1;
    min-height: 0;
    overflow-y: auto;
    padding-right: 2px;
  }

  .row {
    display: grid;
    grid-template-columns: minmax(110px, 34%) 1fr auto;
    align-items: center;
    gap: 8px;
    margin-bottom: 6px;
  }

  .name {
    display: flex;
    flex-direction: column;
    overflow: hidden;
    font-family: var(--mono);
    font-size: 12px;
    line-height: 1.3;
  }

  .type {
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .value {
    width: 100%;
    font-family: var(--mono);
  }

  .value.null {
    color: var(--muted-fg);
  }

  .null {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    color: var(--muted-fg);
    font-size: 12px;
    white-space: nowrap;
  }

  .null input,
  .opt-check input {
    margin: 0;
    accent-color: var(--primary);
  }

  .output {
    font-size: 12px;
  }

  .preamble-section {
    margin-top: 8px;
    padding-top: 6px;
    border-top: var(--line);
  }

  .link-toggle {
    border: 0;
    padding: 0;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11.5px;
    font-weight: 500;
  }

  .link-toggle:hover {
    color: var(--fg);
  }

  .preamble-input {
    display: block;
    width: 100%;
    margin-top: 6px;
    padding: 6px 8px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--bg);
    color: var(--fg);
    font-family: var(--mono);
    font-size: 12px;
    resize: vertical;
  }

  .opts-inline {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    margin-top: 8px;
    padding-top: 6px;
    border-top: var(--line);
    font-size: 11.5px;
  }

  .opt-check {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    color: var(--fg);
    cursor: pointer;
  }

  .opt-scope {
    display: inline-flex;
    align-items: center;
    gap: 5px;
  }

  .mini-select {
    height: 22px;
    font-size: 11.5px;
    max-width: 210px;
  }

  .failure {
    margin: 8px 0 0;
    color: var(--destructive);
    font-family: var(--mono);
    font-size: 12px;
    word-break: break-word;
  }

  .buttons {
    display: flex;
    gap: 8px;
    margin-top: 12px;
  }

  .primary:not(:disabled) {
    color: var(--primary-fg);
    background: var(--primary);
    border-color: var(--primary);
  }
</style>
