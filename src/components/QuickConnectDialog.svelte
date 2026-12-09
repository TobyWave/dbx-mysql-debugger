<script lang="ts">
  import type { Action } from "svelte/action";
  import { api, type QuickConnectRequest } from "../lib/api";
  import { toSidecarError } from "../lib/errors";
  import { t } from "../lib/i18n.svelte";
  import type { QuickSslMode } from "../lib/storage";
  import { workbench as w, type QuickConnectPrompt } from "../lib/workbench.svelte";

  let { prompt }: { prompt: QuickConnectPrompt } = $props();

  const seed = () => prompt;
  let name = $state(seed().name);
  let host = $state(seed().host);
  let port = $state(String(seed().port));
  let username = $state(seed().username);
  let password = $state("");
  let showPassword = $state(false);
  let database = $state(seed().database);
  let sslMode = $state<QuickSslMode>(seed().sslMode);
  let sslCa = $state(seed().sslCa ?? "");
  let sslCert = $state(seed().sslCert ?? "");
  let sslKey = $state(seed().sslKey ?? "");
  let sshHost = $state(seed().sshHost ?? "");
  let sshPort = $state(String(seed().sshPort ?? 22));
  let sshUser = $state(seed().sshUser ?? "");
  let sshKeyPath = $state(seed().sshKeyPath ?? "");
  let sshProxyJump = $state(seed().sshProxyJump ?? "");
  let engineSchema = $state(seed().engineSchema);
  let parkTimeoutSecs = $state(String(seed().parkTimeoutSecs));
  let bindNative = $state(!!seed().bindNativeId);
  let savePassword = $state(true);
  let advancedOpen = $state(!!(seed().sslCa || seed().sslCert || seed().sshHost));

  let testing = $state(false);
  let connecting = $state(false);
  let testFeedback = $state<{ ok: boolean; message: string } | null>(null);
  let formError = $state("");

  const busy = $derived(testing || connecting);
  const isExisting = $derived(prompt.mode !== "create" && !!prompt.profileId);
  const hasSavedPassword = $derived(isExisting && w.hasSavedSecret(prompt.profileId));

  const sslModes: QuickSslMode[] = ["disabled", "preferred", "required", "verify-ca", "verify-full"];

  function buildRequest(): QuickConnectRequest | null {
    const trimmedHost = host.trim();
    if (!trimmedHost) {
      formError = t("quickConn.hostRequired");
      return null;
    }
    const parsedPort = Number(port.trim());
    if (!Number.isInteger(parsedPort) || parsedPort < 1 || parsedPort > 65535) {
      formError = t("quickConn.portInvalid");
      return null;
    }
    formError = "";
    const parsedTimeout = Number(parkTimeoutSecs.trim());
    const useSavedPassword = hasSavedPassword && password.length === 0;
    return {
      id: prompt.profileId,
      name: name.trim() || `${trimmedHost}:${parsedPort} Debug`,
      host: trimmedHost,
      port: parsedPort,
      username: username.trim() || "root",
      password,
      database: database.trim() || undefined,
      sslMode,
      sslCa: sslCa.trim() || undefined,
      sslCert: sslCert.trim() || undefined,
      sslKey: sslKey.trim() || undefined,
      sshHost: sshHost.trim() || undefined,
      sshPort: Number.isFinite(Number(sshPort)) && Number(sshPort) > 0 ? Math.floor(Number(sshPort)) : 22,
      sshUser: sshUser.trim() || undefined,
      sshKeyPath: sshKeyPath.trim() || undefined,
      sshProxyJump: sshProxyJump.trim() || undefined,
      engineSchema: engineSchema.trim() || "dbx_mysql_debug",
      parkTimeoutSecs: Number.isFinite(parsedTimeout) && parsedTimeout >= 30 ? Math.floor(parsedTimeout) : 3600,
      savePassword,
      useSavedPassword,
    };
  }

  async function runTest(): Promise<void> {
    if (busy) return;
    const req = buildRequest();
    if (!req) return;
    testing = true;
    testFeedback = null;
    try {
      const res = await api.testQuickConnect(req);
      testFeedback = { ok: res.success, message: res.message };
    } catch (error) {
      testFeedback = { ok: false, message: toSidecarError(error).message };
    } finally {
      testing = false;
    }
  }

  async function submit(): Promise<void> {
    if (busy) return;
    const req = buildRequest();
    if (!req) return;
    connecting = true;
    testFeedback = null;
    formError = "";
    try {
      await w.submitQuickConnect(req, bindNative ? prompt.bindNativeId : undefined);
    } catch (error) {
      formError = toSidecarError(error).message;
    } finally {
      connecting = false;
    }
  }

  async function removeProfile(): Promise<void> {
    if (busy || !prompt.profileId) return;
    connecting = true;
    try {
      await w.deleteQuickConnection(prompt.profileId);
    } finally {
      connecting = false;
    }
  }

  const focusField: Action<HTMLElement, boolean> = (element, enabled) => {
    if (enabled) element.focus();
  };

  const submitOnEnter: Action<HTMLElement> = (element) => {
    const onKeydown = (event: KeyboardEvent) => {
      if (event.key !== "Enter" || busy) return;
      if (event.target instanceof HTMLButtonElement) return;
      event.preventDefault();
      void submit();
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
    if (event.key === "Escape" && !busy) w.closeQuickConnect();
  }}
