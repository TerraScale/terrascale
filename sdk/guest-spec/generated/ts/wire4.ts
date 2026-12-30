export interface ExportHandleToolInputCaller {
  readonly app: string;
}

export interface ExportHandleToolInputUserValue {
  readonly id: string;
  readonly email?: string;
}

export interface ExportHandleToolInputTenantValue {
  readonly id: string;
  readonly externalId: string;
  readonly slug?: string | null;
}

export interface ExportHandleToolInputInstance {
  readonly id: string;
  readonly calls?: number;
  readonly startedAt?: string;
  readonly key?: string;
}

export interface ExportHandleToolInput {
  readonly payload: unknown;
  readonly caller: ExportHandleToolInputCaller;
  readonly user?: ExportHandleToolInputUserValue | null;
  readonly tenant?: ExportHandleToolInputTenantValue | null;
  readonly instance?: ExportHandleToolInputInstance;
}

export interface ExportHandleToolOutput {
  readonly result: unknown;
}
