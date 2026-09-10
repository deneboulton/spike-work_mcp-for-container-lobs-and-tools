import { describe, expect, it } from 'vitest';
import {
  AppRegistrySchema,
  CapabilityRegistrationSchema,
  ControlMessageSchema,
  DEFERRED_RESULT_TYPE,
  DeferredResultEnvelopeSchema,
  EnvelopeSchema,
  MessageKind,
  createEnvelope,
  KernelRegistrySchema,
  TOOL_RESULT_TYPE,
  TaskCompleteSchema,
  ToolDefinitionSchema,
  ToolResultEnvelopeSchema,
  ResourceDefinitionSchema,
  ResourceTemplateDefinitionSchema,
  RegisterCapabilitiesSchema,
  SAMPLING_CREATE_MESSAGE_TYPE,
  SamplingCreateMessageSchema,
  SamplingResultSchema,
  channelResultContextType,
  isChannelResultType,
  resultTypeMatches,
} from '../src/index.js';

/**
 * Wire-shape tests for the optional tool-metadata fields (tool annotations, icons,
 * resource links). These lock the TS contract that the C# golden-JSON tests mirror — if
 * either side drifts, one of the two suites fails.
 */
describe('tool annotations + icons on the registration wire', () => {
  const baseTool = {
    name: 'create-fx-order',
    description: 'Populate the ticket',
    inputSchema: { type: 'object' },
    binding: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order' },
  };

  it('accepts a tool with annotations and icons', () => {
    const parsed = ToolDefinitionSchema.parse({
      ...baseTool,
      annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false },
      icons: [{ src: 'data:image/svg+xml,<svg/>', mimeType: 'image/svg+xml', sizes: '48x48' }],
    });
    expect(parsed.annotations).toEqual({ readOnlyHint: false, destructiveHint: false, idempotentHint: false });
    expect(parsed.icons?.[0]?.src).toBe('data:image/svg+xml,<svg/>');
  });

  it('keeps annotations/icons optional (omitting them still validates)', () => {
    const parsed = ToolDefinitionSchema.parse(baseTool);
    expect(parsed.annotations).toBeUndefined();
    expect(parsed.icons).toBeUndefined();
  });

  it('rejects a non-boolean hint', () => {
    expect(() =>
      ToolDefinitionSchema.parse({ ...baseTool, annotations: { readOnlyHint: 'yes' } }),
    ).toThrow();
  });

  it('carries icons on a resource definition', () => {
    const parsed = ResourceDefinitionSchema.parse({
      uri: 'fx://blotter',
      name: 'FX blotter',
      icons: [{ src: 'data:image/svg+xml,<svg/>' }],
      binding: { type: 'channel', channelId: 'fx.blotter' },
    });
    expect(parsed.icons?.[0]?.src).toBe('data:image/svg+xml,<svg/>');
  });

  it('round-trips a full registration with the new fields through the wire schema', () => {
    const registration = {
      appId: 'fx-trader',
      instanceId: 'inst-1',
      tools: [
        {
          ...baseTool,
          annotations: { readOnlyHint: true, idempotentHint: true },
          icons: [{ src: 'data:image/svg+xml,<svg/>' }],
        },
      ],
      resources: [],
    };
    const parsed = CapabilityRegistrationSchema.parse(registration);
    expect(parsed.tools[0]?.annotations?.readOnlyHint).toBe(true);
  });
});

/**
 * The intent binding's declared `resultType` — the field FDC3's `AppMetadata.resultType` is
 * populated from, and the one a result-typed `findIntent` filters on. These lock the TS half of
 * the wire; `ProtocolJsonTests.Parses_a_ts_registration_whose_intent_binding_declares_a_result_type`
 * and `…serializes_to_the_ts_wire_shape` lock the C# half against the same shapes.
 */
