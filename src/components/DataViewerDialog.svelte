<script lang="ts">
  import { copyText } from "../lib/host";
  import { t } from "../lib/i18n.svelte";

  interface Props {
    title: string;
    type?: string;
    value: string | null;
    onclose: () => void;
  }

  let { title, type = "", value, onclose }: Props = $props();

  type ViewMode = "text" | "json" | "xml" | "hex" | "image";

  function detectImageSrc(raw: string | null): string | null {
    if (!raw) return null;
    const s = raw.trim();
    if (s.length < 16) return null;
    if (/^data:image\/(?:png|jpeg|jpg|gif|webp|svg\+xml);base64,/i.test(s)) return s;
    if (/^<svg[\s>]/i.test(s) && s.includes("</svg>")) {
      return `data:image/svg+xml;charset=utf-8,${encodeURIComponent(s)}`;
    }
    const compact = s.replace(/\s+/g, "");
    if (/^[A-Za-z0-9+/]+=*$/.test(compact) && compact.length >= 32) {
      if (compact.startsWith("iVBORw0KGgo")) return `data:image/png;base64,${compact}`;
      if (compact.startsWith("/9j/")) return `data:image/jpeg;base64,${compact}`;
      if (compact.startsWith("R0lGOD")) return `data:image/gif;base64,${compact}`;
      if (compact.startsWith("UklGR")) return `data:image/webp;base64,${compact}`;
    }
    const hex = compact.startsWith("0x") || compact.startsWith("0X") ? compact.slice(2) : compact;
    if (hex.length >= 32 && hex.length % 2 === 0 && /^[0-9a-fA-F]+$/.test(hex)) {
      const upper = hex.slice(0, 12).toUpperCase();
      let mime: string | null = null;
      if (upper.startsWith("89504E47")) mime = "image/png";
      else if (upper.startsWith("FFD8FF")) mime = "image/jpeg";
      else if (upper.startsWith("47494638")) mime = "image/gif";
      if (mime) {
        const bytes = new Uint8Array(hex.length / 2);
        for (let i = 0; i < bytes.length; i++) bytes[i] = parseInt(hex.slice(i * 2, i * 2 + 2), 16);
        let bin = "";
        for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
        return `data:${mime};base64,${btoa(bin)}`;
      }
    }
    return null;
  }

  const imageSrc = $derived(detectImageSrc(value));

  function detectInitialMode(raw: string | null): ViewMode {
    if (!raw) return "text";
    if (detectImageSrc(raw)) return "image";
    const s = raw.trim();
    if ((s.startsWith("{") && s.endsWith("}")) || (s.startsWith("[") && s.endsWith("]"))) {
      try {
        JSON.parse(s);
        return "json";
      } catch {
        // fallback to text
      }
    }
    if (s.startsWith("<") && s.endsWith(">") && s.length > 3) return "xml";
    return "text";
  }

  let modeOverride = $state<ViewMode | null>(null);
  const mode = $derived<ViewMode>(modeOverride ?? detectInitialMode(value));
  let findText = $state("");
  let copied = $state(false);

  function formatXml(xml: string): string {
    try {
      const cleaned = xml.replace(/>\s*</g, "><").trim();
      const tokens = cleaned.replace(/(>)(<)(\/*)/g, "$1\n$2$3").split("\n");
      let pad = 0;
      const lines: string[] = [];
      for (const token of tokens) {
        let indent = 0;
        if (/^<\/.+>/.test(token)) {
          pad = Math.max(0, pad - 1);
        } else if (/^<[^!?/][^>]*[^/]?>$/.test(token) && !/<[^>]+>.*<\/[^>]+>/.test(token)) {
          indent = 1;
        }
        lines.push("  ".repeat(pad) + token);
        pad += indent;
      }
      return lines.join("\n");
    } catch {
      return xml;
    }
  }

  function toHexDump(raw: string): string {
    const bytes = new TextEncoder().encode(raw);
    const maxBytes = Math.min(bytes.length, 16384);
    const lines: string[] = [];
    for (let offset = 0; offset < maxBytes; offset += 16) {
      const slice = bytes.subarray(offset, Math.min(offset + 16, maxBytes));
      const addr = offset.toString(16).padStart(8, "0");
      const hexParts: string[] = [];
      let ascii = "";
      for (let i = 0; i < 16; i++) {
        if (i < slice.length) {
          const b = slice[i];
          hexParts.push(b.toString(16).padStart(2, "0"));
          ascii += b >= 32 && b <= 126 ? String.fromCharCode(b) : ".";
        } else {
          hexParts.push("  ");
          ascii += " ";
        }
      }
      const hexLeft = hexParts.slice(0, 8).join(" ");
      const hexRight = hexParts.slice(8).join(" ");
      lines.push(`${addr}  ${hexLeft}  ${hexRight}  |${ascii}|`);
    }
    if (bytes.length > maxBytes) {
      lines.push(`... (${bytes.length - maxBytes} more bytes truncated)`);
    }
    return lines.join("\n");
  }

  const byteCount = $derived(value === null ? 0 : new TextEncoder().encode(value).length);

  const rendered = $derived.by(() => {
    if (value === null) return "NULL";
    if (mode === "json") {
      try {
        return JSON.stringify(JSON.parse(value), null, 2);
      } catch {
        return value;
      }
    }
    if (mode === "xml") return formatXml(value);
    if (mode === "hex") return toHexDump(value);
    return value;
  });

  const matchCount = $derived.by(() => {
    const q = findText.trim().toLowerCase();
    if (!q) return 0;
    const hay = rendered.toLowerCase();
    let count = 0;
    let idx = 0;
    while ((idx = hay.indexOf(q, idx)) >= 0) {
      count += 1;
      idx += q.length;
    }
    return count;
  });

  const filteredRendered = $derived.by(() => {
    const q = findText.trim().toLowerCase();
    if (!q) return rendered;
    const lines = rendered.split("\n");
    const matched = lines.filter((ln) => ln.toLowerCase().includes(q));
    return matched.length > 0 ? matched.join("\n") : rendered;
  });

  async function copyRendered(): Promise<void> {
    if (await copyText(rendered)) {
      copied = true;
      setTimeout(() => (copied = false), 1500);
    }
  }
</script>

<svelte:window
  onkeydown={(event) => {
    if (event.key === "Escape") onclose();
  }}
/>

<div class="modal-bg" role="presentation" onclick={onclose}>
  <!-- svelte-ignore a11y_click_events_have_key_events, a11y_no_noninteractive_element_interactions -->
  <div class="modal" role="dialog" aria-modal="true" tabindex="-1" onclick={(e) => e.stopPropagation()}>
    <header class="modal-head">
      <div class="head-left">
        <span class="modal-name">{title}</span>
        {#if type}<span class="muted">{type}</span>{/if}
        {#if value !== null}
          <span class="meta">{value.length} chars · {byteCount} B</span>
        {/if}
      </div>
      <div class="mode-tabs" role="tablist">
        <button type="button" role="tab" class="mode-btn" class:active={mode === "text"} aria-selected={mode === "text"} onclick={() => (modeOverride = "text")}>Text</button>
        <button type="button" role="tab" class="mode-btn" class:active={mode === "json"} aria-selected={mode === "json"} onclick={() => (modeOverride = "json")}>JSON</button>
        <button type="button" role="tab" class="mode-btn" class:active={mode === "xml"} aria-selected={mode === "xml"} onclick={() => (modeOverride = "xml")}>XML</button>
        <button type="button" role="tab" class="mode-btn" class:active={mode === "hex"} aria-selected={mode === "hex"} onclick={() => (modeOverride = "hex")}>Hex</button>
        {#if imageSrc}
          <button type="button" role="tab" class="mode-btn" class:active={mode === "image"} aria-selected={mode === "image"} onclick={() => (modeOverride = "image")}>{t("viewer.image")}</button>
        {/if}
      </div>
      <div class="head-right">
        <input
          class="find-input"
          type="search"
          placeholder={t("viewer.searchPlaceholder")}
          bind:value={findText}
        />
        {#if findText.trim()}
          <span class="meta">{matchCount}</span>
        {/if}
        <button class="control" type="button" onclick={() => void copyRendered()}>{copied ? t("action.copied") : t("action.copy")}</button>
        <button class="control icon" type="button" aria-label={t("action.dismiss")} onclick={onclose}>&times;</button>
      </div>
    </header>
    {#if mode === "image" && imageSrc}
      <div class="image-stage">
        <img src={imageSrc} alt={title} class="preview-img" />
      </div>
    {:else}
      <pre class="modal-pre" class:hex={mode === "hex"}>{filteredRendered}</pre>
    {/if}
  </div>
</div>

<style>
  .modal-bg {
    position: fixed;
    inset: 0;
    z-index: 42;
    display: grid;
    place-items: center;
    padding: 20px;
    background: color-mix(in srgb, var(--fg) 32%, transparent);
  }

  .modal {
    width: min(820px, calc(100vw - 40px));
    max-height: calc(100vh - 60px);
    display: flex;
    flex-direction: column;
    border: var(--line);
    border-radius: var(--radius);
    background: var(--card);
    box-shadow: 0 18px 46px color-mix(in srgb, #000 32%, transparent);
    overflow: hidden;
  }

  .modal-head {
    flex: none;
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: 8px;
    padding: 8px 12px;
    border-bottom: var(--line);
  }

  .head-left {
    display: flex;
    align-items: center;
    gap: 8px;
    min-width: 0;
    margin-right: auto;
  }

  .modal-name {
    font-family: var(--mono);
    font-size: 12.5px;
    font-weight: 600;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }

  .meta {
    font-family: var(--mono);
    font-size: 11px;
    color: var(--muted-fg);
    white-space: nowrap;
  }

  .mode-tabs {
    display: inline-flex;
    padding: 2px;
    border: var(--line);
    border-radius: 5px;
    background: var(--bg);
  }

  .mode-btn {
    height: 20px;
    padding: 0 8px;
    border: 0;
    border-radius: 3px;
    background: transparent;
    color: var(--muted-fg);
    font-size: 11px;
  }

  .mode-btn:hover {
    color: var(--fg);
  }

  .mode-btn.active {
    background: var(--primary);
    color: var(--primary-fg);
    font-weight: 600;
  }

  .head-right {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .find-input {
    width: 130px;
    height: 22px;
    padding: 0 6px;
    border: var(--line);
    border-radius: 4px;
    background: var(--bg);
    font-size: 11.5px;
  }

  .modal-pre {
    flex: 1;
    min-height: 180px;
    margin: 0;
    padding: 12px;
    overflow: auto;
    background: var(--bg);
    font-family: var(--mono);
    font-size: 12px;
    line-height: 1.5;
    white-space: pre-wrap;
    word-break: break-word;
  }

  .modal-pre.hex {
    white-space: pre;
    word-break: normal;
  }

  .image-stage {
    flex: 1;
    min-height: 220px;
    display: grid;
    place-items: center;
    padding: 16px;
    overflow: auto;
    background:
      repeating-conic-gradient(var(--muted) 0% 25%, var(--bg) 0% 50%) 50% / 16px 16px;
  }

  .preview-img {
    max-width: 100%;
    max-height: 60vh;
    object-fit: contain;
    border: var(--line);
    border-radius: 4px;
    box-shadow: 0 4px 16px color-mix(in srgb, #000 18%, transparent);
  }
</style>
