import { pathOf, type RequestOptions, type Transport } from './http.js';
import type { ProjectInviteInfo, ProjectMemberInfo } from './projects-team.js';
import type { SdkResult } from './result.js';
import type { ApiKeyInfo } from './types.js';

export type PreviousOwnerRole = 'leave' | 'admin' | 'member' | 'viewer';

export type ProjectTransferState = 'pending' | 'accepting' | 'scheduled' | 'completed' | 'cancelled' | 'declined' | 'expired';

export interface ProjectTransferInfo {
  readonly id: string;
  readonly projectId: string;
  readonly projectName: string;
  readonly kind: 'user' | 'admin';
  readonly state: ProjectTransferState;
  readonly direction: 'incoming' | 'outgoing';
  readonly fromName: string;
  readonly toEmail: string;
  readonly previousOwnerRole: PreviousOwnerRole;
  readonly note?: string;
  readonly personal: boolean;
  readonly createdAt: string;
  readonly expiresAt: string;
  readonly acceptedAt?: string;
  readonly switchAt?: string;
  readonly switchedAt?: string;
  readonly endedAt?: string;
  readonly holdHours: number;
  readonly reschedules: number;
  readonly rescheduleReason?: string;
  readonly newName?: string;
  readonly fenceStart?: string;
  readonly laggingRegions: readonly string[];
  readonly caughtUpAt?: string;
}

export interface ProjectTransferList {
  readonly incoming: readonly ProjectTransferInfo[];
  readonly outgoing: readonly ProjectTransferInfo[];
}

export interface TransferBlocker {
  readonly code: string;
  readonly message: string;
  readonly resource?: string;
  readonly limit?: number;
  readonly used?: number;
  readonly after?: number;
}

export interface TransferWarning {
  readonly code: string;
  readonly message: string;
}

export interface TransferLimitRow {
  readonly resource: string;
  readonly label: string;
  readonly now: number;
  readonly after: number;
  readonly limit?: number;
}

export interface TransferFitReport {
  readonly fits: boolean;
  readonly planSlug: string;
  readonly planName: string;
  readonly monthlyPriceCents: number;
  readonly currency: string;
  readonly limits: readonly TransferLimitRow[];
  readonly blockers: readonly TransferBlocker[];
  readonly warnings: readonly TransferWarning[];
  readonly projectOperationsLast30Days: number;
  readonly expectedOperationsRestOfMonth: number;
  readonly endsPlanOverride: boolean;
  readonly planOverrideSlug?: string;
}

export interface TransferContents {
  readonly databases: number;
  readonly tenants: number;
  readonly buckets: number;
  readonly apps: number;
  readonly customDomains: number;
  readonly members: number;
  readonly pendingInvites: number;
  readonly pendingInvitesFromSender: number;
  readonly apiKeys: number;
  readonly apiKeysFromSender: number;
  readonly webhooks: number;
  readonly webhookHosts: number;
  readonly oAuthClients: number;
  readonly signInClients: number;
  readonly storageBytes: number;
  readonly usesContainers: boolean;
  readonly usesRegistry: boolean;
}

export interface TransferDetails {
  readonly members: readonly ProjectMemberInfo[];
  readonly invites: readonly ProjectInviteInfo[];
  readonly keys: readonly ApiKeyInfo[];
}

export interface ProjectTransferReview {
  readonly transfer: ProjectTransferInfo;
  readonly contents: TransferContents;
  readonly fit: TransferFitReport;
  readonly nameTaken: boolean;
  readonly suggestedName?: string;
  readonly holdHours: number;
  readonly details?: TransferDetails;
}

export interface ProjectTransferEnded {
  readonly cancelled: boolean;
  readonly transferId: string;
  readonly state: ProjectTransferState;
}

export interface TransferBlockState {
  readonly blocked: boolean;
}

export interface StartProjectTransferRequest {
  readonly projectId: string;
  readonly toEmail: string;
  readonly confirmName: string;
  readonly previousOwnerRole?: PreviousOwnerRole;
  readonly note?: string;
  readonly password?: string;
  readonly code?: string;
}

export interface AcceptProjectTransferRequest {
  readonly confirmName: string;
  readonly previousOwnerRole?: PreviousOwnerRole;
  readonly newName?: string;
  readonly password?: string;
  readonly code?: string;
}

export type InheritedAccessKind = 'api_key' | 'oauth_client' | 'webhook' | 'member' | 'invite';