describe('intent binding resultType', () => {
  const intentTool = {
    name: 'create-fx-order',
    description: 'Populate the ticket',
    inputSchema: { type: 'object' },
    binding: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order' },
  };

  it('carries a declared result type distinct from the input context type', () => {
    const parsed = ToolDefinitionSchema.parse({
      ...intentTool,
      binding: { ...intentTool.binding, resultType: 'demo.fx.orderAck' },
    });
    expect(parsed.binding).toMatchObject({ contextType: 'demo.fx.order', resultType: 'demo.fx.orderAck' });
  });

  it('leaves it undefined when the app declares none (absence is a claim, not a default)', () => {
    const parsed = ToolDefinitionSchema.parse(intentTool);
    expect(parsed.binding.type === 'intent' && parsed.binding.resultType).toBeUndefined();
  });

  // FDC3 spells a channel result "channel" or "channel<contextType>"
  // (spec/fdc3/v2.2.3/website/docs/api/spec.md). Accepted WITH the app-hosted channel it streams
  // over: that pairing is what makes the declaration checkable rather than a promise about what a
  // handler will remember to return.
  it.each(['channel', 'channel<fdc3.instrument>'])('accepts the channel result type %s with its channel', (resultType) => {
    const parsed = ToolDefinitionSchema.parse({
      ...intentTool,
      binding: { ...intentTool.binding, resultType, resultChannelId: 'fx.quotes' },
    });
    expect(parsed.binding).toMatchObject({ resultType, resultChannelId: 'fx.quotes' });
  });

  it.each(['channel', 'channel<fdc3.instrument>'])('rejects the channel result type %s with no channel to stream over', (resultType) => {
    expect(() =>
      ToolDefinitionSchema.parse({ ...intentTool, binding: { ...intentTool.binding, resultType } }),
    ).toThrow();
  });

  it('rejects a result channel that no channel result type points at', () => {
    expect(() =>
      ToolDefinitionSchema.parse({
        ...intentTool,
        binding: { ...intentTool.binding, resultType: 'demo.fx.orderAck', resultChannelId: 'fx.quotes' },
      }),
    ).toThrow();
  });

  it('rejects an empty result type (declaring nothing is done by omission)', () => {
    expect(() =>
      ToolDefinitionSchema.parse({ ...intentTool, binding: { ...intentTool.binding, resultType: '' } }),
    ).toThrow();
  });

  it('has no place on a request binding — only an intent is discovered by result type', () => {
    const parsed = ToolDefinitionSchema.parse({
      ...intentTool,
      binding: { type: 'request', topic: 'platform/tools/fx-trader/get-fx-quote', resultType: 'demo.fx.orderAck' },
    });
    expect(parsed.binding).not.toHaveProperty('resultType');
  });
});

describe('resultTypeMatches (the FDC3 filter rule, shared by every TS producer of AppMetadata)', () => {
  it('returns everything when no result type is requested', () => {
    expect(resultTypeMatches(undefined, undefined)).toBe(true);
    expect(resultTypeMatches('demo.fx.orderAck', undefined)).toBe(true);
  });

  it('matches an exact declared type and nothing else', () => {
    expect(resultTypeMatches('demo.fx.orderAck', 'demo.fx.orderAck')).toBe(true);
    expect(resultTypeMatches('demo.fx.orderAck', 'demo.fx.order')).toBe(false);
    expect(resultTypeMatches('demo.fx.orderAck', 'DEMO.FX.ORDERACK')).toBe(false);
  });

  it('excludes an app that declared nothing — unknown is not a match', () => {
    expect(resultTypeMatches(undefined, 'demo.fx.orderAck')).toBe(false);
  });

  // The spec's one non-exact rule, pinned to the conformance suite's own app set
  // (api/conformance/Intents-Tests.md): E declares `sharedTestingIntent2(testContextY) => channel`
  // and F declares `=> channel<testContextZ>`.
  //
  //   2.0-FindIntentAppDByResultChannel1: findIntent(…, "channel")               → E and F
  //   2.0-FindIntentAppDByResultChannel2: findIntent(…, "channel<testContextZ>") → F only
  describe('the channel widening rule', () => {
    const E = 'channel';
    const F = 'channel<testContextZ>';

    it('widens a bare "channel" request onto typed channel declarations (…ByResultChannel1)', () => {
      expect(resultTypeMatches(E, 'channel')).toBe(true);
      expect(resultTypeMatches(F, 'channel')).toBe(true);
    });

    it('does NOT narrow a typed request back onto a bare declaration (…ByResultChannel2)', () => {
      expect(resultTypeMatches(F, 'channel<testContextZ>')).toBe(true);
      expect(resultTypeMatches(E, 'channel<testContextZ>')).toBe(false);
      expect(resultTypeMatches(F, 'channel<testContextY>')).toBe(false);
    });

    it('never crosses between channel and value result types in either direction', () => {
      expect(resultTypeMatches('demo.fx.orderAck', 'channel')).toBe(false);
      expect(resultTypeMatches(undefined, 'channel')).toBe(false);
      expect(resultTypeMatches(F, 'testContextZ')).toBe(false);
    });

    it('recognises the syntax, and only the syntax', () => {
      expect(isChannelResultType('channel')).toBe(true);
      expect(isChannelResultType('channel<fdc3.instrument>')).toBe(true);
      expect(isChannelResultType('fdc3.instrument')).toBe(false);
      // An unterminated `channel<` is not the spec's syntax; treating it as one would let a typo
      // silently join every widened search.
      expect(isChannelResultType('channel<fdc3.instrument')).toBe(false);
      expect(channelResultContextType('channel<fdc3.instrument>')).toBe('fdc3.instrument');
      expect(channelResultContextType('channel')).toBeUndefined();
      expect(channelResultContextType('fdc3.instrument')).toBeUndefined();
    });
  });
});

