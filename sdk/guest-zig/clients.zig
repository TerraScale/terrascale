const std = @import("std");
const ts = @import("terrascale.zig");
extern "terrascale" fn ts_db(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_files(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_queues(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_jobs(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_auth(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_secrets(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_http_fetch(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_crypto(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_realtime(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_log(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_app_call(ptr: [*]const u8, len: usize) usize;
extern "terrascale" fn ts_telemetry(ptr: [*]const u8, len: usize) usize;
pub const HostError = error{InvalidRequest,NotFound,Conflict,PreconditionFailed,Forbidden,LimitExceeded,QuotaExceeded,Unavailable,WrongRegion,Timeout,BlockedAddress,UpstreamFailed,Internal,UnknownHostError};
pub fn hostError(code: []const u8) HostError {
    if (std.mem.eql(u8, code, "invalid_request")) return error.InvalidRequest;
    if (std.mem.eql(u8, code, "not_found")) return error.NotFound;
    if (std.mem.eql(u8, code, "conflict")) return error.Conflict;
    if (std.mem.eql(u8, code, "precondition_failed")) return error.PreconditionFailed;
    if (std.mem.eql(u8, code, "forbidden")) return error.Forbidden;
    if (std.mem.eql(u8, code, "limit_exceeded")) return error.LimitExceeded;
    if (std.mem.eql(u8, code, "quota_exceeded")) return error.QuotaExceeded;
    if (std.mem.eql(u8, code, "unavailable")) return error.Unavailable;
    if (std.mem.eql(u8, code, "wrong_region")) return error.WrongRegion;
    if (std.mem.eql(u8, code, "timeout")) return error.Timeout;
    if (std.mem.eql(u8, code, "blocked_address")) return error.BlockedAddress;
    if (std.mem.eql(u8, code, "upstream_failed")) return error.UpstreamFailed;
    if (std.mem.eql(u8, code, "internal")) return error.Internal;
    return error.UnknownHostError;
}
pub fn raw(ctx: *ts.Context, module: []const u8, args: std.json.Value, body: []const u8) !ts.Result(std.json.Value) {
    if (std.mem.eql(u8, module, "ts_db")) return ctx.call(std.json.Value, ts_db, args, body);
    if (std.mem.eql(u8, module, "ts_files")) return ctx.call(std.json.Value, ts_files, args, body);
    if (std.mem.eql(u8, module, "ts_queues")) return ctx.call(std.json.Value, ts_queues, args, body);
    if (std.mem.eql(u8, module, "ts_jobs")) return ctx.call(std.json.Value, ts_jobs, args, body);
    if (std.mem.eql(u8, module, "ts_auth")) return ctx.call(std.json.Value, ts_auth, args, body);
    if (std.mem.eql(u8, module, "ts_secrets")) return ctx.call(std.json.Value, ts_secrets, args, body);
    if (std.mem.eql(u8, module, "ts_http_fetch")) return ctx.call(std.json.Value, ts_http_fetch, args, body);
    if (std.mem.eql(u8, module, "ts_crypto")) return ctx.call(std.json.Value, ts_crypto, args, body);
    if (std.mem.eql(u8, module, "ts_realtime")) return ctx.call(std.json.Value, ts_realtime, args, body);
    if (std.mem.eql(u8, module, "ts_log")) return ctx.call(std.json.Value, ts_log, args, body);
    if (std.mem.eql(u8, module, "ts_app_call")) return ctx.call(std.json.Value, ts_app_call, args, body);
    if (std.mem.eql(u8, module, "ts_telemetry")) return ctx.call(std.json.Value, ts_telemetry, args, body);
    return error.UnknownModule;
}
pub const DbInsertArgs = struct { @"op": []const u8 = "insert", @"database": ?[]const u8 = null, @"collection": []const u8, @"id": ?[]const u8 = null, @"data": std.json.Value, };
pub const DbInsertValue = struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, };
pub fn dbInsert(ctx: *ts.Context, args: DbInsertArgs) !ts.Result(DbInsertValue) { return ctx.call(DbInsertValue, ts_db, args, ""); }
pub const DbGetArgs = struct { @"op": []const u8 = "get", @"database": ?[]const u8 = null, @"collection": []const u8, @"id": []const u8, @"select": ?[]const []const u8 = null, @"include": ?[]const std.json.Value = null, };
pub const DbGetValue = struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, };
pub fn dbGet(ctx: *ts.Context, args: DbGetArgs) !ts.Result(DbGetValue) { return ctx.call(DbGetValue, ts_db, args, ""); }
pub const DbGetManyArgs = struct { @"op": []const u8 = "getMany", @"database": ?[]const u8 = null, @"collection": []const u8, @"ids": []const []const u8, @"select": ?[]const []const u8 = null, @"include": ?[]const std.json.Value = null, };
pub const DbGetManyValue = []const ?struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, };
pub fn dbGetMany(ctx: *ts.Context, args: DbGetManyArgs) !ts.Result(DbGetManyValue) { return ctx.call(DbGetManyValue, ts_db, args, ""); }
pub const DbQueryArgs = struct { @"op": []const u8 = "query", @"database": ?[]const u8 = null, @"collection": []const u8, @"select": ?[]const []const u8 = null, @"include": ?[]const std.json.Value = null, @"where": ?std.json.Value = null, @"sort": ?[]const struct { @"field": []const u8, @"direction": ?[]const u8 = null, } = null, @"limit": ?i64 = null, @"offset": ?i64 = null, @"cursor": ?[]const u8 = null, @"total": ?bool = null, @"includeTotal": ?bool = null, };
pub const DbQueryValue = struct { @"items": []const struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, }, @"total": ?i64 = null, @"limit": i64, @"offset": i64, @"nextCursor": ?[]const u8 = null, };
pub fn dbQuery(ctx: *ts.Context, args: DbQueryArgs) !ts.Result(DbQueryValue) { return ctx.call(DbQueryValue, ts_db, args, ""); }
pub const DbSearchArgs = struct { @"op": []const u8 = "search", @"database": ?[]const u8 = null, @"collection": []const u8, @"query": []const u8, @"select": ?[]const []const u8 = null, @"include": ?[]const std.json.Value = null, @"where": ?std.json.Value = null, @"limit": ?i64 = null, @"offset": ?i64 = null, @"includeTotal": ?bool = null, };
pub const DbSearchValue = struct { @"items": []const struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, }, @"total": ?i64 = null, @"limit": i64, @"offset": i64, @"nextCursor": ?[]const u8 = null, };
pub fn dbSearch(ctx: *ts.Context, args: DbSearchArgs) !ts.Result(DbSearchValue) { return ctx.call(DbSearchValue, ts_db, args, ""); }
pub const DbAggregateArgs = struct { @"op": []const u8 = "aggregate", @"database": ?[]const u8 = null, @"collection": []const u8, @"where": ?std.json.Value = null, @"groupBy": ?[]const std.json.Value = null, @"metrics": ?[]const struct { @"function": []const u8, @"field": ?[]const u8 = null, @"expr": ?std.json.Value = null, @"as": []const u8, } = null, @"explain": ?bool = null, @"numbers": ?[]const u8 = null, @"having": ?std.json.Value = null, @"sort": ?[]const struct { @"field": []const u8, @"direction": ?[]const u8 = null, } = null, @"limit": ?i64 = null, @"cursor": ?[]const u8 = null, };
pub const DbAggregateValue = struct { @"rows": []const std.json.Value, @"plan": ?std.json.Value = null, @"nextCursor": ?[]const u8 = null, };
pub fn dbAggregate(ctx: *ts.Context, args: DbAggregateArgs) !ts.Result(DbAggregateValue) { return ctx.call(DbAggregateValue, ts_db, args, ""); }
pub const DbVectorSearchArgs = struct { @"op": []const u8 = "vectorSearch", @"database": ?[]const u8 = null, @"collection": []const u8, @"field": []const u8, @"vector": []const f64, @"where": ?std.json.Value = null, @"limit": ?i64 = null, };
pub const DbVectorSearchValue = struct { @"items": []const struct { @"id": []const u8, @"score": f64, }, };
pub fn dbVectorSearch(ctx: *ts.Context, args: DbVectorSearchArgs) !ts.Result(DbVectorSearchValue) { return ctx.call(DbVectorSearchValue, ts_db, args, ""); }
pub const DbUpdateArgs = struct { @"op": []const u8 = "update", @"database": ?[]const u8 = null, @"collection": []const u8, @"id": []const u8, @"data": std.json.Value, @"replace": ?bool = null, @"expectedUpdatedAt": ?[]const u8 = null, };
pub const DbUpdateValue = struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, };
pub fn dbUpdate(ctx: *ts.Context, args: DbUpdateArgs) !ts.Result(DbUpdateValue) { return ctx.call(DbUpdateValue, ts_db, args, ""); }
pub const DbUpsertArgs = struct { @"op": []const u8 = "upsert", @"database": ?[]const u8 = null, @"collection": []const u8, @"id": []const u8, @"data": std.json.Value, @"expectedUpdatedAt": ?[]const u8 = null, };
pub const DbUpsertValue = struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, };
pub fn dbUpsert(ctx: *ts.Context, args: DbUpsertArgs) !ts.Result(DbUpsertValue) { return ctx.call(DbUpsertValue, ts_db, args, ""); }
pub const DbDeleteArgs = struct { @"op": []const u8 = "delete", @"database": ?[]const u8 = null, @"collection": []const u8, @"id": []const u8, @"expectedUpdatedAt": ?[]const u8 = null, };
pub const DbDeleteValue = struct { @"deleted": bool, };
pub fn dbDelete(ctx: *ts.Context, args: DbDeleteArgs) !ts.Result(DbDeleteValue) { return ctx.call(DbDeleteValue, ts_db, args, ""); }
pub const DbBulkInsertArgs = struct { @"op": []const u8 = "bulkInsert", @"database": ?[]const u8 = null, @"collection": []const u8, @"items": []const std.json.Value, };
pub const DbBulkInsertValue = struct { @"count": i64, @"ids": []const []const u8, };
pub fn dbBulkInsert(ctx: *ts.Context, args: DbBulkInsertArgs) !ts.Result(DbBulkInsertValue) { return ctx.call(DbBulkInsertValue, ts_db, args, ""); }
pub const DbBulkUpdateArgs = struct { @"op": []const u8 = "bulkUpdate", @"database": ?[]const u8 = null, @"collection": []const u8, @"where": std.json.Value, @"data": std.json.Value, };
pub const DbBulkUpdateValue = struct { @"count": i64, };
pub fn dbBulkUpdate(ctx: *ts.Context, args: DbBulkUpdateArgs) !ts.Result(DbBulkUpdateValue) { return ctx.call(DbBulkUpdateValue, ts_db, args, ""); }
pub const DbBulkDeleteArgs = struct { @"op": []const u8 = "bulkDelete", @"database": ?[]const u8 = null, @"collection": []const u8, @"where": std.json.Value, };
pub const DbBulkDeleteValue = struct { @"count": i64, };
pub fn dbBulkDelete(ctx: *ts.Context, args: DbBulkDeleteArgs) !ts.Result(DbBulkDeleteValue) { return ctx.call(DbBulkDeleteValue, ts_db, args, ""); }
pub const DbTransactionArgs = struct { @"op": []const u8 = "transaction", @"database": ?[]const u8 = null, @"operations": []const struct { @"op": []const u8, @"collection": []const u8, @"id": ?[]const u8 = null, @"data": ?std.json.Value = null, @"expectedUpdatedAt": ?[]const u8 = null, @"ifUpdatedAt": ?[]const u8 = null, @"ifExists": ?bool = null, }, @"returnDocuments": ?bool = null, };
pub const DbTransactionValue = struct { @"results": []const struct { @"op": []const u8, @"collection": []const u8, @"id": []const u8, @"missing": ?bool = null, @"updatedAt": ?[]const u8 = null, @"document": ?struct { @"id": []const u8, @"createdAt": []const u8, @"updatedAt": []const u8, @"data": std.json.Value, } = null, }, };
pub fn dbTransaction(ctx: *ts.Context, args: DbTransactionArgs) !ts.Result(DbTransactionValue) { return ctx.call(DbTransactionValue, ts_db, args, ""); }
pub const DbTenantArgs = struct { @"op": []const u8 = "tenant", @"database": ?[]const u8 = null, @"externalId": ?[]const u8 = null, };
pub const DbTenantValue = struct { @"tenantId": []const u8, @"externalId": []const u8, @"database": []const u8, };
pub fn dbTenant(ctx: *ts.Context, args: DbTenantArgs) !ts.Result(DbTenantValue) { return ctx.call(DbTenantValue, ts_db, args, ""); }
pub const FilesPutArgs = struct { @"op": []const u8 = "put", @"bucket": []const u8, @"key": []const u8, @"contentType": ?[]const u8 = null, @"ifNoneMatch": ?std.json.Value = null, };
pub const FilesPutValue = struct { @"key": []const u8, @"sizeBytes": i64, @"sha256": []const u8, @"contentType": []const u8, @"etag": []const u8, @"updatedAt": []const u8, };
pub fn filesPut(ctx: *ts.Context, args: FilesPutArgs, body: []const u8) !ts.Result(FilesPutValue) { return ctx.call(FilesPutValue, ts_files, args, body); }
pub const FilesGetArgs = struct { @"op": []const u8 = "get", @"bucket": []const u8, @"key": []const u8, @"offset": ?i64 = null, @"length": ?i64 = null, };
pub const FilesGetValue = struct { @"key": []const u8, @"sizeBytes": i64, @"sha256": []const u8, @"contentType": []const u8, @"etag": []const u8, @"updatedAt": []const u8, };
pub fn filesGet(ctx: *ts.Context, args: FilesGetArgs) !ts.Result(FilesGetValue) { return ctx.call(FilesGetValue, ts_files, args, ""); }
pub const FilesHeadArgs = struct { @"op": []const u8 = "head", @"bucket": []const u8, @"key": []const u8, };
pub const FilesHeadValue = struct { @"key": []const u8, @"sizeBytes": i64, @"sha256": []const u8, @"contentType": []const u8, @"etag": []const u8, @"updatedAt": []const u8, };
pub fn filesHead(ctx: *ts.Context, args: FilesHeadArgs) !ts.Result(FilesHeadValue) { return ctx.call(FilesHeadValue, ts_files, args, ""); }
pub const FilesListArgs = struct { @"op": []const u8 = "list", @"bucket": []const u8, @"prefix": ?[]const u8 = null, @"limit": ?i64 = null, @"cursor": ?[]const u8 = null, };
pub const FilesListValue = struct { @"items": []const struct { @"key": []const u8, @"sizeBytes": i64, @"sha256": []const u8, @"contentType": []const u8, @"etag": []const u8, @"updatedAt": []const u8, }, @"nextCursor": ?[]const u8 = null, };
pub fn filesList(ctx: *ts.Context, args: FilesListArgs) !ts.Result(FilesListValue) { return ctx.call(FilesListValue, ts_files, args, ""); }
pub const FilesDeleteArgs = struct { @"op": []const u8 = "delete", @"bucket": []const u8, @"key": []const u8, };
pub const FilesDeleteValue = struct { @"deleted": bool, };
pub fn filesDelete(ctx: *ts.Context, args: FilesDeleteArgs) !ts.Result(FilesDeleteValue) { return ctx.call(FilesDeleteValue, ts_files, args, ""); }
pub const QueuesSendArgs = struct { @"op": []const u8 = "send", @"database": ?[]const u8 = null, @"queue": []const u8, @"payload": ?std.json.Value = null, @"delaySeconds": ?f64 = null, @"dedupeKey": ?[]const u8 = null, };
pub const QueuesSendValue = struct { @"id": []const u8, @"visibleAt": ?[]const u8 = null, @"deduplicated": bool, @"state": ?[]const u8 = null, };
pub fn queuesSend(ctx: *ts.Context, args: QueuesSendArgs) !ts.Result(QueuesSendValue) { return ctx.call(QueuesSendValue, ts_queues, args, ""); }
pub const QueuesReceiveArgs = struct { @"op": []const u8 = "receive", @"database": ?[]const u8 = null, @"queue": []const u8, @"max": ?i64 = null, @"leaseSeconds": ?f64 = null, };
pub const QueuesReceiveValue = struct { @"messages": []const struct { @"id": []const u8, @"queue": []const u8, @"payload": std.json.Value, @"attempt": i64, @"maxAttempts": i64, @"enqueuedAt": []const u8, @"expiresAt": []const u8, @"lease": []const u8, @"key": ?[]const u8 = null, @"lastError": ?[]const u8 = null, }, };
pub fn queuesReceive(ctx: *ts.Context, args: QueuesReceiveArgs) !ts.Result(QueuesReceiveValue) { return ctx.call(QueuesReceiveValue, ts_queues, args, ""); }
pub const QueuesAckArgs = struct { @"op": []const u8 = "ack", @"database": ?[]const u8 = null, @"queue": []const u8, @"id": []const u8, @"lease": []const u8, };
pub const QueuesAckValue = struct { @"id": []const u8, @"acked": bool, };
pub fn queuesAck(ctx: *ts.Context, args: QueuesAckArgs) !ts.Result(QueuesAckValue) { return ctx.call(QueuesAckValue, ts_queues, args, ""); }
pub const QueuesRetryArgs = struct { @"op": []const u8 = "retry", @"database": ?[]const u8 = null, @"queue": []const u8, @"id": []const u8, @"lease": []const u8, @"delaySeconds": ?f64 = null, @"error": ?[]const u8 = null, };
pub const QueuesRetryValue = struct { @"id": []const u8, @"retried": bool, @"attempt": ?i64 = null, @"visibleAt": ?[]const u8 = null, @"deadLettered": ?bool = null, @"reason": ?[]const u8 = null, @"attempts": ?i64 = null, };
pub fn queuesRetry(ctx: *ts.Context, args: QueuesRetryArgs) !ts.Result(QueuesRetryValue) { return ctx.call(QueuesRetryValue, ts_queues, args, ""); }
pub const QueuesDeadLetterArgs = struct { @"op": []const u8 = "deadLetter", @"database": ?[]const u8 = null, @"queue": []const u8, @"id": []const u8, @"lease": []const u8, @"reason": ?[]const u8 = null, };
pub const QueuesDeadLetterValue = struct { @"id": []const u8, @"deadLettered": bool, @"reason": []const u8, @"attempts": i64, };
pub fn queuesDeadLetter(ctx: *ts.Context, args: QueuesDeadLetterArgs) !ts.Result(QueuesDeadLetterValue) { return ctx.call(QueuesDeadLetterValue, ts_queues, args, ""); }
pub const QueuesExtendArgs = struct { @"op": []const u8 = "extend", @"database": ?[]const u8 = null, @"queue": []const u8, @"id": []const u8, @"lease": []const u8, @"leaseSeconds": f64, };
pub const QueuesExtendValue = struct { @"id": []const u8, @"lease": []const u8, @"expiresAt": []const u8, };
pub fn queuesExtend(ctx: *ts.Context, args: QueuesExtendArgs) !ts.Result(QueuesExtendValue) { return ctx.call(QueuesExtendValue, ts_queues, args, ""); }
pub const JobsScheduleArgs = struct { @"op": []const u8 = "schedule", @"export": []const u8, @"payload": ?std.json.Value = null, @"runAt": ?std.json.Value = null, @"delaySeconds": ?f64 = null, @"maxAttempts": ?i64 = null, @"dedupeKey": ?[]const u8 = null, };
pub const JobsScheduleValue = struct { @"id": []const u8, @"dueAt": []const u8, @"deduplicated": bool, };
pub fn jobsSchedule(ctx: *ts.Context, args: JobsScheduleArgs) !ts.Result(JobsScheduleValue) { return ctx.call(JobsScheduleValue, ts_jobs, args, ""); }
pub const JobsCancelArgs = struct { @"op": []const u8 = "cancel", @"id": []const u8, };
pub const JobsCancelValue = struct { @"id": []const u8, @"cancelled": bool, @"alreadyCancelled": bool, };
pub fn jobsCancel(ctx: *ts.Context, args: JobsCancelArgs) !ts.Result(JobsCancelValue) { return ctx.call(JobsCancelValue, ts_jobs, args, ""); }
pub const JobsGetArgs = struct { @"op": []const u8 = "get", @"id": []const u8, };
pub const JobsGetValue = struct { @"id": []const u8, @"export": []const u8, @"payload": std.json.Value, @"dueAt": []const u8, @"state": []const u8, @"attempts": i64, @"maxAttempts": i64, @"createdAt": []const u8, @"updatedAt": []const u8, @"dedupeKey": ?[]const u8 = null, @"lastError": ?[]const u8 = null, @"finishedAt": ?[]const u8 = null, };
pub fn jobsGet(ctx: *ts.Context, args: JobsGetArgs) !ts.Result(JobsGetValue) { return ctx.call(JobsGetValue, ts_jobs, args, ""); }
pub const AuthSessionArgs = struct { @"op": []const u8 = "session", };
pub const AuthSessionValue = struct { @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, };
pub fn authSession(ctx: *ts.Context, args: AuthSessionArgs) !ts.Result(AuthSessionValue) { return ctx.call(AuthSessionValue, ts_auth, args, ""); }
pub const AuthFeatureArgs = struct { @"op": []const u8 = "feature", @"key": []const u8, };
pub const AuthFeatureValue = struct { @"enabled": bool, };
pub fn authFeature(ctx: *ts.Context, args: AuthFeatureArgs) !ts.Result(AuthFeatureValue) { return ctx.call(AuthFeatureValue, ts_auth, args, ""); }
pub const SecretsGetArgs = struct { @"op": []const u8 = "get", @"name": []const u8, };
pub const SecretsGetValue = struct { @"value": []const u8, };
pub fn secretsGet(ctx: *ts.Context, args: SecretsGetArgs) !ts.Result(SecretsGetValue) { return ctx.call(SecretsGetValue, ts_secrets, args, ""); }
pub const HttpFetchFetchArgs = struct { @"op": []const u8 = "fetch", @"url": []const u8, @"method": ?[]const u8 = null, @"headers": ?[]const []const []const u8 = null, @"timeoutMs": ?i64 = null, @"clientCertificate": ?[]const u8 = null, @"secretHeaders": ?[]const []const []const u8 = null, };
pub const HttpFetchFetchValue = struct { @"status": i64, @"headers": []const []const []const u8, };
pub fn httpFetchFetch(ctx: *ts.Context, args: HttpFetchFetchArgs, body: []const u8) !ts.Result(HttpFetchFetchValue) { return ctx.call(HttpFetchFetchValue, ts_http_fetch, args, body); }
pub const CryptoSignXmlArgs = struct { @"op": []const u8 = "signXml", @"certificate": []const u8, @"referenceId": []const u8, @"algorithm": []const u8, };
pub const CryptoSignXmlValue = struct { @"certificateNotAfter": []const u8, };
pub fn cryptoSignXml(ctx: *ts.Context, args: CryptoSignXmlArgs, body: []const u8) !ts.Result(CryptoSignXmlValue) { return ctx.call(CryptoSignXmlValue, ts_crypto, args, body); }
pub const CryptoSignArgs = struct { @"op": []const u8 = "sign", @"key": []const u8, @"algorithm": []const u8, };
pub const CryptoSignValue = struct { };
pub fn cryptoSign(ctx: *ts.Context, args: CryptoSignArgs, body: []const u8) !ts.Result(CryptoSignValue) { return ctx.call(CryptoSignValue, ts_crypto, args, body); }
pub const CryptoVerifyArgs = struct { @"op": []const u8 = "verify", @"key": []const u8, @"algorithm": []const u8, @"signature": []const u8, };
pub const CryptoVerifyValue = struct { @"valid": bool, };
pub fn cryptoVerify(ctx: *ts.Context, args: CryptoVerifyArgs, body: []const u8) !ts.Result(CryptoVerifyValue) { return ctx.call(CryptoVerifyValue, ts_crypto, args, body); }
pub const CryptoCertificateArgs = struct { @"op": []const u8 = "certificate", @"certificate": []const u8, };
pub const CryptoCertificateValue = struct { @"subject": []const u8, @"issuer": []const u8, @"serialNumber": []const u8, @"notBefore": []const u8, @"notAfter": []const u8, };
pub fn cryptoCertificate(ctx: *ts.Context, args: CryptoCertificateArgs) !ts.Result(CryptoCertificateValue) { return ctx.call(CryptoCertificateValue, ts_crypto, args, ""); }
pub const CryptoHashArgs = struct { @"op": []const u8 = "hash", @"algorithm": []const u8, };
pub const CryptoHashValue = struct { };
pub fn cryptoHash(ctx: *ts.Context, args: CryptoHashArgs, body: []const u8) !ts.Result(CryptoHashValue) { return ctx.call(CryptoHashValue, ts_crypto, args, body); }
pub const CryptoHmacArgs = struct { @"op": []const u8 = "hmac", @"secret": []const u8, @"algorithm": []const u8, };
pub const CryptoHmacValue = struct { };
pub fn cryptoHmac(ctx: *ts.Context, args: CryptoHmacArgs, body: []const u8) !ts.Result(CryptoHmacValue) { return ctx.call(CryptoHmacValue, ts_crypto, args, body); }
pub const CryptoRandomArgs = struct { @"op": []const u8 = "random", @"bytes": i64, };
pub const CryptoRandomValue = struct { };
pub fn cryptoRandom(ctx: *ts.Context, args: CryptoRandomArgs) !ts.Result(CryptoRandomValue) { return ctx.call(CryptoRandomValue, ts_crypto, args, ""); }
pub const RealtimePublishArgs = struct { @"op": []const u8 = "publish", @"room": []const u8, @"event": []const u8, @"data": ?std.json.Value = null, };
pub const RealtimePublishValue = struct { @"delivered": []const u8, };
pub fn realtimePublish(ctx: *ts.Context, args: RealtimePublishArgs, body: []const u8) !ts.Result(RealtimePublishValue) { return ctx.call(RealtimePublishValue, ts_realtime, args, body); }
pub const RealtimePurgeCacheArgs = struct { @"op": []const u8 = "purgeCache", @"tags": ?[]const []const u8 = null, @"paths": ?[]const []const u8 = null, };
pub const RealtimePurgeCacheValue = struct { @"delivered": []const u8, @"purged": i64, };
pub fn realtimePurgeCache(ctx: *ts.Context, args: RealtimePurgeCacheArgs) !ts.Result(RealtimePurgeCacheValue) { return ctx.call(RealtimePurgeCacheValue, ts_realtime, args, ""); }
pub const LogWriteArgs = struct { @"op": []const u8 = "write", @"level": []const u8, @"message": []const u8, @"fields": ?std.json.Value = null, };
pub const LogWriteValue = struct { @"accepted": bool, @"truncated": bool, };
pub fn logWrite(ctx: *ts.Context, args: LogWriteArgs) !ts.Result(LogWriteValue) { return ctx.call(LogWriteValue, ts_log, args, ""); }
pub const AppCallCallArgs = struct { @"op": []const u8 = "call", @"app": []const u8, @"export": []const u8, @"payload": ?std.json.Value = null, };
pub const AppCallCallValue = struct { @"result": std.json.Value, };
pub fn appCallCall(ctx: *ts.Context, args: AppCallCallArgs, body: []const u8) !ts.Result(AppCallCallValue) { return ctx.call(AppCallCallValue, ts_app_call, args, body); }
pub const AppCallRegistryArgs = struct { @"op": []const u8 = "registry", };
pub const AppCallRegistryValue = struct { @"apps": []const struct { @"app": []const u8, @"mount": []const u8, @"version": []const u8, @"menu": []const std.json.Value, @"permissions": []const std.json.Value, @"tools": []const std.json.Value, @"untrusted": bool, }, @"untrusted": bool, @"permissionsNote": []const u8, @"trustNote": []const u8, };
pub fn appCallRegistry(ctx: *ts.Context, args: AppCallRegistryArgs) !ts.Result(AppCallRegistryValue) { return ctx.call(AppCallRegistryValue, ts_app_call, args, ""); }
pub const TelemetryCaptureErrorArgs = struct { @"op": []const u8 = "captureError", @"message": []const u8, @"type": []const u8, @"level": ?[]const u8 = null, @"stack": ?[]const u8 = null, @"fingerprint": ?[]const []const u8 = null, @"tags": ?std.json.Value = null, @"extra": ?std.json.Value = null, };
pub const TelemetryCaptureErrorValue = struct { @"id": []const u8, };
pub fn telemetryCaptureError(ctx: *ts.Context, args: TelemetryCaptureErrorArgs) !ts.Result(TelemetryCaptureErrorValue) { return ctx.call(TelemetryCaptureErrorValue, ts_telemetry, args, ""); }
pub const TelemetryEventArgs = struct { @"op": []const u8 = "event", @"name": []const u8, @"properties": ?std.json.Value = null, };
pub const TelemetryEventValue = struct { };
pub fn telemetryEvent(ctx: *ts.Context, args: TelemetryEventArgs) !ts.Result(TelemetryEventValue) { return ctx.call(TelemetryEventValue, ts_telemetry, args, ""); }
pub const TelemetryMetricArgs = struct { @"op": []const u8 = "metric", @"name": []const u8, @"kind": []const u8, @"value": f64, @"tags": ?std.json.Value = null, };
pub const TelemetryMetricValue = struct { };
pub fn telemetryMetric(ctx: *ts.Context, args: TelemetryMetricArgs) !ts.Result(TelemetryMetricValue) { return ctx.call(TelemetryMetricValue, ts_telemetry, args, ""); }
pub const TelemetrySpanArgs = struct { @"op": []const u8 = "span", @"name": []const u8, @"startAgoUs": i64, @"durationUs": i64, @"parent": ?[]const u8 = null, @"attributes": ?std.json.Value = null, };
pub const TelemetrySpanValue = struct { @"accepted": bool, };
pub fn telemetrySpan(ctx: *ts.Context, args: TelemetrySpanArgs) !ts.Result(TelemetrySpanValue) { return ctx.call(TelemetrySpanValue, ts_telemetry, args, ""); }
pub const HandleInput = struct { @"id": []const u8, @"method": []const u8, @"path": []const u8, @"query": []const u8, @"headers": []const []const []const u8, @"cookies": std.json.Value, @"host": []const u8, @"scheme": []const u8, @"mount": []const u8, @"ip": []const u8, @"app": []const u8, @"version": []const u8, @"uploads": []const struct { @"field": []const u8, @"fileName": []const u8, @"key": []const u8, @"bucket": []const u8, @"sizeBytes": i64, @"sha256": []const u8, @"contentType": []const u8, }, @"fields": std.json.Value, @"time": []const u8, @"sharedAssets": std.json.Value, @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const HandleOutput = struct { @"status": i64, @"headers": ?[]const []const []const u8 = null, @"cookies": ?[]const struct { @"name": []const u8, @"value": []const u8, @"path": ?[]const u8 = null, @"domain": ?[]const u8 = null, @"maxAge": ?i64 = null, @"httpOnly": ?bool = null, @"secure": ?bool = null, @"sameSite": ?[]const u8 = null, } = null, @"directive": ?std.json.Value = null, };
pub const BeforeUploadInput = struct { @"id": []const u8, @"method": []const u8, @"path": []const u8, @"query": []const u8, @"headers": []const []const []const u8, @"cookies": std.json.Value, @"host": []const u8, @"scheme": []const u8, @"mount": []const u8, @"ip": []const u8, @"app": []const u8, @"version": []const u8, @"uploads": []const struct { @"field": []const u8, @"fileName": []const u8, @"key": []const u8, @"bucket": []const u8, @"sizeBytes": i64, @"sha256": []const u8, @"contentType": []const u8, }, @"fields": std.json.Value, @"time": []const u8, @"sharedAssets": std.json.Value, @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const BeforeUploadOutput = struct { @"status": i64, @"headers": ?[]const []const []const u8 = null, @"cookies": ?[]const struct { @"name": []const u8, @"value": []const u8, @"path": ?[]const u8 = null, @"domain": ?[]const u8 = null, @"maxAge": ?i64 = null, @"httpOnly": ?bool = null, @"secure": ?bool = null, @"sameSite": ?[]const u8 = null, } = null, @"directive": ?std.json.Value = null, };
pub const OnWsConnectInput = struct { @"id": []const u8, @"method": []const u8, @"path": []const u8, @"query": []const u8, @"headers": []const []const []const u8, @"cookies": std.json.Value, @"host": []const u8, @"scheme": []const u8, @"mount": []const u8, @"ip": []const u8, @"app": []const u8, @"version": []const u8, @"uploads": []const struct { @"field": []const u8, @"fileName": []const u8, @"key": []const u8, @"bucket": []const u8, @"sizeBytes": i64, @"sha256": []const u8, @"contentType": []const u8, }, @"fields": std.json.Value, @"time": []const u8, @"sharedAssets": std.json.Value, @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const OnWsConnectOutput = struct { @"status": i64, @"headers": ?[]const []const []const u8 = null, @"cookies": ?[]const struct { @"name": []const u8, @"value": []const u8, @"path": ?[]const u8 = null, @"domain": ?[]const u8 = null, @"maxAge": ?i64 = null, @"httpOnly": ?bool = null, @"secure": ?bool = null, @"sameSite": ?[]const u8 = null, } = null, @"directive": ?std.json.Value = null, };
pub const OnWsMessageInput = struct { @"connection": []const u8, @"rooms": []const []const u8, @"state": ?std.json.Value = null, @"binary": bool, @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const OnWsMessageOutput = struct { @"actions": []const std.json.Value, @"state": ?std.json.Value = null, @"parts": ?[]const i64 = null, };
pub const OnWsCloseInput = struct { @"connection": []const u8, @"rooms": []const []const u8, @"state": ?std.json.Value = null, @"code": i64, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const OnWsCloseOutput = struct { @"actions": ?[]const std.json.Value = null, @"state": ?std.json.Value = null, @"parts": ?[]const i64 = null, };
pub const RenderInput = struct { @"event": []const u8, @"changes": ?[]const struct { @"database": []const u8, @"collection": []const u8, @"id": []const u8, @"op": []const u8, } = null, @"message": ?struct { @"event": []const u8, @"data": ?std.json.Value = null, } = null, @"state": ?std.json.Value = null, @"path": []const u8, @"query": []const u8, @"version": []const u8, @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, @"room": ?[]const u8 = null, };
pub const RenderOutput = struct { @"events": []const std.json.Value, @"state": ?std.json.Value = null, };
pub const TransformInput = struct { @"event": []const u8, @"data": []const u8, @"index": i64, @"state": ?std.json.Value = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const TransformOutput = struct { @"events": []const std.json.Value, @"state": ?std.json.Value = null, @"done": ?bool = null, };
pub const OnQueueMessageInput = struct { @"queue": []const u8, @"id": []const u8, @"attempt": i64, @"payload": std.json.Value, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, };
pub const OnQueueMessageOutput = struct { @"ok": ?bool = null, };
pub const OnJobInput = struct { @"id": []const u8, @"export": []const u8, @"attempt": i64, @"payload": std.json.Value, @"dueAt": []const u8, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, };
pub const OnJobOutput = struct { @"ok": ?bool = null, };
pub const OnCronInput = struct { @"name": []const u8, @"scheduledAt": []const u8, @"attempt": i64, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const OnCronOutput = struct { @"ok": ?bool = null, };
pub const OnStartInput = struct { @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"version": []const u8, @"instance": struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, }, };
pub const OnStartOutput = struct { @"ok": ?bool = null, };
pub const OnStopInput = struct { @"reason": []const u8, };
pub const OnStopOutput = struct { @"ok": ?bool = null, };
pub const PaymentQuoteInput = struct { @"reference": []const u8, @"page": []const u8, @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const PaymentQuoteOutput = struct { @"reference": []const u8, @"amount": i64, @"currency": []const u8, @"title": []const u8, @"language": ?[]const u8 = null, @"status": ?i64 = null, };
pub const PaymentConfirmInput = struct { @"reference": []const u8, @"receipt": []const u8, @"amount": i64, @"currency": []const u8, @"mode": []const u8, @"userId": []const u8, @"page": []const u8, @"invocationId": []const u8, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, };
pub const PaymentConfirmOutput = struct { @"status": i64, @"reference": ?[]const u8 = null, @"receipt": ?[]const u8 = null, @"amount": ?i64 = null, @"currency": ?[]const u8 = null, };
pub const DescribeManifestInput = struct { @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const DescribeManifestOutput = struct { @"menu": ?[]const std.json.Value = null, @"permissions": ?[]const std.json.Value = null, @"tools": ?[]const std.json.Value = null, };
pub const HandleToolInput = struct { @"payload": std.json.Value, @"caller": struct { @"app": []const u8, }, @"user": ?struct { @"id": []const u8, @"email": ?[]const u8 = null, } = null, @"tenant": ?struct { @"id": []const u8, @"externalId": []const u8, @"slug": ?[]const u8 = null, } = null, @"instance": ?struct { @"id": []const u8, @"calls": ?i64 = null, @"startedAt": ?[]const u8 = null, @"key": ?[]const u8 = null, } = null, };
pub const HandleToolOutput = struct { @"result": std.json.Value, };
