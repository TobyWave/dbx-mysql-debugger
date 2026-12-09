<script lang="ts">
  import type { ObjectKind, RoutineType } from "../lib/api";
  import { formatCallTemplate } from "../lib/callParser";
  import { isRoutineType } from "../lib/debug.svelte";
  import { copyText } from "../lib/host";
  import { t } from "../lib/i18n.svelte";
  import { Workbench, workbench as w } from "../lib/workbench.svelte";

  interface Row {
    key: string;
    depth: number;
    kind: "database" | "group" | "object" | "empty";
    label: string;
    hint: string;
    database: string;
    objectKind: ObjectKind | null;
    open: boolean;
    pinned?: boolean;
  }

  interface Member {
    name: string;
    hint: string;
  }

  interface ContextMenuState {
    x: number;
    y: number;
    row: Row;
  }

  const KINDS: ObjectKind[] = ["PROCEDURE", "FUNCTION", "TRIGGER", "EVENT", "TABLE", "VIEW"];

  let recentOpen = $state(true);
  let ctxMenu = $state<ContextMenuState | null>(null);
  let createDialog = $state<{ database: string; kind: RoutineType; name: string } | null>(null);
  let confirmDrop = $state<{ database: string; kind: RoutineType; name: string } | null>(null);

  function openCreateWizard(database: string, kind: RoutineType): void {
    ctxMenu = null;
    const prefix = kind === "PROCEDURE" ? "sp_new" : kind === "FUNCTION" ? "fn_new" : kind === "TRIGGER" ? "trg_new" : "ev_new";
    createDialog = { database, kind, name: `${prefix}_${Date.now().toString().slice(-4)}` };
  }

  function submitCreateWizard(): void {
    if (!createDialog || !createDialog.name.trim()) return;
    w.newRoutineTemplate(createDialog.kind, createDialog.database, createDialog.name.trim());
    createDialog = null;
  }

  async function executeConfirmDrop(): Promise<void> {
    if (!confirmDrop) return;
    const target = confirmDrop;
    confirmDrop = null;
    await w.dropRoutineObject(target.kind, target.database, target.name);
  }

  const sortedDatabases = $derived.by(() => {
    const dbs = w.objects?.databases ?? [];
    if (w.pinnedDatabases.length === 0) return dbs;
    const pinnedSet = new Set(w.pinnedDatabases);
    return [
      ...dbs.filter((db) => pinnedSet.has(db)),
      ...dbs.filter((db) => !pinnedSet.has(db)),
    ];
  });

  const rows = $derived.by((): Row[] => {
    const result: Row[] = [];
    const objects = w.objects;
    if (!objects) return result;

    const needle = w.filter.trim().toLowerCase();
    for (const database of sortedDatabases) {
      const databaseMatches = database.toLowerCase().includes(needle);
      const routines = objects.routines[database] ?? [];
      const triggers = objects.triggers[database] ?? [];
      const events = objects.events?.[database] ?? [];
      const tables = objects.tables?.[database] ?? [];
      const members = new Map<ObjectKind, Member[]>([
        ["PROCEDURE", routines.filter((r) => r.type === "PROCEDURE").map((r) => ({ name: r.name, hint: r.returnType ?? "" }))],
        ["FUNCTION", routines.filter((r) => r.type === "FUNCTION").map((r) => ({ name: r.name, hint: r.returnType ?? "" }))],
        ["TRIGGER", triggers.map((trigger) => ({ name: trigger.name, hint: `${trigger.table} · ${trigger.timing} · ${trigger.event}` }))],
        ["EVENT", events.map((ev) => ({ name: ev.name, hint: [ev.schedule, ev.status].filter(Boolean).join(" · ") }))],
        ["TABLE", tables.filter((table) => table.type !== "VIEW").map((table) => ({ name: table.name, hint: "" }))],
        ["VIEW", tables.filter((table) => table.type === "VIEW").map((table) => ({ name: table.name, hint: "" }))],
      ]);
      const groups: [ObjectKind, Member[]][] = [];
      for (const kind of KINDS) {
        const shown = (members.get(kind) ?? []).filter((member) => databaseMatches || member.name.toLowerCase().includes(needle));
        if (shown.length > 0) groups.push([kind, shown]);
      }
      if (needle && groups.length === 0) continue;

      const open = needle.length > 0 || w.expanded.includes(database);
      const count = groups.reduce((total, [, shown]) => total + shown.length, 0);
      const pinned = w.pinnedDatabases.includes(database);
      result.push({ key: `db\u0000${database}`, depth: 0, kind: "database", label: database, hint: String(count), database, objectKind: null, open, pinned });
      if (!open) continue;

      if (groups.length === 0) {
        result.push({ key: `empty\u0000${database}`, depth: 1, kind: "empty", label: t("tree.emptySchema"), hint: "", database, objectKind: null, open: false });
        continue;
      }
      for (const [kind, shown] of groups) {
        const groupOpen = needle.length > 0 || w.groupOpen(database, kind);
        result.push({
          key: `group\u0000${database}\u0000${kind}`, depth: 1, kind: "group", label: t(`tree.group.${kind}`), hint: String(shown.length),
          database, objectKind: kind, open: groupOpen,
        });
        if (!groupOpen) continue;
        for (const member of shown) {
          result.push({
            key: `object\u0000${database}\u0000${kind}\u0000${member.name}`, depth: 2, kind: "object", label: member.name, hint: member.hint,
            database, objectKind: kind, open: false,
          });
        }
      }
    }
    return result;
  });

  function choose(row: Row): void {
    if (row.kind === "database") w.toggle(row.database);
    else if (row.kind === "group" && row.objectKind) w.toggleGroup(row.database, row.objectKind);
    else if (row.kind === "object" && row.objectKind) void w.open(row.objectKind, row.database, row.label, row.hint);
  }

  function openContextMenu(event: MouseEvent, row: Row): void {
    if (row.kind !== "object" && row.kind !== "database") return;
    event.preventDefault();
    const x = Math.min(event.clientX, window.innerWidth - 205);
    const y = Math.min(event.clientY, window.innerHeight - 220);
    ctxMenu = { x: Math.max(4, x), y: Math.max(4, y), row };
  }

  async function launchDebug(kind: RoutineType, database: string, name: string, mode: "continue" | "into" | "quick" | "config" | "attach"): Promise<void> {
    ctxMenu = null;
    const tab = await w.open(kind, database, name, "");
    if (!tab?.unit || w.debug.live) return;
    if (mode === "quick") w.debug.quickStart(tab, "continue");
    else if (mode === "config") w.debug.openConfigPrompt(tab, "continue");
    else if (mode === "attach") void w.debug.startAttach(tab, "continue");
    else w.debug.requestStart(tab, mode);
  }

  async function copyCall(kind: RoutineType, database: string, name: string): Promise<void> {
    ctxMenu = null;
    const tab = await w.open(kind, database, name, "");
    const params = tab?.unit?.parameters ?? [];
    const saved = tab ? w.getRoutineParams(tab.key)?.last : undefined;
    const sql = formatCallTemplate(database, name, params, saved);
    await copyText(sql);
  }

  function hasLastParams(kind: ObjectKind | null, database: string, name: string): boolean {
    if (!kind || !isRoutineType(kind)) return false;
    return !!w.getRoutineParams(Workbench.keyOf(kind, database, name))?.last;
  }