describe('tool-result envelope with resource links', () => {
  it('parses a wrapper carrying structured + resourceLinks', () => {
    const parsed = ToolResultEnvelopeSchema.parse({
      type: TOOL_RESULT_TYPE,
      structured: { orderId: 'ORD-1', status: 'PENDING_APPROVAL' },
      resourceLinks: [{ uri: 'fx://blotter', name: 'FX trade blotter', mimeType: 'application/json' }],
    });
    expect(parsed.resourceLinks?.[0]?.uri).toBe('fx://blotter');
  });

  it('requires a name on each resource link (MCP content-block rule)', () => {
    expect(() =>
      ToolResultEnvelopeSchema.parse({
        type: TOOL_RESULT_TYPE,
        resourceLinks: [{ uri: 'fx://blotter' }],
      }),
    ).toThrow();
  });

  it('rejects a wrapper with the wrong discriminator', () => {
    expect(() => ToolResultEnvelopeSchema.parse({ type: 'nope', structured: {} })).toThrow();
  });
});

describe('deferred-result envelope + task.complete (tasks wire)', () => {
  it('parses a deferred-result wrapper with immediate value and links', () => {
    const parsed = DeferredResultEnvelopeSchema.parse({
      type: DEFERRED_RESULT_TYPE,
      deferralId: 'ORD-1',
      immediate: { orderId: 'ORD-1', status: 'PENDING_APPROVAL' },
      resourceLinks: [{ uri: 'fx://blotter', name: 'FX trade blotter' }],
    });
    expect(parsed.deferralId).toBe('ORD-1');
    expect(parsed.resourceLinks?.[0]?.uri).toBe('fx://blotter');
  });

  it('requires a deferralId', () => {
    expect(() => DeferredResultEnvelopeSchema.parse({ type: DEFERRED_RESULT_TYPE, immediate: {} })).toThrow();
  });

  it('rejects a deferred wrapper with the wrong discriminator', () => {
    expect(() => DeferredResultEnvelopeSchema.parse({ type: 'nope', deferralId: 'x' })).toThrow();
  });

  it('parses a task.complete control frame carrying the terminal result', () => {
    const parsed = TaskCompleteSchema.parse({
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-1',
      result: { orderId: 'ORD-1', status: 'FILLED', deskMessage: 'filled', rate: 1.2345 },
    });
    expect(parsed.appId).toBe('fx-trader');
    expect((parsed.result as { status: string }).status).toBe('FILLED');
  });

  it('discriminates task.complete inside the control-message union', () => {
    const parsed = ControlMessageSchema.parse({
      type: 'task.complete',
      appId: 'fx-trader',
      deferralId: 'ORD-1',
      result: { status: 'REJECTED' },
    });
    expect(parsed.type).toBe('task.complete');
  });
});

