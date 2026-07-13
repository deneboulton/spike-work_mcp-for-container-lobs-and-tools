export {
  connectPlatform,
  deferredResult,
  toolRequestTopic,
  templateReadTopic,
  templateCompletionTopic,
  toolResult,
  type PlatformClient,
  type PlatformClientOptions,
  type IntentToolSpec,
  type RequestToolSpec,
  type ResourceSpec,
  type ResourceTemplateSpec,
  type SamplingRequestInput,
} from './client.js';
export { hostResource, type ResourceHostHandle, type ResourceHostSpec } from './resourceHost.js';
export { toJsonSchema, toToolInputSchema } from './schema.js';