</script>

<svelte:window
  onpointerdown={(event) => {
    if (!(event.target instanceof Element) || !event.target.closest(".ctx-menu")) ctxMenu = null;
  }}
  onkeydown={(event) => {
    if (event.key === "Escape") ctxMenu = null;
  }}
/>

<aside class="tree-pane" style:flex-basis="{w.layout.treeWidth}px">
  <div class="tree-head">
    <div class="tree-head-row">
      <span class="tree-title">{t("tree.title")}</span>
      <button
        type="button"
        class="tree-hide-btn"
        title={t("tree.hideHint")}
        aria-label={t("tree.hideHint")}
        onclick={() => w.updateLayout({ treeCollapsed: true })}
      >«</button>
    </div>
    <input
      class="control"
      type="search"
      placeholder={t("tree.filter")}
      aria-label={t("tree.filter")}
      bind:value={w.filter}
    />
  </div>

  {#if w.recent.length > 0 && !w.filter.trim()}
    <div class="recent-box">
      <button type="button" class="recent-head" onclick={() => (recentOpen = !recentOpen)}>
        <span>{recentOpen ? "▾" : "▸"} {t("tree.recent")}</span>
        <span class="muted">{w.recent.length}</span>
      </button>
      {#if recentOpen}
        <div class="recent-list">
          {#each w.recent as item (`${item.database}.${item.type}.${item.name}`)}
            {@const current = w.isOpen(item.type, item.database, item.name)}
            <div
              class="row object recent-row"
              class:current
              role="button"
              tabindex="0"
              title={`${item.database}.${item.name}`}
              onclick={() => void w.open(item.type, item.database, item.name, "")}
              onkeydown={(e) => { if (e.key === "Enter" || e.key === " ") { e.preventDefault(); void w.open(item.type, item.database, item.name, ""); } }}
              oncontextmenu={(e) => openContextMenu(e, {
                key: `recent\u0000${item.database}\u0000${item.name}`,
                depth: 2,
                kind: "object",
                label: item.name,
                hint: "",
                database: item.database,
                objectKind: item.type,
                open: false,
              })}
            >
              <span class="tag {item.type.toLowerCase()}">{Workbench.tagOf(item.type)}</span>
              <span class="label">{item.name}</span>
              <span class="hint">{item.database}</span>
            </div>
          {/each}
        </div>
      {/if}
    </div>
  {/if}

  <div class="tree" role="tree">
    {#each rows as row (row.key)}
      {@const current = row.kind === "object" && row.objectKind !== null && w.isOpen(row.objectKind, row.database, row.label)}
      <div
        class="row {row.kind}"
        class:current={current}
        class:expanded={row.open}
        role="treeitem"
        aria-level={row.depth + 1}
        aria-selected={current}
        aria-expanded={row.kind === "database" || row.kind === "group" ? row.open : undefined}
        tabindex={row.kind === "empty" ? -1 : 0}
        style:padding-left={`${10 + row.depth * 14}px`}
        onclick={() => choose(row)}
        oncontextmenu={(event) => openContextMenu(event, row)}
        onkeydown={(event) => {
          if (event.key !== "Enter" && event.key !== " ") return;
          event.preventDefault();
          choose(row);
        }}
      >
        <span class="chevron" aria-hidden="true"></span>
        {#if row.kind === "object"}
          <span class="tag {row.objectKind?.toLowerCase()}">{row.objectKind ? Workbench.tagOf(row.objectKind) : ""}</span>
        {:else if row.pinned}
          <span class="pin" title={t("tree.menu.unpinDb")}>★</span>
        {/if}
        <span class="label">{row.label}</span>
        {#if row.hint}<span class="hint">{row.hint}</span>{/if}
      </div>
    {:else}
      <p class="placeholder">{w.objects ? t("tree.empty") : ""}</p>
    {/each}
  </div>
</aside>

{#if ctxMenu}
  {@const row = ctxMenu.row}
  <div class="ctx-menu" role="menu" style:left="{ctxMenu.x}px" style:top="{ctxMenu.y}px">
    {#if row.kind === "object" && row.objectKind && isRoutineType(row.objectKind)}
      {@const rKind = row.objectKind}
      <button type="button" role="menuitem" disabled={w.debug.live} onclick={() => void launchDebug(rKind, row.database, row.label, "continue")}>
        <span>{t("tree.menu.debug")}</span>
        <span class="shortcut">Ctrl+F5</span>
      </button>
      <button type="button" role="menuitem" disabled={w.debug.live} onclick={() => void launchDebug(rKind, row.database, row.label, "into")}>
        <span>{t("tree.menu.stepInto")}</span>
        <span class="shortcut">F11</span>
      </button>
      {#if rKind !== "EVENT"}
        <button type="button" role="menuitem" disabled={w.debug.live} onclick={() => void launchDebug(rKind, row.database, row.label, "attach")}>
          <span>{t("debug.attach")}</span>
        </button>
      {/if}
      <button type="button" role="menuitem" disabled={w.debug.live} onclick={() => void launchDebug(rKind, row.database, row.label, "config")}>
        <span>{t("tree.menu.configParams")}</span>
      </button>
      {#if hasLastParams(rKind, row.database, row.label)}
        <button type="button" role="menuitem" disabled={w.debug.live} onclick={() => void launchDebug(rKind, row.database, row.label, "quick")}>
          <span>{t("tree.menu.quickRun")}</span>
        </button>
      {/if}
      <div class="ctx-sep"></div>
      <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void w.open(rKind, row.database, row.label, row.hint); }}>
        <span>{t("tree.menu.open")}</span>
      </button>
      <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void w.findReferences(rKind, row.database, row.label); }}>
        <span>{t("refs.find")}</span>
      </button>
      {#if rKind !== "TRIGGER" && rKind !== "EVENT"}
        <button type="button" role="menuitem" onclick={() => void copyCall(rKind, row.database, row.label)}>
          <span>{t("tree.menu.copyCall")}</span>
        </button>
      {/if}
      <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void w.open(rKind, row.database, row.label, row.hint, true); }}>
        <span>{t("tree.menu.refresh")}</span>
      </button>
      <div class="ctx-sep"></div>
      <button
        type="button"
        role="menuitem"
        class="ctx-danger"
        disabled={w.debug.live}
        onclick={() => { ctxMenu = null; confirmDrop = { database: row.database, kind: rKind, name: row.label }; }}
      >
        <span>{t("tree.menu.dropObject")}</span>
      </button>
    {:else if row.kind === "object" && row.objectKind}
      {@const oKind = row.objectKind}
      <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void w.open(oKind, row.database, row.label, row.hint); }}>
        <span>{t("tree.menu.open")}</span>
      </button>
      {#if oKind === "TABLE" || oKind === "VIEW"}
        <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void w.previewTable(row.database, row.label); }}>
          <span>{w.debug.paused ? t("preview.menuUncommitted") : t("preview.menu")}</span>
        </button>
        <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void w.findReferences(oKind, row.database, row.label); }}>
          <span>{t("refs.find")}</span>
        </button>
      {/if}
      <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void copyText(`${row.database}.${row.label}`); }}>
        <span>{t("tree.menu.copyName")}</span>
      </button>
    {:else if row.kind === "database"}
      <button type="button" role="menuitem" onclick={() => openCreateWizard(row.database, "PROCEDURE")}>
        <span>{t("tree.menu.newProcedure")}</span>
      </button>
      <button type="button" role="menuitem" onclick={() => openCreateWizard(row.database, "FUNCTION")}>
        <span>{t("tree.menu.newFunction")}</span>
      </button>
      <button type="button" role="menuitem" onclick={() => openCreateWizard(row.database, "TRIGGER")}>
        <span>{t("tree.menu.newTrigger")}</span>
      </button>
      <button type="button" role="menuitem" onclick={() => openCreateWizard(row.database, "EVENT")}>
        <span>{t("tree.menu.newEvent")}</span>
      </button>
      <div class="ctx-sep"></div>
      <button type="button" role="menuitem" onclick={() => { w.togglePinDatabase(row.database); ctxMenu = null; }}>
        <span>{row.pinned ? t("tree.menu.unpinDb") : t("tree.menu.pinDb")}</span>
      </button>
      <button type="button" role="menuitem" onclick={() => { ctxMenu = null; void w.refresh(); }}>
        <span>{t("tree.menu.refresh")}</span>
      </button>
    {/if}
  </div>
{/if}

