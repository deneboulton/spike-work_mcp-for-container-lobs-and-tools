// Core surface
export { connectInterop, DEFAULT_BUS_URL, type Interop, type InteropOptions, type NativeEvents } from './interop.js';
export { PlatformBus, IGNORE_REQUEST, type BusState, type PlatformBusOptions, type PublishOptions, type RequestHandler, type RequestOptions } from './bus/bus.js';
export { TRACER_NAME, TraceAttributes, annotateSpan, contextFromTraceparent, traceparentOf } from './tracing.js';
export { IntentRouter, type IntentHandler, type RaiseIntentOptions } from './router/intents.js';
export { ChannelClient, type ChannelDataListener, type ListenerCountListener, type SnapshotProvider } from './router/channels.js';
export { BroadcastClient, type ContextListener } from './router/broadcast.js';

// Transports
export type { Transport, TransportSession } from './transport/transport.js';
export { WebSocketTransport, type WebSocketTransportOptions } from './transport/websocket.js';
export {
  OpenFinTransport,
  isOpenFin,
  getOpenFin,
  type OpenFinChannelApi,
  type OpenFinChannelClient,
} from './transport/openfin.js';
export {
  attachNativeFdc3,
  NATIVE_RESULT_TYPE,
  NATIVE_DEADLINE_MEMBER,
  NativeResultEnvelopeSchema,
  type NativeResultEnvelope,
  wrapNativeFault,
  wrapNativeResult,
  unwrapNativeResult,
  resourceStreamIntent,
  resourceStreamChannelId,
  RESOURCE_STREAM_INTENT_PREFIX,
  RESOURCE_REQUEST_CONTEXT,
  RESOURCE_DATA_CONTEXT,
  type NativeFdc3,
  type Fdc3Subset,
  type Fdc3PrivateChannel,
  type Fdc3Listener,
  type Fdc3IntentMetadata,
  type Fdc3IntentResolution,
} from './transport/nativeFdc3.js';
export {
  interopBrokerChannelName,
  probeInteropBroker,
  watchInteropBroker,
  type BrokerLifecycleHandlers,
} from './transport/brokerLifecycle.js';
export { MemoryHub, MemoryTransport } from './transport/memory.js';

// Protocol
export {
  PROTOCOL_VERSION,
  MessageKind,
  Topics,
  TopicPrefixes,
  toolRequestTopic,
  templateReadTopic,
  viewReadTopic,
  templateCompletionTopic,
  createEnvelope,
  stripAttestation,
  EnvelopeSchema,
  type Envelope,
  type AttestedIdentity,
  type Participant,
} from './protocol/envelope.js';
export * from './protocol/control.js';
export * from './protocol/capabilities.js';
export * from './protocol/messages.js';
export * from './protocol/kernel.js';
export * from './protocol/fdc3Remote.js';
export * from './protocol/sampling.js';
export * from './protocol/busChannel.js';
export { WsFrameSchema, type WsFrame } from './transport/wsFrames.js';

// Utilities
export { ProgressReporter, type ProgressReporterOptions } from './progress.js';
export { PlatformError, ErrorCodes, isPlatformError, type ErrorCode, type SerializedError } from './errors.js';
export { withRetry, withTimeout, backoffDelay, sleep, DEFAULT_RETRY, type RetryOptions, type BackoffOptions } from './retry.js';
export { TypedEmitter, type Unsubscribe } from './events.js';
export { createLogger, setLogLevel, type Logger, type LogLevel } from './logger.js';
export { newId } from './ids.js';
