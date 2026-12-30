export interface TelemetrySpanInput {
  readonly op: "span";
  readonly name: string;
  readonly startAgoUs: number;
  readonly durationUs: number;
  readonly parent?: string;
  readonly attributes?: unknown;
}

export interface TelemetrySpanOutput {
  readonly accepted: boolean;
}

export interface ExportHandleInputUploadsItem {
  readonly field: string;
  readonly fileName: string;
  readonly key: string;
  readonly bucket: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
}

export interface ExportHandleInputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface ExportHandleInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportHandleInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportHandleInput {
  readonly id: string;
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly headers: ReadonlyArray<ReadonlyArray<string>>;
  readonly cookies: unknown;
  readonly host: string;
  readonly scheme: string;
  readonly mount: string;
  readonly ip: string;
  readonly app: string;
  readonly version: string;
  readonly uploads: ReadonlyArray<ExportHandleInputUploadsItem>;
  readonly fields: unknown;
  readonly time: string;
  readonly sharedAssets: unknown;
  readonly user?: ExportHandleInputUserValue | null;
  readonly tenant?: ExportHandleInputTenantValue | null;
  readonly instance?: ExportHandleInputInstance;
}

export interface ExportHandleOutputCookiesItem {
  readonly name: string;
  readonly value: string;
  readonly path?: string;
  readonly domain?: string;
  readonly maxAge?: number;
  readonly httpOnly?: boolean;
  readonly secure?: boolean;
  readonly sameSite?: string;
}

export interface ExportHandleOutput {
  readonly status: number;
  readonly headers?: ReadonlyArray<ReadonlyArray<string>>;
  readonly cookies?: ReadonlyArray<ExportHandleOutputCookiesItem>;
  readonly directive?: unknown;
}

export interface ExportBeforeUploadInputUploadsItem {
  readonly field: string;
  readonly fileName: string;
  readonly key: string;
  readonly bucket: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
}

export interface ExportBeforeUploadInputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface ExportBeforeUploadInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportBeforeUploadInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportBeforeUploadInput {
  readonly id: string;
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly headers: ReadonlyArray<ReadonlyArray<string>>;
  readonly cookies: unknown;
  readonly host: string;
  readonly scheme: string;
  readonly mount: string;
  readonly ip: string;
  readonly app: string;
  readonly version: string;
  readonly uploads: ReadonlyArray<ExportBeforeUploadInputUploadsItem>;
  readonly fields: unknown;
  readonly time: string;
  readonly sharedAssets: unknown;
  readonly user?: ExportBeforeUploadInputUserValue | null;
  readonly tenant?: ExportBeforeUploadInputTenantValue | null;
  readonly instance?: ExportBeforeUploadInputInstance;
}

export interface ExportBeforeUploadOutputCookiesItem {
  readonly name: string;
  readonly value: string;
  readonly path?: string;
  readonly domain?: string;
  readonly maxAge?: number;
  readonly httpOnly?: boolean;
  readonly secure?: boolean;
  readonly sameSite?: string;
}

export interface ExportBeforeUploadOutput {
  readonly status: number;
  readonly headers?: ReadonlyArray<ReadonlyArray<string>>;
  readonly cookies?: ReadonlyArray<ExportBeforeUploadOutputCookiesItem>;
  readonly directive?: unknown;
}

export interface ExportOnWsConnectInputUploadsItem {
  readonly field: string;
  readonly fileName: string;
  readonly key: string;
  readonly bucket: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
}

export interface ExportOnWsConnectInputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface ExportOnWsConnectInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportOnWsConnectInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportOnWsConnectInput {
  readonly id: string;
  readonly method: string;
  readonly path: string;
  readonly query: string;
  readonly headers: ReadonlyArray<ReadonlyArray<string>>;
  readonly cookies: unknown;
  readonly host: string;
  readonly scheme: string;
  readonly mount: string;
  readonly ip: string;
  readonly app: string;
  readonly version: string;
  readonly uploads: ReadonlyArray<ExportOnWsConnectInputUploadsItem>;
  readonly fields: unknown;
  readonly time: string;
  readonly sharedAssets: unknown;
  readonly user?: ExportOnWsConnectInputUserValue | null;
  readonly tenant?: ExportOnWsConnectInputTenantValue | null;
  readonly instance?: ExportOnWsConnectInputInstance;
}

export interface ExportOnWsConnectOutputCookiesItem {
  readonly name: string;
  readonly value: string;
  readonly path?: string;
  readonly domain?: string;
  readonly maxAge?: number;
  readonly httpOnly?: boolean;
  readonly secure?: boolean;
  readonly sameSite?: string;
}

export interface ExportOnWsConnectOutput {
  readonly status: number;
  readonly headers?: ReadonlyArray<ReadonlyArray<string>>;
  readonly cookies?: ReadonlyArray<ExportOnWsConnectOutputCookiesItem>;
  readonly directive?: unknown;
}

export interface ExportOnWsMessageInputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface ExportOnWsMessageInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportOnWsMessageInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportOnWsMessageInput {
  readonly connection: string;
  readonly rooms: ReadonlyArray<string>;
  readonly state?: unknown;
  readonly binary: boolean;
  readonly user?: ExportOnWsMessageInputUserValue | null;
  readonly tenant?: ExportOnWsMessageInputTenantValue | null;
  readonly instance?: ExportOnWsMessageInputInstance;
}

