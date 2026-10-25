export {
  connectPlatform,
  deferredResult,
  toolRequestTopic,
  templateReadTopic,
  templateCompletionTopic,
  viewReadTopic,
  toolResult,
  type PlatformClient,
  type PlatformClientOptions,
  type IntentToolSpec,
  type RequestToolSpec,
  type ResourceSpec,
  type ResourceTemplateSpec,
  type ViewSpec,
  type SamplingRequestInput,
} from './client.js';
export { hostResource, type ResourceHostHandle, type ResourceHostSpec, type DemandSource } from './resourceHost.js';
export { createNativeResourcePlane, type NativeResourcePlane } from './nativeResourcePlane.js';
export { toJsonSchema, toToolInputSchema } from './schema.js';
