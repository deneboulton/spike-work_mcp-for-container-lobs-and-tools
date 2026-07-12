import { z } from 'zod';
import { ErrorCodes, PlatformError, type JsonSchema } from '@platform/interop';

/**
 * Convert a zod schema to the JSON Schema document that travels in the capability
 * registration (and ultimately becomes the MCP tool's inputSchema/outputSchema).
 */
export function toJsonSchema(schema: z.ZodType): JsonSchema {
  const json = z.toJSONSchema(schema, { target: 'draft-2020-12', io: 'input' }) as JsonSchema;
  // The $schema keyword is noise inside an MCP tool definition.
  delete json['$schema'];
  return json;
}

/** MCP tool input schemas must describe an object. Fail registration early, not at call time. */
export function toToolInputSchema(schema: z.ZodType, toolName: string): JsonSchema {
  const json = toJsonSchema(schema);
  if (json['type'] !== 'object') {
    throw new PlatformError(
      ErrorCodes.ValidationFailed,
      `tool "${toolName}": input schema must be an object schema (got type "${String(json['type'])}")`,
    );
  }
  return json;
}