export interface ExportOnWsMessageOutput {
  readonly actions: ReadonlyArray<unknown>;
  readonly state?: unknown;
  readonly parts?: ReadonlyArray<number>;
}

export interface ExportOnWsCloseInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportOnWsCloseInput {
  readonly connection: string;
  readonly rooms: ReadonlyArray<string>;
  readonly state?: unknown;
  readonly code: number;
  readonly instance?: ExportOnWsCloseInputInstance;
}

export interface ExportOnWsCloseOutput {
  readonly actions?: ReadonlyArray<unknown>;
  readonly state?: unknown;
  readonly parts?: ReadonlyArray<number>;
}

export interface ExportRenderInputChangesItem {
  readonly database: string;
  readonly collection: string;
  readonly id: string;
  readonly op: string;
}

export interface ExportRenderInputMessage {
  readonly event: string;
  readonly data?: unknown;
}

export interface ExportRenderInputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface ExportRenderInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportRenderInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportRenderInput {
  readonly event: string;
  readonly changes?: ReadonlyArray<ExportRenderInputChangesItem>;
  readonly message?: ExportRenderInputMessage;
  readonly state?: unknown;
  readonly path: string;
  readonly query: string;
  readonly version: string;
  readonly user?: ExportRenderInputUserValue | null;
  readonly tenant?: ExportRenderInputTenantValue | null;
  readonly instance?: ExportRenderInputInstance;
  readonly room?: string;
}

export interface ExportRenderOutput {
  readonly events: ReadonlyArray<unknown>;
  readonly state?: unknown;
}

export interface ExportTransformInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportTransformInput {
  readonly event: string;
  readonly data: string;
  readonly index: number;
  readonly state?: unknown;
  readonly instance?: ExportTransformInputInstance;
}

export interface ExportTransformOutput {
  readonly events: ReadonlyArray<unknown>;
  readonly state?: unknown;
  readonly done?: boolean;
}

export interface ExportOnQueueMessageInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportOnQueueMessageInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportOnQueueMessageInput {
  readonly queue: string;
  readonly id: string;
  readonly attempt: number;
  readonly payload: unknown;
  readonly instance?: ExportOnQueueMessageInputInstance;
  readonly tenant?: ExportOnQueueMessageInputTenantValue | null;
}

export interface ExportOnQueueMessageOutput {
  readonly ok?: boolean;
}

export interface ExportOnJobInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportOnJobInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportOnJobInput {
  readonly id: string;
  readonly export: string;
  readonly attempt: number;
  readonly payload: unknown;
  readonly dueAt: string;
  readonly instance?: ExportOnJobInputInstance;
  readonly tenant?: ExportOnJobInputTenantValue | null;
}

export interface ExportOnJobOutput {
  readonly ok?: boolean;
}

export interface ExportOnCronInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportOnCronInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportOnCronInput {
  readonly name: string;
  readonly scheduledAt: string;
  readonly attempt: number;
  readonly tenant?: ExportOnCronInputTenantValue | null;
  readonly instance?: ExportOnCronInputInstance;
}

export interface ExportOnCronOutput {
  readonly ok?: boolean;
}

export interface ExportOnStartInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportOnStartInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportOnStartInput {
  readonly tenant?: ExportOnStartInputTenantValue | null;
  readonly version: string;
  readonly instance: ExportOnStartInputInstance;
}

export interface ExportOnStartOutput {
  readonly ok?: boolean;
}

export interface ExportOnStopInput {
  readonly reason: string;
}

export interface ExportOnStopOutput {
  readonly ok?: boolean;
}

export interface ExportPaymentQuoteInputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface ExportPaymentQuoteInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportPaymentQuoteInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportPaymentQuoteInput {
  readonly reference: string;
  readonly page: string;
  readonly user?: ExportPaymentQuoteInputUserValue | null;
  readonly tenant?: ExportPaymentQuoteInputTenantValue | null;
  readonly instance?: ExportPaymentQuoteInputInstance;
}

export interface ExportPaymentQuoteOutput {
  readonly reference: string;
  readonly amount: number;
  readonly currency: string;
  readonly title: string;
  readonly language?: string;
  readonly status?: 200;
}

export interface ExportPaymentConfirmInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportPaymentConfirmInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportPaymentConfirmInput {
  readonly reference: string;
  readonly receipt: string;
  readonly amount: number;
  readonly currency: string;
  readonly mode: string;
  readonly userId: string;
  readonly page: string;
  readonly invocationId: string;
  readonly instance?: ExportPaymentConfirmInputInstance;
  readonly tenant?: ExportPaymentConfirmInputTenantValue | null;
}

export interface ExportPaymentConfirmOutput {
  readonly status: number;
  readonly reference?: string;
  readonly receipt?: string;
  readonly amount?: number;
  readonly currency?: string;
}

export interface ExportDescribeManifestInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportDescribeManifestInput {
  readonly instance?: ExportDescribeManifestInputInstance;
}

export interface ExportDescribeManifestOutput {
  readonly menu?: ReadonlyArray<unknown>;
  readonly permissions?: ReadonlyArray<unknown>;
  readonly tools?: ReadonlyArray<unknown>;
}
