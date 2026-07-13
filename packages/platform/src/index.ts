export {
  connectPlatform,
  deferredResult,
  toolRequestTopic,
  toolResult,
  type PlatformClient,
  type PlatformClientOptions,
  type IntentToolSpec,
  type RequestToolSpec,
  type ResourceSpec,
} from './client.js';
export { hostResource, type ResourceHostHandle, type ResourceHostSpec } from './resourceHost.js';
export { toJsonSchema, toToolInputSchema } from './schema.js';