{#if createDialog}
  <div class="wiz-bg" role="presentation" onclick={() => (createDialog = null)}>
    <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
    <div class="wiz-box" role="dialog" aria-modal="true" tabindex="-1" onclick={(e) => e.stopPropagation()}>
      <h3>{t("tree.wizard.createTitle", { kind: createDialog.kind, database: createDialog.database })}</h3>
      <input
        class="control"
        type="text"
        bind:value={createDialog.name}
        onkeydown={(e) => {
          if (e.key === "Enter") { e.preventDefault(); submitCreateWizard(); }
          else if (e.key === "Escape") createDialog = null;
        }}
      />
      <div class="wiz-actions">
        <button class="control" type="button" onclick={() => (createDialog = null)}>{t("action.cancel")}</button>
        <button class="control primary" type="button" disabled={!createDialog.name.trim()} onclick={submitCreateWizard}>{t("tree.wizard.createBtn")}</button>
      </div>
    </div>
  </div>
{/if}

{#if confirmDrop}
  <div class="wiz-bg" role="presentation" onclick={() => (confirmDrop = null)}>
    <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
    <div class="wiz-box" role="dialog" aria-modal="true" tabindex="-1" onclick={(e) => e.stopPropagation()}>
      <h3>{t("tree.wizard.dropTitle")}</h3>
      <p class="wiz-desc">{t("tree.wizard.dropConfirm", { kind: confirmDrop.kind, target: `${confirmDrop.database}.${confirmDrop.name}` })}</p>
      <div class="wiz-actions">
        <button class="control" type="button" onclick={() => (confirmDrop = null)}>{t("action.cancel")}</button>
        <button class="control danger-btn" type="button" onclick={() => void executeConfirmDrop()}>{t("tree.menu.dropObject")}</button>
      </div>
    </div>
  </div>
{/if}

<style>
  .tree-pane {
    flex: 0 0 auto;
    display: flex;
    flex-direction: column;
    min-width: 160px;
    max-width: 520px;
    background: var(--card);
  }

  .tree-head {
    flex: none;
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 8px 10px;
    border-bottom: var(--line);
  }

  .tree-head-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 6px;
  }

  .tree-title {
    font-size: 10.5px;
    font-weight: 600;
    letter-spacing: 0.06em;
    text-transform: uppercase;
    color: var(--muted-fg);
  }

  .tree-hide-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 20px;
    height: 20px;
    padding: 0;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 13px;
    line-height: 1;
  }

  .tree-hide-btn:hover {
    background: var(--muted);
    color: var(--fg);
  }

  input.control {
    width: 100%;
  }

  .recent-box {
    flex: none;
    border-bottom: var(--line);
    background: color-mix(in srgb, var(--muted) 35%, var(--card));
  }

  .recent-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    width: 100%;
    padding: 5px 10px;
    border: 0;
    background: transparent;
    color: var(--muted-fg);
    font-size: 10.5px;
    font-weight: 600;
    letter-spacing: 0.05em;
    text-transform: uppercase;
  }

  .recent-head:hover {
    color: var(--fg);
  }

  .recent-list {
    max-height: 128px;
    overflow-y: auto;
    padding-bottom: 4px;
  }

  .recent-row {
    padding-left: 12px;
  }

  .tree {
    flex: 1;
    min-height: 0;
    overflow: auto;
    padding: 4px 0 8px;
  }

  .row {
    display: flex;
    align-items: center;
    gap: 6px;
    height: 24px;
    padding-right: 10px;
    cursor: default;
    user-select: none;
    white-space: nowrap;
  }

  .row.database,
  .row.group,
  .row.object {
    cursor: pointer;
  }

  .row.database:hover,
  .row.group:hover,
  .row.object:hover {
    background: var(--muted);
  }

  .row.current {
    background: color-mix(in srgb, var(--primary) 12%, transparent);
    color: var(--primary);
    font-weight: 600;
  }

  .row.group {
    color: var(--muted-fg);
    font-size: 11.5px;
  }

  .row.empty {
    color: var(--muted-fg);
    font-style: italic;
  }

  .pin {
    flex: none;
    color: var(--warning);
    font-size: 10.5px;
    line-height: 1;
  }

  .chevron {
    flex: none;
    width: 10px;
    height: 10px;
  }

  .row.database .chevron,
  .row.group .chevron {
    background: currentColor;
    clip-path: polygon(35% 10%, 65% 10%, 100% 50%, 65% 90%, 35% 90%, 0 50%);
    opacity: 0.55;
    transition: transform 90ms ease-out;
  }

  .row.database.expanded .chevron,
  .row.group.expanded .chevron {
    transform: rotate(90deg);
  }

  .label {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
  }

  .row.object .label {
    font-family: var(--mono);
    font-size: 12px;
  }

  .hint {
    flex: none;
    margin-left: auto;
    max-width: 45%;
    overflow: hidden;
    text-overflow: ellipsis;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .placeholder {
    padding: 10px 12px;
    color: var(--muted-fg);
  }

  .ctx-menu {
    position: fixed;
    z-index: 30;
    min-width: 190px;
    padding: 4px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 10px 28px color-mix(in srgb, #000 22%, transparent);
    display: flex;
    flex-direction: column;
  }

  .ctx-menu button {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 14px;
    width: 100%;
    padding: 5px 8px;
    border: 0;
    border-radius: 4px;
    background: transparent;
    color: var(--fg);
    font-size: 12px;
    text-align: left;
  }

  .ctx-menu button:hover:not(:disabled) {
    background: var(--muted);
  }

  .ctx-menu button:disabled {
    opacity: 0.45;
    cursor: not-allowed;
  }

  .ctx-menu .shortcut {
    color: var(--muted-fg);
    font-family: var(--mono);
    font-size: 11px;
  }

  .ctx-sep {
    height: 1px;
    margin: 4px 2px;
    background: var(--border);
  }

  .ctx-danger {
    color: var(--destructive) !important;
  }

  .wiz-bg {
    position: fixed;
    inset: 0;
    z-index: 42;
    display: grid;
    place-items: center;
    background: color-mix(in srgb, var(--fg) 28%, transparent);
  }

  .wiz-box {
    width: min(380px, calc(100vw - 32px));
    padding: 16px;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 14px 36px color-mix(in srgb, #000 30%, transparent);
    display: flex;
    flex-direction: column;
    gap: 12px;
  }

  .wiz-box h3 {
    margin: 0;
    font-size: 13px;
    font-weight: 600;
  }

  .wiz-desc {
    margin: 0;
    font-size: 12px;
    line-height: 1.5;
    color: var(--muted-fg);
  }

  .wiz-actions {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
  }

  .danger-btn {
    color: var(--destructive);
    border-color: color-mix(in srgb, var(--destructive) 45%, var(--border));
  }
</style>
