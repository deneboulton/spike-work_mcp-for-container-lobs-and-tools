import { stripAttestation, type Envelope } from '../protocol/envelope.js';
import { ErrorCodes, PlatformError } from '../errors.js';
import { createLogger, type Logger } from '../logger.js';
import { withTimeout } from '../retry.js';
import type { Transport, TransportSession } from './transport.js';
import { WsFrameSchema, type WsFrame } from './wsFrames.js';

export interface WebSocketTransportOptions {
  url: string;
  /** How long to wait for the socket to open before failing the connect attempt. */
  connectTimeoutMs?: number;
  /** Application-level ping cadence; missing pongs mark the session down. */
  pingIntervalMs?: number;
  /** How long after a ping to wait for any inbound frame before declaring the session dead. */
  pongTimeoutMs?: number;
  logger?: Logger;
}

/**
 * Dev-mode transport: connects to the bridge's WebSocket hub. One instance
 * supports repeated connect() calls (each opens a fresh socket); PlatformBus
 * drives reconnection.
 */
export class WebSocketTransport implements Transport {
  readonly name = 'websocket';
  private readonly opts: Required<Omit<WebSocketTransportOptions, 'logger'>>;
  private readonly log: Logger;

  private ws: WebSocket | undefined;
  private session: TransportSession | undefined;
  private pingTimer: ReturnType<typeof setInterval> | undefined;
  private pongDeadline: ReturnType<typeof setTimeout> | undefined;

  constructor(options: WebSocketTransportOptions) {
    this.opts = {
      url: options.url,
      connectTimeoutMs: options.connectTimeoutMs ?? 5_000,
      pingIntervalMs: options.pingIntervalMs ?? 10_000,
      pongTimeoutMs: options.pongTimeoutMs ?? 5_000,
    };
    this.log = options.logger ?? createLogger('ws-transport');
  }

  async connect(session: TransportSession): Promise<void> {
    this.cleanupSocket();
    this.session = session;

    const ws = new WebSocket(this.opts.url);
    this.ws = ws;

    const opened = new Promise<void>((resolve, reject) => {
      ws.addEventListener('open', () => resolve(), { once: true });
      ws.addEventListener(
        'error',
        () =>
          reject(
            new PlatformError(ErrorCodes.Disconnected, `websocket connect failed: ${this.opts.url}`, {
              retryable: true,
            }),
          ),
        { once: true },
      );
    });

    await withTimeout(opened, this.opts.connectTimeoutMs, 'websocket connect', {
      onTimeout: () => ws.close(),
    });

    // Every handler is scoped to THIS socket and self-disarms when a newer socket
    // has replaced it. Without the guard, the close event of a dying previous
    // socket lands in the new session and tears it down — a reconnect death-spiral
    // that only shows up under real-world socket churn (e.g. a browser freezing a
    // background tab and force-closing its connections).
    ws.addEventListener('message', (ev) => {
      if (this.ws === ws) this.onMessage(ev);
    });
    ws.addEventListener('close', () => this.markDown(ws, 'socket closed'));
    ws.addEventListener('error', () => this.markDown(ws, 'socket error'));
    this.startHeartbeat();
    this.log.debug('connected', { url: this.opts.url });
  }

  subscribe(topic: string): Promise<void> {
    this.sendFrame({ type: 'sub', topics: [topic] });
    return Promise.resolve();
  }

  unsubscribe(topic: string): Promise<void> {
    // Best effort — an unsubscribe on a dying socket is meaningless anyway.
    try {
      this.sendFrame({ type: 'unsub', topics: [topic] });
    } catch {
      /* ignore */
    }
    return Promise.resolve();
  }

  send(env: Envelope): Promise<void> {
    // This transport can attest nothing (a WebSocket hub sees a socket, not a container
    // entity), and it must not RELAY an attestation an OpenFin hop attached upstream —
    // that would launder a container fact into a forgeable wire claim.
    this.sendFrame({ type: 'env', envelope: stripAttestation(env) });
    return Promise.resolve();
  }

  close(): Promise<void> {
    this.cleanupSocket();
    return Promise.resolve();
  }

  private sendFrame(frame: WsFrame): void {
    const ws = this.ws;
    if (!ws || ws.readyState !== WebSocket.OPEN) {
      throw new PlatformError(ErrorCodes.Disconnected, 'websocket is not open', { retryable: true });
    }
    ws.send(JSON.stringify(frame));
  }

  private onMessage(ev: MessageEvent): void {
    // Any inbound frame proves liveness.
    this.clearPongDeadline();

    let frame: WsFrame;
    try {
      const parsed = WsFrameSchema.safeParse(JSON.parse(String(ev.data)));
      if (!parsed.success) {
        this.log.warn('dropping malformed frame', { issues: parsed.error.issues.length });
        return;
      }
      frame = parsed.data;
    } catch {
      this.log.warn('dropping non-JSON frame');
      return;
    }

    switch (frame.type) {
      case 'env':
        this.session?.onEnvelope(frame.envelope as Envelope);
        break;
      case 'ping':
        try {
          this.sendFrame({ type: 'pong', ts: frame.ts });
        } catch {
          /* socket already dying */
        }
        break;
      case 'pong':
        break; // liveness already recorded above
      default:
        break; // sub/unsub are client→server only
    }
  }

  private startHeartbeat(): void {
    const ws = this.ws;
    this.pingTimer = setInterval(() => {
      try {
        this.sendFrame({ type: 'ping', ts: Date.now() });
        this.armPongDeadline();
      } catch {
        if (ws) this.markDown(ws, 'ping failed');
      }
    }, this.opts.pingIntervalMs);
  }

  private armPongDeadline(): void {
    if (this.pongDeadline) return; // already waiting on an earlier ping
    const ws = this.ws;
    this.pongDeadline = setTimeout(() => {
      if (ws) this.markDown(ws, `no traffic within ${this.opts.pongTimeoutMs}ms of ping`);
    }, this.opts.pongTimeoutMs);
  }

  private clearPongDeadline(): void {
    if (this.pongDeadline) {
      clearTimeout(this.pongDeadline);
      this.pongDeadline = undefined;
    }
  }

  private markDown(socket: WebSocket, reason: string): void {
    // Only the CURRENT socket may declare the session dead; events from sockets
    // already replaced by a reconnect are stale noise.
    if (this.ws !== socket) return;
    this.log.warn('session down', { reason });
    const session = this.session;
    this.cleanupSocket();
    session?.onDown(reason);
  }

  private cleanupSocket(): void {
    if (this.pingTimer) {
      clearInterval(this.pingTimer);
      this.pingTimer = undefined;
    }
    this.clearPongDeadline();
    const ws = this.ws;
    this.ws = undefined;
    if (ws && ws.readyState !== WebSocket.CLOSED && ws.readyState !== WebSocket.CLOSING) {
      try {
        ws.close();
      } catch {
        /* ignore */
      }
    }
  }
}
