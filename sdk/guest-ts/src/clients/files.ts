import { callHost, callHostRaw, compactObject } from "../host.ts";
import { ok, type HostError, type Result } from "../result.ts";

export interface FileObject {
  readonly key: string;
  readonly sizeBytes: number;
  readonly sha256: string;
  readonly contentType: string;
  readonly etag: string;
  readonly updatedAt: string;
}

export interface FileGetResult {
  readonly meta: FileObject;
  readonly body: Uint8Array;
}

export interface FileListResult {
  readonly items: readonly FileObject[];
  readonly nextCursor?: string;
}

export interface FilePutOptions {
  readonly contentType?: string;
  readonly ifNoneMatch?: boolean | string;
}

export interface FileGetOptions {
  readonly offset?: number;
  readonly length?: number;
}

export interface FileListOptions {
  readonly prefix?: string;
  readonly limit?: number;
  readonly cursor?: string;
}

export interface BucketClient {
  put(key: string, body: Uint8Array, options?: FilePutOptions): Result<FileObject, HostError>;
  get(key: string, options?: FileGetOptions): Result<FileGetResult, HostError>;
  head(key: string): Result<FileObject | null, HostError>;
  list(options?: FileListOptions): Result<FileListResult, HostError>;
  delete(key: string): Result<{ readonly deleted: boolean }, HostError>;
}

export interface FilesClient {
  bucket(binding: string): BucketClient;
}

export function createFilesClient(): FilesClient {
  return {
    bucket(binding: string): BucketClient {
      return {
        put(key, body, options) {
          return callHost<FileObject>(
            "ts_files",
            compactObject({
              op: "put",
              bucket: binding,
              key,
              contentType: options?.contentType,
              ifNoneMatch: options?.ifNoneMatch,
            }),
            body,
          );
        },
        get(key, options) {
          const response = callHostRaw<FileObject>(
            "ts_files",
            compactObject({
              op: "get",
              bucket: binding,
              key,
              offset: options?.offset,
              length: options?.length,
            }),
          );
          if (!response.ok) {
            return response;
          }
          return ok({ meta: response.data.result, body: response.data.body });
        },
        head(key) {
          return callHost<FileObject | null>(
            "ts_files",
            { op: "head", bucket: binding, key },
          );
        },
        list(options) {
          return callHost<FileListResult>(
            "ts_files",
            compactObject({
              op: "list",
              bucket: binding,
              prefix: options?.prefix,
              limit: options?.limit,
              cursor: options?.cursor,
            }),
          );
        },
        delete(key) {
          return callHost<{ readonly deleted: boolean }>(
            "ts_files",
            { op: "delete", bucket: binding, key },
          );
        },
      };
    },
  };
}
