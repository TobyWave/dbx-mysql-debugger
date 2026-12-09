import type { ParameterSpec } from "./api";
import type { Arguments } from "./debug.svelte";

export interface ParsedCall {
  database?: string;
  name?: string;
  /** Raw parsed argument tokens, in positional order. `isOutPlaceholder` is true for `@var` placeholders. */
  values: { text: string; isNull: boolean; isOutPlaceholder: boolean }[];
}

/**
 * Parses a pasted MySQL `CALL db.proc('abc', 123, NULL, @out)` or bare argument list
 * `('abc', 123, NULL)` into positional argument values so the parameter dialog can auto-fill them.
 */
export function parseCallStatement(input: string): ParsedCall | null {
  const text = input.trim();
  if (!text) return null;

  const openIndex = text.indexOf("(");
  const closeIndex = text.lastIndexOf(")");
  if (openIndex < 0 || closeIndex <= openIndex) return null;

  let database: string | undefined;
  let name: string | undefined;
  const prefix = text.slice(0, openIndex).trim();
  if (prefix) {
    const cleaned = prefix.replace(/^CALL\s+/i, "").trim();
    if (cleaned) {
      const dot = cleaned.indexOf(".");
      if (dot >= 0) {
        database = unquoteIdent(cleaned.slice(0, dot).trim());
        name = unquoteIdent(cleaned.slice(dot + 1).trim());
      } else {
        name = unquoteIdent(cleaned);
      }
    }
  }

  const inner = text.slice(openIndex + 1, closeIndex);
  const rawArgs = splitTopLevelArgs(inner);
  const values = rawArgs.map((raw) => parseArgLiteral(raw));
  return { database, name, values };
}

/** Maps parsed positional values onto a routine's parameter list (skipping OUT-only parameters cleanly). */
export function mapParsedCallToArguments(parsed: ParsedCall, parameters: ParameterSpec[]): Arguments {
  const result: Arguments = {};
  if (parsed.values.length === 0) return result;

  // If user pasted arguments for EVERY parameter (including OUT placeholders like @o_msg),
  // match 1-to-1 against all parameters; otherwise match against IN/INOUT parameters in order.
  const inputParams = parameters.filter((p) => p.direction !== "out");
  const allMatch = parsed.values.length === parameters.length && parameters.length > inputParams.length;
  const targets = allMatch ? parameters : inputParams;

  for (let i = 0; i < targets.length && i < parsed.values.length; i++) {
    const param = targets[i];
    if (param.direction === "out") continue;
    const val = parsed.values[i];
    if (val.isOutPlaceholder) continue;
    result[param.name] = val.isNull ? null : val.text;
  }
  return result;
}

/** Builds a copyable MySQL `CALL db.proc(...)` template for the given routine. */
export function formatCallTemplate(database: string, name: string, parameters: ParameterSpec[], saved?: Arguments): string {
  const args = parameters.map((p) => {
    if (p.direction === "out") return `@${p.name}`;
    const val = saved && p.name in saved ? saved[p.name] : undefined;
    if (val === undefined) return `/* ${p.name}: ${p.type} */ NULL`;
    if (val === null) return "NULL";
    if (/^(tinyint|smallint|mediumint|int|integer|bigint|decimal|numeric|float|double|real|bit)/i.test(p.type) && /^-?\d+(\.\d+)?$/.test(val.trim())) {
      return val.trim();
    }
    return `'${val.replace(/\\/g, "\\\\").replace(/'/g, "''")}'`;
  });
  return `CALL \`${database}\`.\`${name}\`(${args.join(", ")});`;
}

function unquoteIdent(text: string): string {
  if (text.length >= 2 && (text[0] === "`" || text[0] === "\"") && text[text.length - 1] === text[0]) {
    const q = text[0];
    return text.slice(1, -1).replaceAll(q + q, q);
  }
  return text;
}

function splitTopLevelArgs(inner: string): string[] {
  if (!inner.trim()) return [];
  const items: string[] = [];
  let start = 0;
  let depth = 0;
  let quote: string | null = null;

  for (let i = 0; i < inner.length; i++) {
    const ch = inner[i];
    if (quote) {
      if (ch === "\\" && i + 1 < inner.length) {
        i++;
        continue;
      }
      if (ch === quote) {
        if (inner[i + 1] === quote) {
          i++;
          continue;
        }
        quote = null;
      }
      continue;
    }
    if (ch === "'" || ch === "\"" || ch === "`") {
      quote = ch;
    } else if (ch === "(") {
      depth++;
    } else if (ch === ")" && depth > 0) {
      depth--;
    } else if (ch === "," && depth === 0) {
      items.push(inner.slice(start, i).trim());
      start = i + 1;
    }
  }
  items.push(inner.slice(start).trim());
  return items;
}

function parseArgLiteral(raw: string): { text: string; isNull: boolean; isOutPlaceholder: boolean } {
  // Strip inline block comments like /* param */ NULL
  const stripped = raw.replace(/\/\*[\s\S]*?\*\//g, "").trim();
  if (!stripped || stripped.toUpperCase() === "NULL") {
    return { text: "", isNull: true, isOutPlaceholder: false };
  }
  if (stripped.startsWith("@")) {
    return { text: stripped, isNull: true, isOutPlaceholder: true };
  }
  if (stripped.toUpperCase() === "TRUE") return { text: "1", isNull: false, isOutPlaceholder: false };
  if (stripped.toUpperCase() === "FALSE") return { text: "0", isNull: false, isOutPlaceholder: false };

  const first = stripped[0];
  if ((first === "'" || first === "\"") && stripped.length >= 2 && stripped[stripped.length - 1] === first) {
    let out = "";
    for (let i = 1; i < stripped.length - 1; i++) {
      const ch = stripped[i];
      if (ch === "\\" && i + 1 < stripped.length - 1) {
        const next = stripped[++i];
        out += next === "n" ? "\n" : next === "r" ? "\r" : next === "t" ? "\t" : next;
      } else if (ch === first && stripped[i + 1] === first) {
        out += first;
        i++;
      } else {
        out += ch;
      }
    }
    return { text: out, isNull: false, isOutPlaceholder: false };
  }
  return { text: stripped, isNull: false, isOutPlaceholder: false };
}
