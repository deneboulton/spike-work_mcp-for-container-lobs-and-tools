import { describe, expect, it } from 'vitest';
import {
  AppRegistrySchema,
  CapabilityRegistrationSchema,
  ControlMessageSchema,
  DEFERRED_RESULT_TYPE,
  DeferredResultEnvelopeSchema,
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
  // (spec/fdc3/v2.2.3/website/docs/api/spec.md). The Channel arm of IntentResult is
  // unimplemented here, so the declaration is refused at the wire rather than accepted and left
  // permanently unmatchable.
  it.each(['channel', 'channel<fdc3.instrument>'])('rejects the channel result type %s', (resultType) => {
    expect(() =>
      ToolDefinitionSchema.parse({ ...intentTool, binding: { ...intentTool.binding, resultType } }),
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

  it('matches no app for a channel request, since no binding can declare one', () => {
    expect(resultTypeMatches('demo.fx.orderAck', 'channel')).toBe(false);
    expect(resultTypeMatches(undefined, 'channel<demo.fx.orderAck>')).toBe(false);
    expect(isChannelResultType('channel')).toBe(true);
    expect(isChannelResultType('channel<fdc3.instrument>')).toBe(true);
    expect(isChannelResultType('fdc3.instrument')).toBe(false);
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
