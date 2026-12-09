/**
 * A failed call to the plugin's sidecar. The sidecar prefixes every error message with
 * an upper-case kind (`CONNECTION_INACTIVE: ...`); transport failures keep the host's
 * own message and are reported with the kind `HOST`.
 */
export class SidecarError extends Error {
  readonly kind: string;
  readonly code: number | undefined;

  constructor(kind: string, detail: string, code?: number) {
    super(detail);
    this.name = "SidecarError";
    this.kind = kind;
    this.code = code;
  }
}

/** Normalizes any thrown value to a `SidecarError`. */
export function toSidecarError(error: unknown): SidecarError {
  if (error instanceof SidecarError) return error;
  const message = error instanceof Error ? error.message : String(error);
  const rawCode = (error as { code?: unknown } | null)?.code;
  const code = typeof rawCode === "number" ? rawCode : undefined;
  const separator = message.indexOf(": ");
  const kind = message.slice(0, separator);
  if (separator > 1 && kind === kind.toUpperCase() && /^[A-Z][A-Z0-9_]+$/.test(kind)) {
    return new SidecarError(kind, message.slice(separator + 2), code);
  }
  return new SidecarError(code === undefined ? "HOST" : "RPC", message, code);
}