/>

<div class="backdrop">
  <div
    class="dialog"
    role="dialog"
    aria-modal="true"
    aria-labelledby="quick-conn-title"
    use:submitOnEnter
  >
    <div class="dialog-head">
      <h2 id="quick-conn-title">
        {prompt.mode === "create" ? t("quickConn.titleNew") : t("quickConn.titleEdit")}
      </h2>
      <button
        class="close-btn"
        type="button"
        disabled={busy}
        aria-label={t("action.dismiss")}
        onclick={() => w.closeQuickConnect()}
      >&times;</button>
    </div>

    <p class="subtitle">
      {#if prompt.mode === "reconnect"}
        {t("quickConn.subtitleReconnect", { name: prompt.name })}
      {:else if prompt.bindNativeName}
        {t("quickConn.subtitleNative", { name: prompt.bindNativeName })}
      {:else}
        {t("quickConn.subtitleNew")}
      {/if}
    </p>

    <div class="fields">
      <label class="field">
        <span class="label">{t("quickConn.name")}</span>
        <input
          class="control"
          type="text"
          bind:value={name}
          disabled={busy}
        />
      </label>

      <div class="row-2">
        <label class="field host-col">
          <span class="label">{t("quickConn.host")}</span>
          <input
            class="control mono"
            type="text"
            bind:value={host}
            disabled={busy}
          />
        </label>
        <label class="field port-col">
          <span class="label">{t("quickConn.port")}</span>
          <input
            class="control mono"
            type="text"
            inputmode="numeric"
            bind:value={port}
            disabled={busy}
          />
        </label>
      </div>

      <div class="row-2">
        <label class="field">
          <span class="label">{t("quickConn.username")}</span>
          <input
            class="control mono"
            type="text"
            bind:value={username}
            disabled={busy}
          />
        </label>
        <label class="field">
          <span class="label">{t("quickConn.password")}</span>
          <div class="password-wrap">
            <input
              class="control mono password-input"
              type={showPassword ? "text" : "password"}
              bind:value={password}
              placeholder={hasSavedPassword ? t("quickConn.passwordSavedPlaceholder") : t("quickConn.passwordPlaceholder")}
              disabled={busy}
              use:focusField={true}
            />
            <button
              class="eye-btn"
              type="button"
              tabindex="-1"
              title={showPassword ? t("quickConn.hidePassword") : t("quickConn.showPassword")}
              onclick={() => (showPassword = !showPassword)}
            >{showPassword ? "🙈" : "👁"}</button>
          </div>
        </label>
      </div>

      <label class="field">
        <span class="label">{t("quickConn.database")}</span>
        <input
          class="control mono"
          type="text"
          bind:value={database}
          placeholder={t("quickConn.databasePlaceholder")}
          disabled={busy}
        />
      </label>

      <label class="check-row">
        <input type="checkbox" bind:checked={savePassword} disabled={busy} />
        <span>{t("quickConn.rememberPassword")}</span>
      </label>

      {#if prompt.bindNativeId && prompt.bindNativeName}
        <label class="check-row">
          <input type="checkbox" bind:checked={bindNative} disabled={busy} />
          <span>{t("quickConn.bindNative", { name: prompt.bindNativeName })}</span>
        </label>
      {/if}

      <div class="advanced-section">
        <button
          class="disclosure"
          type="button"
          aria-expanded={advancedOpen}
          onclick={() => (advancedOpen = !advancedOpen)}
        >
          <span class="caret" class:open={advancedOpen}>&#x25B8;</span>
          {t("quickConn.advanced")}
        </button>
        {#if advancedOpen}
          <div class="advanced-body">
            <label class="field">
              <span class="label">{t("quickConn.sslMode")}</span>
              <select class="control" bind:value={sslMode} disabled={busy}>
                {#each sslModes as mode (mode)}
                  <option value={mode}>{t(`quickConn.ssl.${mode}`)}</option>
                {/each}
              </select>
            </label>
            {#if sslMode !== "disabled"}
              <label class="field">
                <span class="label">{t("quickConn.sslCa")}</span>
                <input class="control mono" type="text" placeholder="/path/to/ca.pem" bind:value={sslCa} disabled={busy} />
              </label>
              <div class="row-2">
                <label class="field">
                  <span class="label">{t("quickConn.sslCert")}</span>
                  <input class="control mono" type="text" placeholder="/path/to/client-cert.pem" bind:value={sslCert} disabled={busy} />
                </label>
                <label class="field">
                  <span class="label">{t("quickConn.sslKey")}</span>
                  <input class="control mono" type="text" placeholder="/path/to/client-key.pem" bind:value={sslKey} disabled={busy} />
                </label>
              </div>
            {/if}
            <div class="row-2">
              <label class="field host-col">
                <span class="label">{t("quickConn.sshHost")}</span>
                <input class="control mono" type="text" placeholder="bastion.example.com" bind:value={sshHost} disabled={busy} />
              </label>
              <label class="field port-col">
                <span class="label">{t("quickConn.sshPort")}</span>
                <input class="control mono" type="text" inputmode="numeric" bind:value={sshPort} disabled={busy} />
              </label>
            </div>
            {#if sshHost.trim()}
              <div class="row-2">
                <label class="field">
                  <span class="label">{t("quickConn.sshUser")}</span>
                  <input class="control mono" type="text" placeholder="ubuntu" bind:value={sshUser} disabled={busy} />
                </label>
                <label class="field">
                  <span class="label">{t("quickConn.sshKeyPath")}</span>
                  <input class="control mono" type="text" placeholder="~/.ssh/id_ed25519" bind:value={sshKeyPath} disabled={busy} />
                </label>
              </div>
              <label class="field">
                <span class="label">{t("quickConn.sshProxyJump")}</span>
                <input class="control mono" type="text" placeholder="user@jump.example.com" bind:value={sshProxyJump} disabled={busy} />
              </label>
            {/if}
            <div class="row-2">
              <label class="field">
                <span class="label">{t("quickConn.engineSchema")}</span>
                <input class="control mono" type="text" bind:value={engineSchema} disabled={busy} />
              </label>
              <label class="field">
                <span class="label">{t("quickConn.parkTimeout")}</span>
                <input class="control mono" type="text" inputmode="numeric" bind:value={parkTimeoutSecs} disabled={busy} />
              </label>
            </div>
          </div>
        {/if}
      </div>
    </div>

    {#if testFeedback}
      <p class="feedback" class:ok={testFeedback.ok} class:err={!testFeedback.ok} role="status">
        {testFeedback.message}
      </p>
    {/if}

    {#if formError}
      <p class="feedback err" role="alert">{formError}</p>
    {/if}

    <div class="actions">
      <div class="actions-left">
        <button class="control" type="button" disabled={busy} onclick={() => void runTest()}>
          {testing ? t("quickConn.testing") : t("quickConn.test")}
        </button>
        {#if isExisting}
          <button class="control danger" type="button" disabled={busy} onclick={() => void removeProfile()}>
            {t("quickConn.delete")}
          </button>
        {/if}
      </div>
      <div class="actions-right">
        <button class="control" type="button" disabled={busy} onclick={() => w.closeQuickConnect()}>
          {t("action.cancel")}
        </button>
        <button class="control primary" type="button" disabled={busy} onclick={() => void submit()}>
          {connecting ? t("quickConn.connecting") : t("quickConn.connect")}
        </button>
      </div>
    </div>
  </div>
</div>

<style>
  .backdrop {
    position: fixed;
    inset: 0;
    z-index: 40;
    display: grid;
    place-items: center;
    padding: 20px;
    background: color-mix(in srgb, var(--fg) 24%, transparent);
  }

  .dialog {
    width: min(490px, 100%);
    max-height: 90vh;
    overflow: auto;
    padding: 18px 20px;
    background: var(--bg);
    border: var(--line);
    border-radius: calc(var(--radius) + 2px);
    box-shadow: 0 18px 44px color-mix(in srgb, var(--fg) 18%, transparent);
    display: flex;
    flex-direction: column;
    gap: 12px;
  }

  .dialog-head {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
  }

  h2 {
    margin: 0;
    font-size: 14px;
    font-weight: 600;
  }

  .close-btn {
    border: 0;
    background: transparent;
    color: var(--muted);
    font-size: 18px;
    line-height: 1;
    cursor: pointer;
    padding: 2px 6px;
    border-radius: var(--radius);
  }

  .close-btn:hover {
    color: var(--fg);
    background: var(--hover);
  }

  .subtitle {
    margin: 0;
    font-size: 12px;
    color: var(--muted);
    line-height: 1.45;
  }

  .fields {
    display: flex;
    flex-direction: column;
    gap: 10px;
  }

  .field {
    display: flex;
    flex-direction: column;
    gap: 4px;
    min-width: 0;
  }

  .label {
    font-size: 11px;
    color: var(--muted);
    font-weight: 500;
  }

  .row-2 {
    display: grid;
    grid-template-columns: 1fr 1fr;
    gap: 10px;
  }

  .row-2:has(.port-col) {
    grid-template-columns: 1fr 104px;
  }

  .control {
    width: 100%;
    box-sizing: border-box;
  }

  .actions .control {
    width: auto;
  }

  .password-wrap {
    position: relative;
    display: flex;
    align-items: center;
  }

  .password-input {
    padding-right: 30px;
  }

  .eye-btn {
    position: absolute;
    right: 4px;
    border: 0;
    background: transparent;
    color: var(--muted);
    cursor: pointer;
    font-size: 12px;
    padding: 2px 4px;
    line-height: 1;
  }

  .eye-btn:hover {
    color: var(--fg);
  }

  .check-row {
    display: flex;
    align-items: center;
    gap: 7px;
    font-size: 12px;
    color: var(--fg);
    cursor: pointer;
    padding: 6px 8px;
    border-radius: var(--radius);
    background: color-mix(in srgb, var(--primary) 8%, var(--bg));
    border: 1px solid color-mix(in srgb, var(--primary) 24%, transparent);
  }

  .advanced-section {
    border-top: var(--line);
    padding-top: 8px;
  }

  .disclosure {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    border: 0;
    background: transparent;
    color: var(--muted);
    font-size: 12px;
    padding: 2px 0;
    cursor: pointer;
  }

  .disclosure:hover {
    color: var(--fg);
  }

  .caret {
    display: inline-block;
    transition: transform 0.12s ease;
  }

  .caret.open {
    transform: rotate(90deg);
  }

  .advanced-body {
    margin-top: 8px;
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .feedback {
    margin: 0;
    padding: 7px 10px;
    border-radius: var(--radius);
    font-size: 12px;
    line-height: 1.45;
    word-break: break-word;
  }

  .feedback.ok {
    color: var(--ok, #16a34a);
    background: color-mix(in srgb, var(--ok, #16a34a) 10%, var(--bg));
    border: 1px solid color-mix(in srgb, var(--ok, #16a34a) 30%, transparent);
  }

  .feedback.err {
    color: var(--destructive);
    background: color-mix(in srgb, var(--destructive) 10%, var(--bg));
    border: 1px solid color-mix(in srgb, var(--destructive) 30%, transparent);
  }

  .actions {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    padding-top: 4px;
    border-top: var(--line);
  }

  .actions-left,
  .actions-right {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .primary {
    color: var(--primary-fg);
    background: var(--primary);
    border-color: var(--primary);
  }

  .danger {
    color: var(--destructive);
    border-color: color-mix(in srgb, var(--destructive) 40%, transparent);
  }
</style>
