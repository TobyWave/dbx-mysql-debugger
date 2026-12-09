<script lang="ts">
  import { onDestroy, onMount } from "svelte";
  import {
    autocompletion,
    closeBrackets,
    closeBracketsKeymap,
    completionKeymap,
    type Completion,
    type CompletionContext,
    type CompletionResult,
  } from "@codemirror/autocomplete";
  import { defaultKeymap, history, historyKeymap, indentWithTab, toggleLineComment } from "@codemirror/commands";
  import { MySQL, sql } from "@codemirror/lang-sql";
  import {
    bracketMatching,
    foldAll as cmFoldAll,
    foldGutter,
    foldKeymap,
    HighlightStyle,
    indentOnInput,
    indentUnit,
    syntaxHighlighting,
    unfoldAll as cmUnfoldAll,
  } from "@codemirror/language";
  import { highlightSelectionMatches, openSearchPanel, search, searchKeymap } from "@codemirror/search";
  import { Compartment, EditorState, RangeSetBuilder, StateEffect, StateField } from "@codemirror/state";
  import {
    crosshairCursor,
    Decoration,
    type DecorationSet,
    drawSelection,
    dropCursor,
    EditorView,
    gutter,
    GutterMarker,
    highlightActiveLine,
    highlightActiveLineGutter,
    highlightSpecialChars,
    keymap,
    lineNumbers,
    rectangularSelection,
    WidgetType,
  } from "@codemirror/view";
  import { tags as t } from "@lezer/highlight";
  import { formatMySql } from "../lib/sql";

  export interface EditorBreakpointState {
    line: number;
    endLine: number;
    enabled: boolean;
    conditional: boolean;
    logpoint?: boolean;
    title: string;
  }

  export interface EditorTimingState {
    line: number;
    totalMs: number;
    lastMs: number;
    hits: number;
    title: string;
  }

  export interface EditorDiagnosticState {
    line: number;
    message: string;
  }

  export interface EditorMarkerState {
    line: number;
    kind: "current" | "error" | "frame-call";
  }

  export interface EditorPointerPos {
    line: number;
    column: number;
    clientX: number;
    clientY: number;
  }

  interface DebugOverlayState {
    marker: EditorMarkerState | null;
    breakpoints: EditorBreakpointState[];
    timings: EditorTimingState[];
    diagnostics: EditorDiagnosticState[];
    statementLines: Set<number> | null;
  }

  interface Props {
    value: string;
    readOnly?: boolean;
    ansiQuotes?: boolean;
    onchange?: (next: string) => void;
    schemaTables?: Record<string, string[]>;
    schemaRoutines?: string[];
    breakpoints?: EditorBreakpointState[];
    marker?: EditorMarkerState | null;
    timings?: EditorTimingState[];
    diagnostics?: EditorDiagnosticState[];
    statementLines?: number[] | null;
    onToggleBreakpoint?: (line: number) => void;
    onCursorChange?: (line: number, column: number) => void;
    onHoverPos?: (pos: EditorPointerPos | null) => void;
    onCtrlClick?: (line: number, column: number) => void;
    onContextMenu?: (pos: EditorPointerPos, event: MouseEvent) => void;
    onOpenGoto?: () => void;
    onGoToDefinition?: () => void;
    onRenameRequest?: () => void;
    onSave?: (andDebug: boolean) => void;
    onRun?: (initial: "continue" | "into") => void;
  }

  let {
    value,
    readOnly = false,
    ansiQuotes = false,
    onchange,
    schemaTables = {},
    schemaRoutines = [],
    breakpoints = [],
    marker = null,
    timings = [],
    diagnostics = [],
    statementLines = null,
    onToggleBreakpoint,
    onCursorChange,
    onHoverPos,
    onCtrlClick,
    onContextMenu,
    onOpenGoto,
    onGoToDefinition,
    onRenameRequest,
    onSave,
    onRun,
  }: Props = $props();

  let hostEl: HTMLDivElement | undefined = $state();
  let view: EditorView | null = null;
  let internalUpdate = false;

  const setDebugOverlayEffect = StateEffect.define<DebugOverlayState>();
  const sqlCompartment = new Compartment();
  const readOnlyCompartment = new Compartment();

  class ExecGutterMarker extends GutterMarker {
    readonly kind: "current" | "error" | "frame-call";
    constructor(kind: "current" | "error" | "frame-call") {
      super();
      this.kind = kind;
    }
    eq(other: ExecGutterMarker): boolean {
      return other.kind === this.kind;
    }
    toDOM(): HTMLElement {
      const span = document.createElement("span");
      span.className = `cm-exec-mark ${this.kind}`;
      if (this.kind === "current") {
        span.innerHTML = `<svg viewBox="0 0 10 10" width="9" height="9"><path d="M2 1.2 8.6 5 2 8.8z" fill="currentColor"/></svg>`;
      } else if (this.kind === "error") {
        span.innerHTML = `<svg viewBox="0 0 10 10" width="9" height="9"><path d="M2 2l6 6M8 2l-6 6" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/></svg>`;
      } else {
        span.innerHTML = `<svg viewBox="0 0 10 10" width="9" height="9"><path d="M2 1.2 8.6 5 2 8.8z" fill="none" stroke="currentColor" stroke-width="1.5"/></svg>`;
      }
      return span;
    }
  }

  class BpGutterMarker extends GutterMarker {
    readonly enabled: boolean;
    readonly conditional: boolean;
    readonly logpoint: boolean;
    readonly title: string;
    constructor(enabled: boolean, conditional: boolean, logpoint: boolean, title: string) {
      super();
      this.enabled = enabled;
      this.conditional = conditional;
      this.logpoint = logpoint;
      this.title = title;
    }
    eq(other: BpGutterMarker): boolean {
      return other.enabled === this.enabled && other.conditional === this.conditional && other.logpoint === this.logpoint && other.title === this.title;
    }
    toDOM(): HTMLElement {
      const dot = document.createElement("span");
      dot.className = "cm-bp-dot";
      if (!this.enabled) dot.classList.add("disabled");
      if (this.conditional) dot.classList.add("conditional");
      if (this.logpoint) dot.classList.add("logpoint");
      dot.title = this.title;
      return dot;
    }
  }

  class TimingWidget extends WidgetType {
    readonly item: EditorTimingState;
    constructor(item: EditorTimingState) {
      super();
      this.item = item;
    }
    eq(other: TimingWidget): boolean {
      return other.item.totalMs === this.item.totalMs && other.item.hits === this.item.hits && other.item.lastMs === this.item.lastMs;
    }
    toDOM(): HTMLElement {
      const span = document.createElement("span");
      span.className = "cm-timing-pill";
      if (this.item.totalMs >= 200) span.classList.add("slow");
      else if (this.item.totalMs >= 20) span.classList.add("warm");
      span.title = this.item.title;
      span.textContent = this.item.hits > 1 ? `${this.item.totalMs} ms · ×${this.item.hits}` : `${this.item.totalMs} ms`;
      return span;
    }
    ignoreEvent(): boolean {
      return true;
    }
  }

  class DiagnosticWidget extends WidgetType {
    readonly message: string;
    constructor(message: string) {
      super();
      this.message = message;
    }
    eq(other: DiagnosticWidget): boolean {
      return other.message === this.message;
    }
    toDOM(): HTMLElement {
      const span = document.createElement("span");
      span.className = "cm-diag-pill";
      span.title = this.message;
      span.textContent = `⚠ ${this.message}`;
      return span;
    }
    ignoreEvent(): boolean {
      return true;
    }
  }

  const emptyDebugState: DebugOverlayState = {
    marker: null,
    breakpoints: [],
    timings: [],
    diagnostics: [],
    statementLines: null,
  };

  const debugOverlayField = StateField.define<DebugOverlayState>({
    create: () => emptyDebugState,
    update(prev, tr) {
      for (const eff of tr.effects) {
        if (eff.is(setDebugOverlayEffect)) return eff.value;
      }
      return prev;
    },
  });

  const debugDecorationsField = StateField.define<DecorationSet>({
    create: () => Decoration.none,
    update(prev, tr) {
      let overlay: DebugOverlayState | null = null;
      for (const eff of tr.effects) {
        if (eff.is(setDebugOverlayEffect)) overlay = eff.value;
      }
      if (!overlay && !tr.docChanged) return prev;
      const state = overlay ?? tr.state.field(debugOverlayField);
      const doc = tr.state.doc;
      const totalLines = doc.lines;

      // Collect per-line CSS classes and end-of-line widgets in ascending position order.
      const lineClasses = new Map<number, Set<string>>();
      const addClass = (ln: number, cls: string) => {
        if (ln < 1 || ln > totalLines) return;
        let set = lineClasses.get(ln);
        if (!set) {
          set = new Set();
          lineClasses.set(ln, set);
        }
        set.add(cls);
      };

      for (const bp of state.breakpoints) {
        const start = Math.max(1, Math.min(totalLines, bp.line));
        const end = Math.max(start, Math.min(totalLines, bp.endLine));
        for (let ln = start; ln <= end; ln++) {
          addClass(ln, bp.enabled ? "cm-bp-line" : "cm-bp-disabled");
          if (ln === start) addClass(ln, "cm-bp-start");
          if (ln === end) addClass(ln, "cm-bp-end");
        }
      }

      if (state.marker && state.marker.line >= 1 && state.marker.line <= totalLines) {
        addClass(state.marker.line, `cm-dbg-${state.marker.kind}`);
      }

      const diagByLine = new Map<number, string>();
      for (const d of state.diagnostics) {
        if (d.line >= 1 && d.line <= totalLines && !diagByLine.has(d.line)) {
          diagByLine.set(d.line, d.message);
          addClass(d.line, "cm-diag-line");
        }
      }

      const timingByLine = new Map<number, EditorTimingState>();
      for (const item of state.timings) {
        if (item.line >= 1 && item.line <= totalLines) timingByLine.set(item.line, item);
      }

      const allLines = new Set<number>([...lineClasses.keys(), ...timingByLine.keys(), ...diagByLine.keys()]);
      const sortedLines = [...allLines].sort((a, b) => a - b);
      const builder = new RangeSetBuilder<Decoration>();

      for (const ln of sortedLines) {
        const lineInfo = doc.line(ln);
        const classes = lineClasses.get(ln);
        if (classes && classes.size > 0) {
          builder.add(lineInfo.from, lineInfo.from, Decoration.line({ class: [...classes].join(" ") }));
        }
        const tm = timingByLine.get(ln);
        if (tm) {
          builder.add(lineInfo.to, lineInfo.to, Decoration.widget({ widget: new TimingWidget(tm), side: 1 }));
        }
        const diag = diagByLine.get(ln);
        if (diag) {
          builder.add(lineInfo.to, lineInfo.to, Decoration.widget({ widget: new DiagnosticWidget(diag), side: 1 }));
        }
      }

      return builder.finish();
    },
    provide: (f) => EditorView.decorations.from(f),
  });

  const execMarkerGutter = gutter({
    class: "cm-exec-gutter",
    markers(v) {
      const builder = new RangeSetBuilder<GutterMarker>();
      const state = v.state.field(debugOverlayField);
      if (state.marker && state.marker.line >= 1 && state.marker.line <= v.state.doc.lines) {
        const pos = v.state.doc.line(state.marker.line).from;
        builder.add(pos, pos, new ExecGutterMarker(state.marker.kind));
      }
      return builder.finish();
    },
  });

  const bpGutter = gutter({
    class: "cm-bp-gutter",
    markers(v) {
      const builder = new RangeSetBuilder<GutterMarker>();
      const state = v.state.field(debugOverlayField);
      const sorted = [...state.breakpoints].sort((a, b) => a.line - b.line);
      const seen = new Set<number>();
      for (const bp of sorted) {
        if (bp.line < 1 || bp.line > v.state.doc.lines || seen.has(bp.line)) continue;
        seen.add(bp.line);
        const pos = v.state.doc.line(bp.line).from;
        builder.add(pos, pos, new BpGutterMarker(bp.enabled, bp.conditional, !!bp.logpoint, bp.title));
      }
      return builder.finish();
    },
    domEventHandlers: {
      mousedown(v, line) {
        const lineNo = v.state.doc.lineAt(line.from).number;
        onCursorChange?.(lineNo, -1);
        onToggleBreakpoint?.(lineNo);
        return true;
      },
    },
  });

  const dbxHighlight = HighlightStyle.define([
    { tag: [t.keyword, t.operatorKeyword, t.controlKeyword, t.definitionKeyword], color: "var(--sql-keyword)", fontWeight: "600" },
    { tag: [t.string, t.special(t.string)], color: "var(--sql-string)" },
    { tag: [t.number, t.integer, t.float], color: "var(--sql-number)" },
    { tag: [t.comment, t.lineComment, t.blockComment], color: "var(--sql-comment)" },
    { tag: [t.typeName, t.standard(t.typeName)], color: "var(--sql-type)" },
    { tag: [t.function(t.variableName), t.standard(t.function(t.variableName))], color: "var(--sql-function)" },
    { tag: [t.variableName, t.special(t.variableName)], color: "var(--sql-variable)" },
  ]);

  const dbxTheme = EditorView.theme({
    "&": {
      height: "100%",
      backgroundColor: "var(--bg)",
      color: "var(--fg)",
      fontFamily: "var(--editor-font, var(--mono))",
      fontSize: "var(--editor-font-size, 12.5px)",
    },
    ".cm-scroller": {
      fontFamily: "var(--editor-font, var(--mono))",
      lineHeight: "1.58",
      overflow: "auto",
    },
    ".cm-content": {
      padding: "6px 0",
      caretColor: "var(--fg)",
    },
    ".cm-cursor, .cm-dropCursor": {
      borderLeftColor: "var(--fg)",
    },
    ".cm-gutters": {
      backgroundColor: "var(--card)",
      color: "var(--muted-fg)",
      borderRight: "var(--line)",
      userSelect: "none",
    },
    ".cm-exec-gutter": {
      width: "14px",
      paddingLeft: "2px",
    },
    ".cm-exec-mark": {
      display: "inline-flex",
      alignItems: "center",
      justifyContent: "center",
      width: "12px",
      height: "12px",
      verticalAlign: "middle",
    },
    ".cm-exec-mark.current": {
      color: "var(--warning)",
    },
    ".cm-exec-mark.error": {
      color: "var(--destructive)",
    },
    ".cm-exec-mark.frame-call": {
      color: "var(--primary)",
    },
    ".cm-bp-gutter": {
      width: "14px",
      cursor: "pointer",
    },
    ".cm-bp-dot": {
      display: "inline-block",
      width: "9px",
      height: "9px",
      borderRadius: "50%",
      backgroundColor: "var(--destructive)",
      boxShadow: "0 0 0 1.5px var(--card)",
      marginLeft: "2px",
      verticalAlign: "middle",
    },
    ".cm-bp-dot.disabled": {
      backgroundColor: "transparent",
      border: "1.8px solid var(--destructive)",
      opacity: "0.65",
    },
    ".cm-bp-dot.conditional": {
      boxShadow: "0 0 0 2px var(--warning)",
    },
    ".cm-bp-dot.logpoint": {
      borderRadius: "2px",
      transform: "rotate(45deg)",
      backgroundColor: "var(--warning)",
    },
    ".cm-activeLine": {
      backgroundColor: "color-mix(in srgb, var(--primary) 6%, transparent)",
    },
    ".cm-activeLineGutter": {
      backgroundColor: "color-mix(in srgb, var(--primary) 10%, var(--card))",
      color: "var(--fg)",
    },
    ".cm-line.cm-bp-line": {
      backgroundColor: "color-mix(in srgb, var(--destructive) 7%, transparent)",
      boxShadow: "inset 3px 0 0 0 color-mix(in srgb, var(--destructive) 90%, transparent)",
    },
    ".cm-line.cm-bp-disabled": {
      boxShadow: "inset 3px 0 0 0 color-mix(in srgb, var(--muted-fg) 42%, transparent)",
    },
    ".cm-line.cm-dbg-frame-call": {
      backgroundColor: "color-mix(in srgb, var(--primary) 14%, transparent)",
    },
    ".cm-line.cm-dbg-current, .cm-line.cm-dbg-current.cm-bp-line": {
      backgroundColor: "color-mix(in srgb, var(--warning) 20%, transparent)",
    },
    ".cm-line.cm-dbg-error, .cm-line.cm-dbg-error.cm-bp-line": {
      backgroundColor: "color-mix(in srgb, var(--destructive) 14%, transparent)",
    },
    ".cm-line.cm-diag-line": {
      textDecoration: "underline wavy var(--destructive)",
      textUnderlineOffset: "3px",
    },
    ".cm-timing-pill": {
      display: "inline-block",
      marginLeft: "12px",
      padding: "0 6px",
      borderRadius: "999px",
      backgroundColor: "color-mix(in srgb, var(--success) 14%, transparent)",
      color: "var(--success)",
      fontSize: "10.5px",
      fontWeight: "500",
      verticalAlign: "middle",
      userSelect: "none",
    },
    ".cm-timing-pill.warm": {
      backgroundColor: "color-mix(in srgb, var(--warning) 16%, transparent)",
      color: "var(--warning)",
    },
    ".cm-timing-pill.slow": {
      backgroundColor: "color-mix(in srgb, var(--destructive) 16%, transparent)",
      color: "var(--destructive)",
      fontWeight: "600",
    },
    ".cm-diag-pill": {
      display: "inline-block",
      marginLeft: "12px",
      padding: "0 6px",
      borderRadius: "4px",
      backgroundColor: "color-mix(in srgb, var(--destructive) 12%, transparent)",
      color: "var(--destructive)",
      fontSize: "10.5px",
      fontFamily: "var(--font)",
      verticalAlign: "middle",
      userSelect: "none",
    },
    ".cm-selectionBackground, &.cm-focused .cm-selectionBackground, ::selection": {
      backgroundColor: "color-mix(in srgb, var(--primary) 26%, transparent) !important",
    },
    ".cm-selectionMatch": {
      backgroundColor: "color-mix(in srgb, var(--primary) 18%, transparent)",
      borderRadius: "2px",
    },
    ".cm-matchingBracket": {
      backgroundColor: "color-mix(in srgb, var(--primary) 24%, transparent)",
      outline: "1px solid color-mix(in srgb, var(--primary) 55%, transparent)",
    },
    ".cm-searchMatch": {
      backgroundColor: "color-mix(in srgb, var(--warning) 30%, transparent)",
      outline: "1px solid color-mix(in srgb, var(--warning) 55%, transparent)",
    },
    ".cm-searchMatch.cm-searchMatch-selected": {
      backgroundColor: "color-mix(in srgb, var(--warning) 62%, transparent)",
    },
    ".cm-panels": {
      backgroundColor: "var(--card)",
      color: "var(--fg)",
      borderBottom: "var(--line)",
    },
    ".cm-panels.cm-panels-top": {
      borderBottom: "var(--line)",
    },
    ".cm-search": {
      padding: "6px 10px",
      fontSize: "12px",
      display: "flex",
      flexWrap: "wrap",
      alignItems: "center",
      gap: "6px",
    },
    ".cm-textfield": {
      backgroundColor: "var(--bg)",
      color: "var(--fg)",
      border: "var(--line)",
      borderRadius: "4px",
      padding: "2px 6px",
      fontSize: "12px",
    },
    ".cm-button": {
      backgroundImage: "none",
      backgroundColor: "var(--bg)",
      color: "var(--fg)",
      border: "var(--line)",
      borderRadius: "4px",
      padding: "2px 8px",
      fontSize: "11.5px",
      cursor: "pointer",
    },
    ".cm-button:hover": {
      backgroundColor: "var(--muted)",
    },
    ".cm-tooltip": {
      backgroundColor: "var(--card)",
      color: "var(--fg)",
      border: "var(--line)",
      borderRadius: "var(--radius)",
      boxShadow: "0 10px 28px color-mix(in srgb, #000 22%, transparent)",
    },
    ".cm-tooltip-autocomplete ul li[aria-selected]": {
      backgroundColor: "var(--primary)",
      color: "var(--primary-fg)",
    },
  });

  const SQL_SNIPPETS: Completion[] = [
    { label: "begin", type: "keyword", detail: "snippet: BEGIN ... END", apply: "BEGIN\n  \nEND" },
    { label: "ifthen", type: "keyword", detail: "snippet: IF ... THEN ... END IF", apply: "IF  THEN\n  \nEND IF;" },
    { label: "whileloop", type: "keyword", detail: "snippet: WHILE ... DO ... END WHILE", apply: "WHILE  DO\n  \nEND WHILE;" },
    { label: "handler_exit", type: "keyword", detail: "snippet: DECLARE EXIT HANDLER", apply: "DECLARE EXIT HANDLER FOR SQLEXCEPTION\nBEGIN\n  ROLLBACK;\n  RESIGNAL;\nEND;" },
    { label: "cursor_loop", type: "keyword", detail: "snippet: DECLARE CURSOR + LOOP", apply: "DECLARE v_done TINYINT DEFAULT 0;\nDECLARE cur CURSOR FOR SELECT 1;\nDECLARE CONTINUE HANDLER FOR NOT FOUND SET v_done = 1;\nOPEN cur;\nread_loop: LOOP\n  FETCH cur INTO v_val;\n  IF v_done THEN LEAVE read_loop; END IF;\nEND LOOP;\nCLOSE cur;" },
  ];

  function extractTableAliases(text: string): Map<string, string> {
    const aliases = new Map<string, string>();
    const kwSkip = new Set(["WHERE", "SET", "ON", "USING", "JOIN", "LEFT", "RIGHT", "INNER", "OUTER", "CROSS", "GROUP", "ORDER", "LIMIT", "HAVING", "UNION", "INTO", "VALUES", "SELECT", "AND", "OR"]);
    const regex = /\b(?:FROM|JOIN|UPDATE)\s+(?:`?[a-zA-Z_][a-zA-Z0-9_$]*`?\.)?`?([a-zA-Z_][a-zA-Z0-9_$]*)`?(?:\s+(?:AS\s+)?`?([a-zA-Z_][a-zA-Z0-9_$]*)`?)?/gi;
    for (const m of text.matchAll(regex)) {
      const table = m[1];
      const alias = m[2];
      if (!table) continue;
      if (alias && !kwSkip.has(alias.toUpperCase())) {
        aliases.set(alias.toLowerCase(), table);
      }
      aliases.set(table.toLowerCase(), table);
    }
    return aliases;
  }

  function localVariableCompletions(context: CompletionContext): CompletionResult | null {
    const text = context.state.doc.toString();

    // Alias.column completion: e.g. `o.` -> columns of table aliased as `o`
    const dotted = context.matchBefore(/`?[a-zA-Z_][a-zA-Z0-9_$]*`?\.[a-zA-Z0-9_$]*/);
    if (dotted) {
      const dotIdx = dotted.text.indexOf(".");
      const prefix = dotted.text.slice(0, dotIdx).replace(/^`|`$/g, "").toLowerCase();
      const aliases = extractTableAliases(text);
      const resolvedTable = aliases.get(prefix);
      if (resolvedTable) {
        const matchedKey = Object.keys(schemaTables).find((k) => k.toLowerCase() === resolvedTable.toLowerCase());
        const cols = matchedKey ? schemaTables[matchedKey] : [];
        if (cols.length > 0) {
          return {
            from: dotted.from + dotIdx + 1,
            options: cols.map((c) => ({ label: c, type: "property", detail: matchedKey })),
            validFor: /^[a-zA-Z0-9_$]*$/,
          };
        }
      }
    }

    const word = context.matchBefore(/@?[a-zA-Z_][a-zA-Z0-9_$]*/);
    if (!word || (word.from === word.to && !context.explicit)) return null;

    const seen = new Set<string>();
    const options: Completion[] = [];

    for (const m of text.matchAll(/\bDECLARE\s+((?:`?[a-zA-Z_][a-zA-Z0-9_$]*`?\s*,\s*)*`?[a-zA-Z_][a-zA-Z0-9_$]*`?)\s+(?!(?:CONTINUE|EXIT|CURSOR|CONDITION|HANDLER)\b)/gi)) {
      const namesPart = m[1];
      if (!namesPart) continue;
      for (const rawName of namesPart.split(",")) {
        const name = rawName.trim().replace(/^`|`$/g, "");
        if (!name || /^(?:CONTINUE|EXIT|CURSOR|CONDITION|HANDLER)$/i.test(name) || seen.has(name.toLowerCase())) continue;
        seen.add(name.toLowerCase());
        options.push({ label: name, type: "variable", detail: "DECLARE" });
      }
    }
    for (const m of text.matchAll(/\b(?:IN|OUT|INOUT)\s+`?([a-zA-Z_][a-zA-Z0-9_$]*)`?/gi)) {
      const name = m[1];
      if (!name || seen.has(name.toLowerCase())) continue;
      seen.add(name.toLowerCase());
      options.push({ label: name, type: "variable", detail: "param" });
    }
    for (const m of text.matchAll(/@[a-zA-Z_][a-zA-Z0-9_$]*/g)) {
      const name = m[0];
      if (!name || seen.has(name.toLowerCase())) continue;
      seen.add(name.toLowerCase());
      options.push({ label: name, type: "variable", detail: "@user" });
    }
    for (const r of schemaRoutines) {
      if (seen.has(r.toLowerCase())) continue;
      seen.add(r.toLowerCase());
      options.push({ label: r, type: "function", detail: "routine" });
    }
    for (const snip of SQL_SNIPPETS) {
      options.push(snip);
    }

    if (options.length === 0) return null;
    return { from: word.from, options, validFor: /^@?[a-zA-Z_][a-zA-Z0-9_$]*$/ };
  }

  function makeSqlExtension() {
    const tables: Record<string, string[]> = {};
    for (const [k, cols] of Object.entries(schemaTables)) {
      tables[k] = cols;
    }
    return sql({
      dialect: MySQL,
      upperCaseKeywords: true,
      schema: tables,
    });
  }

  function makeReadOnlyExtension(isReadOnly: boolean) {
    return [EditorState.readOnly.of(isReadOnly), EditorView.editable.of(!isReadOnly)];
  }

  function coordsToPos(v: EditorView, clientX: number, clientY: number): EditorPointerPos | null {
    const offset = v.posAtCoords({ x: clientX, y: clientY });
    if (offset === null) return null;
    const lineInfo = v.state.doc.lineAt(offset);
    return {
      line: lineInfo.number,
      column: offset - lineInfo.from,
      clientX,
      clientY,
    };
  }

  export function openFindReplace(): void {
    if (view) openSearchPanel(view);
  }

  export function focus(): void {
    view?.focus();
  }

  export function scrollToLine(line: number): void {
    if (!view || line < 1 || line > view.state.doc.lines) return;
    const pos = view.state.doc.line(line).from;
    view.dispatch({
      effects: EditorView.scrollIntoView(pos, { y: "center" }),
    });
  }

  export function foldAll(): void {
    if (view) cmFoldAll(view);
  }

  export function unfoldAll(): void {
    if (view) cmUnfoldAll(view);
  }

  export function formatDocument(): void {
    if (!view || readOnly) return;
    const current = view.state.doc.toString();
    const formatted = formatMySql(current, ansiQuotes);
    if (formatted === current) return;
    view.dispatch({
      changes: { from: 0, to: current.length, insert: formatted },
    });
  }

  export function getSelection(): { text: string; startLine: number } | null {
    if (!view) return null;
    const sel = view.state.selection.main;
    if (sel.empty) return null;
    const text = view.state.doc.sliceString(sel.from, sel.to);
    if (!text.trim()) return null;
    const startLine = view.state.doc.lineAt(sel.from).number;
    return { text, startLine };
  }

  export function getCursorOffset(): number {
    return view ? view.state.selection.main.head : -1;
  }

  export function applyRenameRanges(ranges: { from: number; to: number }[], nextName: string): void {
    if (!view || readOnly || ranges.length === 0 || !nextName) return;
    const changes = ranges.map((r) => ({ from: r.from, to: r.to, insert: nextName }));
    view.dispatch({ changes });
    view.focus();
  }

  onMount(() => {
    if (!hostEl) return;

    const customKeys = keymap.of([
      {
        key: "Mod-s",
        preventDefault: true,
        run: () => {
          if (readOnly || !onSave) return false;
          onSave(false);
          return true;
        },
      },
      {
        key: "Mod-Shift-s",
        preventDefault: true,
        run: () => {
          if (readOnly || !onSave) return false;
          onSave(true);
          return true;
        },
      },
      {
        key: "Shift-Alt-f",
        preventDefault: true,
        run: () => {
          if (readOnly) return false;
          formatDocument();
          return true;
        },
      },
      {
        key: "Mod-g",
        preventDefault: true,
        run: () => {
          onOpenGoto?.();
          return true;
        },
      },
      {
        key: "Mod-h",
        preventDefault: true,
        run: openSearchPanel,
      },
      {
        key: "Mod-/",
        preventDefault: true,
        run: (v) => (readOnly ? false : toggleLineComment(v)),
      },
      {
        key: "F9",
        preventDefault: true,
        run: (v) => {
          if (!onToggleBreakpoint) return false;
          const lineNo = v.state.doc.lineAt(v.state.selection.main.head).number;
          onToggleBreakpoint(lineNo);
          return true;
        },
      },
      {
        key: "F12",
        preventDefault: true,
        run: () => {
          if (!onGoToDefinition) return false;
          onGoToDefinition();
          return true;
        },
      },
      {
        key: "F2",
        preventDefault: true,
        run: () => {
          if (readOnly || !onRenameRequest) return false;
          onRenameRequest();
          return true;
        },
      },
      {
        key: "Mod-F5",
        preventDefault: true,
        run: () => {
          if (!onRun) return false;
          onRun("continue");
          return true;
        },
      },
      {
        key: "F5",
        preventDefault: true,
        run: () => {
          if (!onRun) return false;
          onRun("continue");
          return true;
        },
      },
      {
        key: "F11",
        preventDefault: true,
        run: () => {
          if (!onRun) return false;
          onRun("into");
          return true;
        },
      },
    ]);

    const pointerHandlers = EditorView.domEventHandlers({
      mousemove(event, v) {
        if (!onHoverPos) return false;
        const target = event.target;
        if (target instanceof Element && !target.closest(".cm-content")) {
          onHoverPos(null);
          return false;
        }
        onHoverPos(coordsToPos(v, event.clientX, event.clientY));
        return false;
      },
      mouseleave() {
        onHoverPos?.(null);
        return false;
      },
      scroll() {
        onHoverPos?.(null);
        return false;
      },
      click(event, v) {
        const pos = coordsToPos(v, event.clientX, event.clientY);
        if (!pos) return false;
        onCursorChange?.(pos.line, pos.column);
        if ((event.ctrlKey || event.metaKey) && onCtrlClick) {
          onCtrlClick(pos.line, pos.column);
        }
        return false;
      },
      contextmenu(event, v) {
        if (!onContextMenu) return false;
        const pos = coordsToPos(v, event.clientX, event.clientY);
        if (!pos) return false;
        onCursorChange?.(pos.line, pos.column);
        onContextMenu(pos, event);
        return false;
      },
    });

    const extensions = [
      debugOverlayField,
      debugDecorationsField,
      execMarkerGutter,
      bpGutter,
      lineNumbers(),
      highlightActiveLineGutter(),
      highlightSpecialChars(),
      history(),
      foldGutter(),
      drawSelection(),
      dropCursor(),
      EditorState.allowMultipleSelections.of(true),
      indentUnit.of("  "),
      indentOnInput(),
      syntaxHighlighting(dbxHighlight, { fallback: true }),
      bracketMatching(),
      closeBrackets(),
      autocompletion(),
      MySQL.language.data.of({ autocomplete: localVariableCompletions }),
      rectangularSelection(),
      crosshairCursor(),
      highlightActiveLine(),
      highlightSelectionMatches(),
      search({ top: true }),
      sqlCompartment.of(makeSqlExtension()),
      readOnlyCompartment.of(makeReadOnlyExtension(readOnly)),
      customKeys,
      pointerHandlers,
      keymap.of([
        ...closeBracketsKeymap,
        ...defaultKeymap,
        ...searchKeymap,
        ...historyKeymap,
        ...foldKeymap,
        ...completionKeymap,
        indentWithTab,
      ]),
      dbxTheme,
      EditorView.updateListener.of((update) => {
        if (update.selectionSet) {
          const head = update.state.selection.main.head;
          const lineInfo = update.state.doc.lineAt(head);
          onCursorChange?.(lineInfo.number, head - lineInfo.from);
        }
        if (update.docChanged) {
          internalUpdate = true;
          onchange?.(update.state.doc.toString());
          internalUpdate = false;
        }
      }),
    ];

    view = new EditorView({
      state: EditorState.create({ doc: value, extensions }),
      parent: hostEl,
    });

    view.dispatch({
      effects: setDebugOverlayEffect.of({
        marker,
        breakpoints,
        timings,
        diagnostics,
        statementLines: statementLines ? new Set(statementLines) : null,
      }),
    });
  });

  $effect(() => {
    const next = value;
    if (!view || internalUpdate) return;
    const current = view.state.doc.toString();
    if (next !== current) {
      view.dispatch({
        changes: { from: 0, to: current.length, insert: next },
      });
    }
  });

  $effect(() => {
    if (!view) return;
    const isReadOnly = readOnly;
    view.dispatch({ effects: readOnlyCompartment.reconfigure(makeReadOnlyExtension(isReadOnly)) });
  });

  $effect(() => {
    if (!view) return;
    view.dispatch({
      effects: setDebugOverlayEffect.of({
        marker,
        breakpoints,
        timings,
        diagnostics,
        statementLines: statementLines ? new Set(statementLines) : null,
      }),
    });
  });

  $effect(() => {
    if (!view) return;
    void schemaTables;
    view.dispatch({ effects: sqlCompartment.reconfigure(makeSqlExtension()) });
  });

  onDestroy(() => {
    view?.destroy();
    view = null;
  });
</script>

<div class="cm-host" class:readonly={readOnly} bind:this={hostEl}></div>

<style>
  .cm-host {
    flex: 1;
    min-height: 0;
    min-width: 0;
    overflow: hidden;
    display: flex;
    flex-direction: column;
  }

  .cm-host :global(.cm-editor) {
    height: 100%;
    width: 100%;
  }

  .cm-host :global(.cm-editor.cm-focused) {
    outline: none;
  }
</style>
