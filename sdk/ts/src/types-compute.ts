export interface AppDatabase {
  readonly name: string;
  readonly id: string;
  readonly readOnly: boolean;
}

export interface AppPlacement {
  readonly regions: readonly string[];
  readonly primaryRegion: string;
}

export interface AppRelease {
  readonly version: string;
  readonly createdAt: string;
  readonly bytes: number;
  readonly database?: AppDatabase | null;
  readonly placement?: AppPlacement | null;
}

export interface HostedAppInfo {
  readonly projectId: string;
  readonly name: string;
  readonly url: string;
  readonly version: string;
  readonly updatedAt: string;
  readonly releases: readonly AppRelease[];
}

export interface HostedAppList {
  readonly items: readonly HostedAppInfo[];
}

export interface DeployAppRequest {
  readonly component: Uint8Array;
  readonly expectedVersion?: string | null;
  readonly database?: string | null;
  readonly readOnly?: boolean;
  readonly createOnly?: boolean;
  readonly placement?: AppPlacement | null;
}

export interface RollbackAppRequest {
  readonly version?: string | null;
  readonly expectedVersion?: string | null;
}

export interface InvokeAppRequest {
  readonly path: string;
  readonly body: string;
  readonly expectedVersion?: string | null;
}

export interface InvokeAppResponse {
  readonly status: number;
  readonly body: string;
  readonly format: string;
  readonly version: string;
}

export interface DeletedAppResponse {
  readonly id: string;
}

export interface StackService {
  readonly name: string;
  readonly image: string;
  readonly port?: number | null;
  readonly readyPath?: string | null;
  readonly command?: readonly string[] | null;
  readonly environment?: Readonly<Record<string, string>> | null;
  readonly secrets?: Readonly<Record<string, string>> | null;
  readonly dependsOn?: readonly string[] | null;
  readonly volumes?: readonly string[] | null;
  readonly cpuMilli?: number;
  readonly memoryMiB?: number;
  readonly user?: string | null;
}

export interface StackSpec {
  readonly name: string;
  readonly regions: readonly string[];
  readonly services: readonly StackService[];
  readonly replicas?: number;
}

export interface DeployStackRequest {
  readonly spec: StackSpec;
  readonly expectedVersion?: string | null;
  readonly createOnly?: boolean;
}

export interface RollbackStackRequest {
  readonly version?: string | null;
  readonly expectedVersion?: string | null;
}

export type StackStatus = 'deploying' | 'ready' | 'degraded' | 'failed' | 'stopping';

export interface StackRegion {
  readonly region: string;
  readonly desired: number;
  readonly ready: number;
  readonly status: StackStatus | (string & {});
}

export interface StackRelease {
  readonly version: string;
  readonly createdAt: string;
  readonly services: readonly string[];
  readonly replicas: number;
  readonly stateful: boolean;
}

export interface StackUsage {
  readonly cpuMilli: number;
  readonly memoryMiB: number;
  readonly cpuMilliSeconds: number;
  readonly memoryMiBSeconds: number;
}

export interface StackInfo {
  readonly projectId: string;
  readonly name: string;
  readonly url: string;
  readonly version: string;
  readonly status: StackStatus | (string & {});
  readonly updatedAt: string;
  readonly regions: readonly StackRegion[];
  readonly releases: readonly StackRelease[];
  readonly usage: StackUsage;
  readonly activeVersion?: string | null;
  readonly aliases?: readonly string[] | null;
  readonly error?: string | null;
}

export interface StackList {
  readonly items: readonly StackInfo[];
}