export type InheritedAccessDecision = 'keep' | 'revoke' | 'revoke_later';

export interface InheritedAccessItem {
  readonly kind: InheritedAccessKind;
  readonly id: string;
  readonly name: string;
  readonly detail?: string;
  readonly createdAt?: string;
  readonly fromPreviousOwner: boolean;
  readonly decision?: InheritedAccessDecision;
  readonly revokeAt?: string;
}

export interface InheritedAccessInfo {
  readonly transferId: string;
  readonly projectId: string;
  readonly previousOwner: string;
  readonly switchedAt?: string;
  readonly items: readonly InheritedAccessItem[];
  readonly allReviewed: boolean;
}

export interface ReviewInheritedAccessRequest {
  readonly kind: InheritedAccessKind;
  readonly id: string;
  readonly decision: InheritedAccessDecision;
  readonly revokeAt?: string | Date;
}

const root = 'ownership-transfers';

export class ProjectTransfersClient {
  readonly #transport: Transport;

  constructor(transport: Transport) {
    this.#transport = transport;
  }

  start(request: StartProjectTransferRequest, options?: RequestOptions): Promise<SdkResult<ProjectTransferInfo>> {
    return this.#transport.json<ProjectTransferInfo>({ method: 'POST', path: pathOf(root), json: { ...request }, options });
  }

  list(options?: RequestOptions): Promise<SdkResult<ProjectTransferList>> {
    return this.#transport.json<ProjectTransferList>({ method: 'GET', path: pathOf(root), options });
  }

  get(transferId: string, options?: RequestOptions): Promise<SdkResult<ProjectTransferInfo>> {
    return this.#transport.json<ProjectTransferInfo>({ method: 'GET', path: pathOf(root, transferId), options });
  }

  review(transferId: string, options?: RequestOptions): Promise<SdkResult<ProjectTransferReview>> {
    return this.#transport.json<ProjectTransferReview>({ method: 'GET', path: pathOf(root, transferId, 'review'), options });
  }

  accept(transferId: string, request: AcceptProjectTransferRequest, options?: RequestOptions): Promise<SdkResult<ProjectTransferInfo>> {
    return this.#transport.json<ProjectTransferInfo>({ method: 'POST', path: pathOf(root, transferId, 'accept'), json: { ...request }, options });
  }

  decline(transferId: string, options?: RequestOptions): Promise<SdkResult<ProjectTransferEnded>> {
    return this.#transport.json<ProjectTransferEnded>({ method: 'POST', path: pathOf(root, transferId, 'decline'), options });
  }

  cancel(transferId: string, options?: RequestOptions): Promise<SdkResult<ProjectTransferEnded>> {
    return this.#transport.json<ProjectTransferEnded>({ method: 'POST', path: pathOf(root, transferId, 'cancel'), options });
  }

  cancelByLink(token: string, options?: RequestOptions): Promise<SdkResult<ProjectTransferEnded>> {
    return this.#transport.json<ProjectTransferEnded>({ method: 'POST', path: pathOf(root, 'cancel-link'), json: { token }, options });
  }

  blockByLink(token: string, options?: RequestOptions): Promise<SdkResult<TransferBlockState>> {
    return this.#transport.json<TransferBlockState>({ method: 'POST', path: pathOf(root, 'block-link'), json: { token }, options });
  }

  unblock(options?: RequestOptions): Promise<SdkResult<TransferBlockState>> {
    return this.#transport.json<TransferBlockState>({ method: 'DELETE', idempotent: true, path: pathOf(root, 'block'), options });
  }

  listInheritedAccess(transferId: string, options?: RequestOptions): Promise<SdkResult<InheritedAccessInfo>> {
    return this.#transport.json<InheritedAccessInfo>({ method: 'GET', path: pathOf(root, transferId, 'inherited-access'), options });
  }

  reviewInheritedAccess(transferId: string, request: ReviewInheritedAccessRequest, options?: RequestOptions): Promise<SdkResult<InheritedAccessInfo>> {
    const revokeAt = request.revokeAt instanceof Date ? request.revokeAt.toISOString() : request.revokeAt;
    return this.#transport.json<InheritedAccessInfo>({
      method: 'POST',
      path: pathOf(root, transferId, 'inherited-access'),
      json: { kind: request.kind, id: request.id, decision: request.decision, ...(revokeAt === undefined ? {} : { revokeAt }) },
      options,
    });
  }
}
