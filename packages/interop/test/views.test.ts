import { describe, expect, it } from 'vitest';
import {
  RegisterCapabilitiesSchema,
  TOOL_VISIBILITY,
  ToolDefinitionSchema,
  VIEW_PERMISSIONS,
  ViewContentSchema,
  ViewDefinitionSchema,
  ViewReadRequestSchema,
} from '../src/index.js';

/**
 * Views on the registration wire. These lock the TS half of the contract that
 * dotnet/tests/Platform.Core.Tests/ViewRegistrationTests.cs locks for C#: the same golden
 * registration parses on both sides, and the C#-serialized view (absent options omitted) parses
 * here. If either side drifts, one of the two suites fails.
 */
describe('views on the registration wire', () => {
  const baseView = { name: 'ticket', readTopic: 'platform/views/fx-trader/ticket/read' };
  const baseTool = {
    name: 'create-fx-order',
    description: 'Populate the FX order ticket',
    inputSchema: { type: 'object' },
    binding: { type: 'intent', intent: 'CreateFxOrder', contextType: 'demo.fx.order' },
  };

  it('parses the golden registration the C# suite parses', () => {
    const parsed = RegisterCapabilitiesSchema.parse({
      type: 'capabilities.register',
      registration: {
        appId: 'fx-trader',
        instanceId: 'abc-123',
        tools: [{ ...baseTool, view: 'ticket', visibility: ['model', 'app'] }],
        resources: [],
        views: [{
          ...baseView,
          title: 'FX order ticket',
          description: 'Review an order before it is booked.',
          timeoutMs: 4000,
          csp: {
            connectDomains: ['https://api.example.com'],
            resourceDomains: ['https://cdn.example.com'],
            frameDomains: ['https://player.example.com'],
            baseUriDomains: ['https://base.example.com'],
          },
          permissions: ['camera', 'clipboardWrite'],
          prefersBorder: true,
        }],
      },
    });
    // The kernel re-serializes the parsed registration, so a key zod strips is a key the bridge
    // never sees — asserting on the parse output, not the input, is what proves survival.
    const view = parsed.registration.views?.[0];
    expect(view?.csp?.baseUriDomains).toEqual(['https://base.example.com']);
    expect(view?.permissions).toEqual(['camera', 'clipboardWrite']);
    expect(view?.prefersBorder).toBe(true);
    expect(parsed.registration.tools[0]?.view).toBe('ticket');
    expect(parsed.registration.tools[0]?.visibility).toEqual(['model', 'app']);
  });

  it('parses a view as the C# side serializes it (absent options omitted, not null)', () => {
    const parsed = ViewDefinitionSchema.parse({ ...baseView, title: 'FX order ticket' });
    expect(parsed.csp).toBeUndefined();
    expect(parsed.permissions).toBeUndefined();
  });

  it('keeps views optional on the registration', () => {
    const parsed = RegisterCapabilitiesSchema.parse({
      type: 'capabilities.register',
      registration: { appId: 'a', instanceId: 'i', tools: [], resources: [] },
    });
    expect(parsed.registration.views).toBeUndefined();
  });

  it('requires a URI-safe name and a read topic', () => {
    // The name becomes a path segment of the minted `ui://mcp-bridge/{appId}/{name}`, so it obeys the same
    // pattern a tool name does — nothing that could leave its segment.
    expect(() => ViewDefinitionSchema.parse({ ...baseView, name: '../escape' })).toThrow();
    expect(() => ViewDefinitionSchema.parse({ ...baseView, name: 'has space' })).toThrow();
    expect(() => ViewDefinitionSchema.parse({ name: 'ticket' })).toThrow();
  });

  it('refuses a blank CSP origin, exactly where the C# registry strips the view for one', () => {
    expect(() => ViewDefinitionSchema.parse({ ...baseView, csp: { connectDomains: [' '] } })).toThrow();
    expect(() => ViewDefinitionSchema.parse({ ...baseView, csp: { connectDomains: [''] } })).toThrow();
  });

  it('admits exactly the four permissions the spec defines, each once', () => {
    expect(VIEW_PERMISSIONS).toEqual(['camera', 'microphone', 'geolocation', 'clipboardWrite']);
    expect(() => ViewDefinitionSchema.parse({ ...baseView, permissions: ['telepathy'] })).toThrow();
    expect(() => ViewDefinitionSchema.parse({ ...baseView, permissions: ['camera', 'camera'] })).toThrow();
    // Empty is refused on both sides: the way to ask for nothing is to omit the field.
    expect(() => ViewDefinitionSchema.parse({ ...baseView, permissions: [] })).toThrow();
  });

  it('admits exactly the two visibility members, each once, and never an empty list', () => {
    expect(TOOL_VISIBILITY).toEqual(['model', 'app']);
    expect(() => ToolDefinitionSchema.parse({ ...baseTool, visibility: [] })).toThrow();
    expect(() => ToolDefinitionSchema.parse({ ...baseTool, visibility: ['user'] })).toThrow();
    expect(() => ToolDefinitionSchema.parse({ ...baseTool, visibility: ['app', 'app'] })).toThrow();
    expect(ToolDefinitionSchema.parse({ ...baseTool, visibility: ['app'] }).view).toBeUndefined();
  });

  it('parses the read request exactly as the C# side serializes it', () => {
    expect(ViewReadRequestSchema.parse(JSON.parse('{"name":"ticket"}'))).toEqual({ name: 'ticket' });
  });

  it('carries a view read answer as an html string', () => {
    expect(ViewContentSchema.parse({ html: '<!DOCTYPE html><html></html>' }).html).toContain('<html>');
    expect(() => ViewContentSchema.parse({ text: '<html></html>' })).toThrow();
  });
});
