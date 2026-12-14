import { pathOf, type RequestOptions, type Transport } from './http.js';
import { pageQuery, unwrapPage, type PageOptions } from './pagination.js';
import type { SdkResult } from './result.js';
import type { DeletedResponse } from './types.js';
import type { Page } from './types-account.js';

export type ProjectRole = 'owner' | 'admin' | 'member' | 'viewer';

export type AssignableProjectRole = Exclude<ProjectRole, 'owner'>;

export interface ProjectMemberInfo {
  readonly userId: string;
  readonly email: string;
  readonly name: string;
  readonly role: ProjectRole;
  readonly joinedAt: string;
  readonly invitedBy?: string;
}

export interface ProjectInviteInfo {
  readonly id: string;
  readonly projectId: string;
  readonly email: string;
  readonly role: AssignableProjectRole;
  readonly invitedBy: string;
  readonly expiresAt: string;
  readonly createdAt: string;
}

export interface ProjectMembersResponse {
  readonly members: readonly ProjectMemberInfo[];
  readonly invites: readonly ProjectInviteInfo[];
}

export interface CreatedProjectInviteResponse {
  readonly invite: ProjectInviteInfo;
  readonly token: string;
  readonly acceptUrl: string;
}

export interface AcceptedProjectInviteResponse {
  readonly projectId: string;
  readonly role: AssignableProjectRole;
}

export interface ProjectInvitePreview {
  readonly projectName: string;
  readonly role: AssignableProjectRole;
  readonly expiresAt: string;
}

export interface ProjectMemberRoleResponse {
  readonly projectId: string;
  readonly userId: string;
  readonly role: AssignableProjectRole;
}

export interface AuditLogEntry {
  readonly id: string;
  readonly projectId: string;
  readonly actorType: 'user' | 'api_key' | 'system';
  readonly actorId: string;
  readonly actorLabel: string;
  readonly action: string;
  readonly targetType: string;
  readonly targetId: string;
  readonly createdAt: string;
  readonly metadata?: Readonly<Record<string, string>>;
  readonly ipAddress?: string;
}

export interface MemberCreatedCredentials {
  readonly apiKeys: number;
  readonly webhooks: number;
  readonly oauthClients: number;
}

export interface MemberRevokedCredentials {
  readonly apiKeys: number;
  readonly webhooks: number;
  readonly oauthClients: number;
}

export interface MemberCredentialEntry {
  readonly kind: string;
  readonly id: string;
  readonly name: string;
}

export interface RemovedMemberResponse {
  readonly removed: boolean;
  readonly userId: string;
  readonly createdCredentials: MemberCreatedCredentials;
  readonly revokedCredentials: MemberRevokedCredentials;
  readonly revoked: readonly MemberCredentialEntry[];
  readonly kept: readonly MemberCredentialEntry[];
}

export interface RemoveMemberOptions extends RequestOptions {
  readonly revokeCreated?: boolean;
}

export interface ListAuditLogsOptions extends PageOptions {
  readonly action?: string;
}

export function listMembers(transport: Transport, projectId: string, options?: RequestOptions): Promise<SdkResult<ProjectMembersResponse>> {
  return transport.json<ProjectMembersResponse>({ method: 'GET', path: pathOf('projects', projectId, 'members'), options });
}

export function inviteMember(
  transport: Transport,
  projectId: string,
  email: string,
  role: AssignableProjectRole,
  options?: RequestOptions,
): Promise<SdkResult<CreatedProjectInviteResponse>> {
  return transport.json<CreatedProjectInviteResponse>({
    method: 'POST',
    path: pathOf('projects', projectId, 'members', 'invite'),
    json: { email, role },
    options,
  });
}

export function acceptInvite(transport: Transport, token: string, options?: RequestOptions): Promise<SdkResult<AcceptedProjectInviteResponse>> {
  return transport.json<AcceptedProjectInviteResponse>({ method: 'POST', path: pathOf('projects', 'invites', 'accept'), json: { token }, options });
}

export function previewInvite(transport: Transport, token: string, options?: RequestOptions): Promise<SdkResult<ProjectInvitePreview>> {
  return transport.json<ProjectInvitePreview>({ method: 'POST', idempotent: true, path: pathOf('projects', 'invites', 'preview'), json: { token }, options });
}

export function previewRemoveMember(transport: Transport, projectId: string, userId: string, options?: RequestOptions): Promise<SdkResult<RemovedMemberResponse>> {
  return transport.json<RemovedMemberResponse>({ method: 'GET', path: pathOf('projects', projectId, 'members', userId, 'removal-preview'), options });
}

export function updateMemberRole(
  transport: Transport,
  projectId: string,
  userId: string,
  role: AssignableProjectRole,
  options?: RequestOptions,
): Promise<SdkResult<ProjectMemberRoleResponse>> {
  return transport.json<ProjectMemberRoleResponse>({
    method: 'PATCH',
    path: pathOf('projects', projectId, 'members', userId),
    json: { role },
    options,
  });
}

export function removeMember(
  transport: Transport,
  projectId: string,
  userId: string,
  options?: RemoveMemberOptions,
): Promise<SdkResult<RemovedMemberResponse>> {
  return transport.json<RemovedMemberResponse>({
    method: 'DELETE', idempotent: true,
    path: pathOf('projects', projectId, 'members', userId),
    query: options?.revokeCreated === true ? { revokeCreated: 'true' } : undefined,
    options,
  });
}

export function revokeInvite(transport: Transport, projectId: string, inviteId: string, options?: RequestOptions): Promise<SdkResult<DeletedResponse>> {
  return transport.json<DeletedResponse>({ method: 'DELETE', idempotent: true, path: pathOf('projects', projectId, 'invites', inviteId), options });
}

export function listAuditLogs(transport: Transport, projectId: string, options?: ListAuditLogsOptions): Promise<SdkResult<Page<AuditLogEntry>>> {
  return transport
    .json<unknown>({
      method: 'GET',
      path: pathOf('projects', projectId, 'audit'),
      query: { ...pageQuery(options), action: options?.action === undefined || options.action === '' ? undefined : options.action },
      options,
    })
    .then((result) => unwrapPage<AuditLogEntry>(result));
}