describe('resource templates on the registration wire', () => {
  const baseTemplate = {
    uriTemplate: 'fx://orders/{orderId}',
    name: 'FX order',
    readTopic: 'platform/templates/fx-trader/FX order/read',
  };

  it('accepts a full template with completions and icons', () => {
    const parsed = ResourceTemplateDefinitionSchema.parse({
      ...baseTemplate,
      title: 'FX order detail',
      description: 'One order by id',
      mimeType: 'application/json',
      icons: [{ src: 'data:image/svg+xml,<svg/>' }],
      timeoutMs: 5000,
      completions: [{ variable: 'orderId', topic: 'platform/templates/fx-trader/FX order/complete/orderId' }],
    });
    expect(parsed.uriTemplate).toBe('fx://orders/{orderId}');
    expect(parsed.completions?.[0]?.variable).toBe('orderId');
  });

  it('keeps completions optional (a read-only template still validates)', () => {
    const parsed = ResourceTemplateDefinitionSchema.parse(baseTemplate);
    expect(parsed.completions).toBeUndefined();
  });

  it('requires uriTemplate, name and readTopic', () => {
    expect(() => ResourceTemplateDefinitionSchema.parse({ name: 'x', readTopic: 't' })).toThrow();
    expect(() => ResourceTemplateDefinitionSchema.parse({ uriTemplate: 'u', readTopic: 't' })).toThrow();
    expect(() => ResourceTemplateDefinitionSchema.parse({ uriTemplate: 'u', name: 'x' })).toThrow();
  });

  it('carries resourceTemplates through the full registration (kernel forwards it verbatim)', () => {
    const parsed = RegisterCapabilitiesSchema.parse({
      type: 'capabilities.register',
      registration: {
        appId: 'fx-trader',
        instanceId: 'inst-1',
        tools: [],
        resources: [],
        resourceTemplates: [{ ...baseTemplate, completions: [{ variable: 'orderId', topic: 't' }] }],
      },
    });
    // The kernel re-serializes the parsed registration, so a field zod strips is a field the
    // bridge never sees — this asserts resourceTemplates survives the parse.
    expect(parsed.registration.resourceTemplates?.[0]?.uriTemplate).toBe('fx://orders/{orderId}');
  });

  it('keeps resourceTemplates optional on the registration', () => {
    const parsed = RegisterCapabilitiesSchema.parse({
      type: 'capabilities.register',
      registration: { appId: 'a', instanceId: 'i', tools: [], resources: [] },
    });
    expect(parsed.registration.resourceTemplates).toBeUndefined();
  });
});

describe('launchable-app icons on the kernel.registry push', () => {
  it('accepts icons on kernel.registry apps', () => {
    const parsed = KernelRegistrySchema.parse({
      type: 'kernel.registry',
      apps: [{ appId: 'fx-sales', title: 'FX Sales', intents: ['CreateFxOrder'], icons: [{ src: 'data:image/svg+xml,<svg/>' }] }],
    });
    expect(parsed.apps[0]?.icons?.[0]?.src).toBe('data:image/svg+xml,<svg/>');
  });

  it('accepts icons on an app-registry document entry', () => {
    const parsed = AppRegistrySchema.parse({
      apps: [{ appId: 'fx-trader', url: 'http://localhost:5173', intents: ['CreateFxOrder'], icons: [{ src: 'x' }] }],
    });
    expect(parsed.apps[0]?.icons?.[0]?.src).toBe('x');
  });
});

/**
 * The W3C trace context on our own envelope. Spelled exactly like the header it carries,
 * lower-case, in both languages — `ProtocolJsonTests.Envelope_carries_the_trace_context_under_the_w3c_header_name`
 * locks the C# half against the same golden shape. Optional, and absent is the normal case:
 * every producer that has no span to speak of sends the envelope it always sent.
 */
