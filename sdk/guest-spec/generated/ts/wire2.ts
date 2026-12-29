export interface HttpFetchFetchInput {
  readonly op: "fetch";
  readonly url: string;
  readonly method?: string;
  readonly headers?: ReadonlyArray<ReadonlyArray<string>>;
  readonly timeoutMs?: number;
  readonly clientCertificate?: string;
  readonly secretHeaders?: ReadonlyArray<ReadonlyArray<string>>;
}

export interface HttpFetchFetchOutput {
  readonly status: number;
  readonly headers: ReadonlyArray<ReadonlyArray<string>>;
}

export interface CryptoSignXmlInput {
  readonly op: "signXml";
  readonly certificate: string;
  readonly referenceId: string;
  readonly algorithm: string;
}

export interface CryptoSignXmlOutput {
  readonly certificateNotAfter: string;
}

export interface CryptoSignInput {
  readonly op: "sign";
  readonly key: string;
  readonly algorithm: string;
}

export interface CryptoSignOutput {
}

export interface CryptoVerifyInput {
  readonly op: "verify";
  readonly key: string;
  readonly algorithm: string;
  readonly signature: string;
}

export interface CryptoVerifyOutput {
  readonly valid: boolean;
}

export interface CryptoCertificateInput {
  readonly op: "certificate";
  readonly certificate: string;
}

export interface CryptoCertificateOutput {
  readonly subject: string;
  readonly issuer: string;
  readonly serialNumber: string;
  readonly notBefore: string;
  readonly notAfter: string;
}

export interface CryptoHashInput {
  readonly op: "hash";
  readonly algorithm: string;
}

export interface CryptoHashOutput {
}

export interface CryptoHmacInput {
  readonly op: "hmac";
  readonly secret: string;
  readonly algorithm: string;
}

export interface CryptoHmacOutput {
}

export interface CryptoRandomInput {
  readonly op: "random";
  readonly bytes: number;
}

export interface CryptoRandomOutput {
}

export interface RealtimePublishInput {
  readonly op: "publish";
  readonly room: string;
  readonly event: string;
  readonly data?: unknown;
}

export interface RealtimePublishOutput {
  readonly delivered: string;
}

export interface RealtimePurgeCacheInput {
  readonly op: "purgeCache";
  readonly tags?: ReadonlyArray<string>;
  readonly paths?: ReadonlyArray<string>;
}

export interface RealtimePurgeCacheOutput {
  readonly delivered: string;
  readonly purged: number;
}

export interface LogWriteInput {
  readonly op: "write";
  readonly level: string;
  readonly message: string;
  readonly fields?: unknown;
}

export interface LogWriteOutput {
  readonly accepted: boolean;
  readonly truncated: boolean;
}

export interface AppCallCallInput {
  readonly op: "call";
  readonly app: string;
  readonly export: string;
  readonly payload?: unknown;
}

export interface AppCallCallOutput {
  readonly result: unknown;
}

export interface AppCallRegistryInput {
  readonly op: "registry";
}

export interface AppCallRegistryOutputAppsItem {
  readonly app: string;
  readonly mount: string;
  readonly version: string;
  readonly menu: ReadonlyArray<unknown>;
  readonly permissions: ReadonlyArray<unknown>;
  readonly tools: ReadonlyArray<unknown>;
  readonly untrusted: boolean;
}

export interface AppCallRegistryOutput {
  readonly apps: ReadonlyArray<AppCallRegistryOutputAppsItem>;
  readonly untrusted: boolean;
  readonly permissionsNote: string;
  readonly trustNote: string;
}

export interface TelemetryCaptureErrorInput {
  readonly op: "captureError";
  readonly message: string;
  readonly type: string;
  readonly level?: string;
  readonly stack?: string;
  readonly fingerprint?: ReadonlyArray<string>;
  readonly tags?: unknown;
  readonly extra?: unknown;
}

export interface TelemetryCaptureErrorOutput {
  readonly id: string;
}

export interface TelemetryEventInput {
  readonly op: "event";
  readonly name: string;
  readonly properties?: unknown;
}

export interface TelemetryEventOutput {
}

export interface TelemetryMetricInput {
  readonly op: "metric";
  readonly name: string;
  readonly kind: string;
  readonly value: number;
  readonly tags?: unknown;
}

export interface TelemetryMetricOutput {
}
