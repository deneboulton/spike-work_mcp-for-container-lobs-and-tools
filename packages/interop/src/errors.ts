/**
 * Single error taxonomy for the platform. Every failure that crosses a module
 * or process boundary is a PlatformError with a stable machine-readable code,
 * so callers can branch on `code` rather than parsing messages.
 */
export const ErrorCodes = {
  /** The operation did not complete within its deadline. */
  Timeout: 'TIMEOUT',
  /** Input failed schema validation before reaching a handler. */
  ValidationFailed: 'VALIDATION_FAILED',
  /** No live handler is registered for the intent/topic/channel. */
  NoHandler: 'NO_HANDLER',
  /** More than one handler matched and no target was specified. */
  AmbiguousHandler: 'AMBIGUOUS_HANDLER',
  /** The transport is not connected and the operation cannot be queued. */
  Disconnected: 'DISCONNECTED',
  /** A registered handler threw; the original message is preserved. */
  HandlerError: 'HANDLER_ERROR',
  /** The operation was cancelled via an AbortSignal. */
  Aborted: 'ABORTED',
  /** A malformed or protocol-violating message was received. */
  ProtocolError: 'PROTOCOL_ERROR',
  /**
   * The caller is who it says it is (or cannot prove otherwise) but is not permitted to do
   * this. Distinct from VALIDATION_FAILED on purpose: a malformed message is the sender's
   * mistake and a client can fix it by sending a better one, whereas this is a policy refusal
   * no amount of reshaping will get past — the kernel's attested-registration check and its
   * satellite ingress gate both answer with it.
   */
  Unauthorized: 'UNAUTHORIZED',
  /** Anything that has no more specific code. */
  Internal: 'INTERNAL',
} as const;

export type ErrorCode = (typeof ErrorCodes)[keyof typeof ErrorCodes];

const KNOWN_CODES = new Set<string>(Object.values(ErrorCodes));

export class PlatformError extends Error {
  readonly code: ErrorCode;
  /** Safe-to-serialize extra context (never include payload data callers didn't send). */
  readonly details: Record<string, unknown> | undefined;
  /** True when retrying the same operation may succeed (transport-level faults). */
  readonly retryable: boolean;

  constructor(
    code: ErrorCode,
    message: string,
    options?: { details?: Record<string, unknown> | undefined; retryable?: boolean | undefined; cause?: unknown },
  ) {
    super(message, options?.cause !== undefined ? { cause: options.cause } : undefined);
    this.name = 'PlatformError';
    this.code = code;
    this.details = options?.details;
    this.retryable = options?.retryable ?? false;
  }

  /** Wire shape used inside `error` envelopes. */
  toJSON(): SerializedError {
    return { code: this.code, message: this.message, details: this.details, retryable: this.retryable };
  }

  static from(err: unknown, fallbackCode: ErrorCode = ErrorCodes.Internal): PlatformError {
    if (err instanceof PlatformError) return err;
    if (err instanceof Error) {
      return new PlatformError(fallbackCode, err.message, { cause: err });
    }
    return new PlatformError(fallbackCode, String(err));
  }

  static fromSerialized(wire: SerializedError): PlatformError {
    const code = KNOWN_CODES.has(wire.code) ? (wire.code as ErrorCode) : ErrorCodes.Internal;
    return new PlatformError(code, wire.message, {
      details: wire.details,
      retryable: wire.retryable ?? false,
    });
  }
}

export interface SerializedError {
  code: string;
  message: string;
  details?: Record<string, unknown> | undefined;
  retryable?: boolean | undefined;
}

export function isPlatformError(err: unknown, code?: ErrorCode): err is PlatformError {
  return err instanceof PlatformError && (code === undefined || err.code === code);
}