describe('trace context on the envelope', () => {
  const traceparent = '00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-01';
  const base = {
    v: 1,
    id: 'env-1',
    kind: 'request',
    topic: 'platform/router/route',
    source: { appId: 'platform-kernel', instanceId: 'kernel-1' },
    ts: 1760000000000,
    payload: { type: 'router.route' },
  };

  it('accepts and keeps traceparent (zod strips undeclared keys, so it must be declared)', () => {
    const parsed = EnvelopeSchema.parse({ ...base, traceparent });
    expect(parsed.traceparent).toBe(traceparent);
  });

  it('parses an envelope as the C# bridge serializes it, with traceparent present', () => {
    // Golden sample: Platform.Core `Envelope.Create(..., traceparent: …)` through PlatformJson.
    const parsed = EnvelopeSchema.parse({
      v: 1,
      id: '5e0f7bb8-0f43-4b2f-9b9e-2f4f6a1c2d3e',
      kind: 'request',
      topic: 'platform/kernel/ingress',
      source: { appId: 'mcp-bridge', instanceId: 'bridge-1' },
      ts: 1760000000000,
      traceparent,
      payload: { type: 'kernel.ingress' },
    });
    expect(parsed.traceparent).toBe(traceparent);
  });

  it('keeps it optional (an envelope without one still validates, and reads as absent)', () => {
    expect(EnvelopeSchema.parse(base).traceparent).toBeUndefined();
  });

  it('createEnvelope carries it only when given — no key at all otherwise', () => {
    const source = { appId: 'a', instanceId: 'b' };
    const with_ = createEnvelope({ kind: MessageKind.Publish, topic: 't', source, payload: {}, traceparent });
    expect(with_.traceparent).toBe(traceparent);
    const without = createEnvelope({ kind: MessageKind.Publish, topic: 't', source, payload: {} });
    expect('traceparent' in without).toBe(false);
  });
});

describe('sampling wire (the inverted arrow)', () => {
  it('parses a full sampling.createMessage request', () => {
    const parsed = SamplingCreateMessageSchema.parse({
      type: SAMPLING_CREATE_MESSAGE_TYPE,
      appId: 'fx-trader',
      messages: [
        { role: 'user', text: 'Summarise this blotter: BUY 5,000,000 EURUSD @ 1.0847 [FILLED]' },
      ],
      systemPrompt: 'You are a concise desk assistant.',
      maxTokens: 400,
    });
    expect(parsed.appId).toBe('fx-trader');
    expect(parsed.messages[0]?.role).toBe('user');
    expect(parsed.maxTokens).toBe(400);
  });

  it('keeps systemPrompt and maxTokens optional', () => {
    const parsed = SamplingCreateMessageSchema.parse({
      type: SAMPLING_CREATE_MESSAGE_TYPE,
      appId: 'fx-trader',
      messages: [{ role: 'user', text: 'hi' }],
    });
    expect(parsed.systemPrompt).toBeUndefined();
    expect(parsed.maxTokens).toBeUndefined();
  });

  it('requires at least one message and a known role', () => {
    expect(() =>
      SamplingCreateMessageSchema.parse({ type: SAMPLING_CREATE_MESSAGE_TYPE, appId: 'a', messages: [] }),
    ).toThrow();
    expect(() =>
      SamplingCreateMessageSchema.parse({
        type: SAMPLING_CREATE_MESSAGE_TYPE,
        appId: 'a',
        messages: [{ role: 'system', text: 'nope' }],
      }),
    ).toThrow();
  });

  it('rejects the wrong discriminator', () => {
    expect(() =>
      SamplingCreateMessageSchema.parse({ type: 'nope', appId: 'a', messages: [{ role: 'user', text: 'x' }] }),
    ).toThrow();
  });

  it('parses a sampling result as the C# bridge produces it (nulls omitted)', () => {
    // Golden sample: SamplingResultMessage serialized by PlatformJson (camelCase, no nulls).
    const full = SamplingResultSchema.parse({
      text: 'Mostly EURUSD buying; one large GBPUSD reject.',
      model: 'claude-sonnet-4-5',
      stopReason: 'endTurn',
    });
    expect(full.model).toBe('claude-sonnet-4-5');
    // model/stopReason are optional — a minimal client reply still validates.
    const minimal = SamplingResultSchema.parse({ text: 'summary' });
    expect(minimal.model).toBeUndefined();
  });
});
