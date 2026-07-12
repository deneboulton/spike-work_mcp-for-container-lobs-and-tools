import { afterEach, describe, expect, it } from 'vitest';
import { PlatformBus } from '../src/bus/bus.js';
import { IntentRouter } from '../src/router/intents.js';
import { ChannelClient } from '../src/router/channels.js';
import { BroadcastClient } from '../src/router/broadcast.js';
import { MemoryHub, MemoryTransport } from '../src/transport/memory.js';
import { ErrorCodes } from '../src/errors.js';
import { setLogLevel } from '../src/logger.js';

setLogLevel('error');

async function flush(): Promise<void> {
  await new Promise((r) => setTimeout(r, 0));
  await new Promise((r) => setTimeout(r, 0));
}

describe('routers', () => {
  const buses: PlatformBus[] = [];

  async function participant(hub: MemoryHub, appId: string) {
    const bus = new PlatformBus({
      appId,
      transport: new MemoryTransport(hub),
      requestTimeoutMs: 300,
      reconnectBaseMs: 1,
      reconnectCapMs: 5,
    });
    buses.push(bus);
    await bus.start();
    return {
      bus,
      intents: new IntentRouter(bus),
      channels: new ChannelClient(bus),
      broadcast: new BroadcastClient(bus),
    };
  }

  afterEach(async () => {
    await Promise.all(buses.splice(0).map((b) => b.close().catch(() => undefined)));
  });

  it('raises an intent and receives the handler resolution', async () => {
    const hub = new MemoryHub();
    const raiser = await participant(hub, 'raiser');
    const handlerApp = await participant(hub, 'handler');

    handlerApp.intents.addIntentListener('CreateFxOrder', (context) => ({
      orderId: 'ord-1',
      symbol: (context as { symbol?: string }).symbol,
    }));

    const result = await raiser.intents.raiseIntent('CreateFxOrder', {
      type: 'demo.fx.order',
      symbol: 'EURUSD',
    });
    expect(result).toEqual({ orderId: 'ord-1', symbol: 'EURUSD' });
  });

  it('targeted raise is only answered by the addressed app', async () => {
    const hub = new MemoryHub();
    const raiser = await participant(hub, 'raiser');
    const appA = await participant(hub, 'app-a');
    const appB = await participant(hub, 'app-b');

    appA.intents.addIntentListener('Ping', () => 'from-a');
    appB.intents.addIntentListener('Ping', () => 'from-b');

    const result = await raiser.intents.raiseIntent('Ping', { type: 'demo.ping' }, { target: { appId: 'app-b' } });
    expect(result).toBe('from-b');
  });

  it('unhandled intents surface as TIMEOUT', async () => {
    const hub = new MemoryHub();
    const raiser = await participant(hub, 'raiser');

    await expect(
      raiser.intents.raiseIntent('Nobody', { type: 'demo.none' }, { timeoutMs: 50 }),
    ).rejects.toMatchObject({ code: ErrorCodes.Timeout });
  });

  it('channel data flows producer → consumer, and snapshots round-trip', async () => {
    const hub = new MemoryHub();
    const producer = await participant(hub, 'producer');
    const consumer = await participant(hub, 'consumer');

    const seen: unknown[] = [];
    consumer.channels.onData('fx.blotter', (data) => seen.push(data));
    producer.channels.serveSnapshots('fx.blotter', () => [{ id: 't1' }]);

    producer.channels.publish('fx.blotter', { id: 't2' });
    await flush();
    expect(seen).toEqual([{ id: 't2' }]);

    const snapshot = await consumer.bus.request('platform/channels/fx.blotter', {
      type: 'channel.snapshot',
      channelId: 'fx.blotter',
    });
    expect(snapshot).toMatchObject({ data: [{ id: 't1' }] });
  });

  it('broadcast fans out to listeners of the context type only', async () => {
    const hub = new MemoryHub();
    const sender = await participant(hub, 'sender');
    const listenerApp = await participant(hub, 'listener');

    const seen: unknown[] = [];
    listenerApp.broadcast.addContextListener('demo.instrument', (ctx) => seen.push(ctx));
    listenerApp.broadcast.addContextListener('demo.other', (ctx) => seen.push(['wrong', ctx]));

    sender.broadcast.broadcast({ type: 'demo.instrument', symbol: 'GBPUSD' });
    await flush();

    expect(seen).toEqual([{ type: 'demo.instrument', symbol: 'GBPUSD' }]);
  });
});
