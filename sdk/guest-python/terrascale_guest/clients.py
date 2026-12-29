from .wire import call


class DbClient:
    def insert(self, *, database=None, collection, id=None, data):
        return call("ts_db", {"op": "insert", "database": database, "collection": collection, "id": id, "data": data}, b"", False)
    def get(self, *, database=None, collection, id, select=None, include=None):
        return call("ts_db", {"op": "get", "database": database, "collection": collection, "id": id, "select": select, "include": include}, b"", False)
    def get_many(self, *, database=None, collection, ids, select=None, include=None):
        return call("ts_db", {"op": "getMany", "database": database, "collection": collection, "ids": ids, "select": select, "include": include}, b"", False)
    def query(self, *, database=None, collection, select=None, include=None, where=None, sort=None, limit=None, offset=None, cursor=None, total=None, include_total=None):
        return call("ts_db", {"op": "query", "database": database, "collection": collection, "select": select, "include": include, "where": where, "sort": sort, "limit": limit, "offset": offset, "cursor": cursor, "total": total, "includeTotal": include_total}, b"", False)
    def search(self, *, database=None, collection, query, select=None, include=None, where=None, limit=None, offset=None, include_total=None):
        return call("ts_db", {"op": "search", "database": database, "collection": collection, "query": query, "select": select, "include": include, "where": where, "limit": limit, "offset": offset, "includeTotal": include_total}, b"", False)
    def aggregate(self, *, database=None, collection, where=None, group_by=None, metrics=None, explain=None, numbers=None, having=None, sort=None, limit=None, cursor=None):
        return call("ts_db", {"op": "aggregate", "database": database, "collection": collection, "where": where, "groupBy": group_by, "metrics": metrics, "explain": explain, "numbers": numbers, "having": having, "sort": sort, "limit": limit, "cursor": cursor}, b"", False)
    def vector_search(self, *, database=None, collection, field, vector, where=None, limit=None):
        return call("ts_db", {"op": "vectorSearch", "database": database, "collection": collection, "field": field, "vector": vector, "where": where, "limit": limit}, b"", False)
    def update(self, *, database=None, collection, id, data, replace=None, expected_updated_at=None):
        return call("ts_db", {"op": "update", "database": database, "collection": collection, "id": id, "data": data, "replace": replace, "expectedUpdatedAt": expected_updated_at}, b"", False)
    def upsert(self, *, database=None, collection, id, data, expected_updated_at=None):
        return call("ts_db", {"op": "upsert", "database": database, "collection": collection, "id": id, "data": data, "expectedUpdatedAt": expected_updated_at}, b"", False)
    def delete(self, *, database=None, collection, id, expected_updated_at=None):
        return call("ts_db", {"op": "delete", "database": database, "collection": collection, "id": id, "expectedUpdatedAt": expected_updated_at}, b"", False)
    def bulk_insert(self, *, database=None, collection, items):
        return call("ts_db", {"op": "bulkInsert", "database": database, "collection": collection, "items": items}, b"", False)
    def bulk_update(self, *, database=None, collection, where, data):
        return call("ts_db", {"op": "bulkUpdate", "database": database, "collection": collection, "where": where, "data": data}, b"", False)
    def bulk_delete(self, *, database=None, collection, where):
        return call("ts_db", {"op": "bulkDelete", "database": database, "collection": collection, "where": where}, b"", False)
    def transaction(self, *, database=None, operations, return_documents=None):
        return call("ts_db", {"op": "transaction", "database": database, "operations": operations, "returnDocuments": return_documents}, b"", False)
    def tenant(self, *, database=None, external_id=None):
        return call("ts_db", {"op": "tenant", "database": database, "externalId": external_id}, b"", False)


db = DbClient()


class FilesClient:
    def put(self, *, bucket, key, content_type=None, if_none_match=None, body=b""):
        return call("ts_files", {"op": "put", "bucket": bucket, "key": key, "contentType": content_type, "ifNoneMatch": if_none_match}, body, False)
    def get(self, *, bucket, key, offset=None, length=None):
        return call("ts_files", {"op": "get", "bucket": bucket, "key": key, "offset": offset, "length": length}, b"", True)
    def head(self, *, bucket, key):
        return call("ts_files", {"op": "head", "bucket": bucket, "key": key}, b"", False)
    def list(self, *, bucket, prefix=None, limit=None, cursor=None):
        return call("ts_files", {"op": "list", "bucket": bucket, "prefix": prefix, "limit": limit, "cursor": cursor}, b"", False)
    def delete(self, *, bucket, key):
        return call("ts_files", {"op": "delete", "bucket": bucket, "key": key}, b"", False)


files = FilesClient()


class QueuesClient:
    def send(self, *, database=None, queue, payload=None, delay_seconds=None, dedupe_key=None):
        return call("ts_queues", {"op": "send", "database": database, "queue": queue, "payload": payload, "delaySeconds": delay_seconds, "dedupeKey": dedupe_key}, b"", False)
    def receive(self, *, database=None, queue, max=None, lease_seconds=None):
        return call("ts_queues", {"op": "receive", "database": database, "queue": queue, "max": max, "leaseSeconds": lease_seconds}, b"", False)
    def ack(self, *, database=None, queue, id, lease):
        return call("ts_queues", {"op": "ack", "database": database, "queue": queue, "id": id, "lease": lease}, b"", False)
    def retry(self, *, database=None, queue, id, lease, delay_seconds=None, error=None):
        return call("ts_queues", {"op": "retry", "database": database, "queue": queue, "id": id, "lease": lease, "delaySeconds": delay_seconds, "error": error}, b"", False)
    def dead_letter(self, *, database=None, queue, id, lease, reason=None):
        return call("ts_queues", {"op": "deadLetter", "database": database, "queue": queue, "id": id, "lease": lease, "reason": reason}, b"", False)
    def extend(self, *, database=None, queue, id, lease, lease_seconds):
        return call("ts_queues", {"op": "extend", "database": database, "queue": queue, "id": id, "lease": lease, "leaseSeconds": lease_seconds}, b"", False)


queues = QueuesClient()


class JobsClient:
    def schedule(self, *, export, payload=None, run_at=None, delay_seconds=None, max_attempts=None, dedupe_key=None):
        return call("ts_jobs", {"op": "schedule", "export": export, "payload": payload, "runAt": run_at, "delaySeconds": delay_seconds, "maxAttempts": max_attempts, "dedupeKey": dedupe_key}, b"", False)
    def cancel(self, *, id):
        return call("ts_jobs", {"op": "cancel", "id": id}, b"", False)
    def get(self, *, id):
        return call("ts_jobs", {"op": "get", "id": id}, b"", False)


jobs = JobsClient()


class AuthClient:
    def session(self):
        return call("ts_auth", {"op": "session"}, b"", False)
    def feature(self, *, key):
        return call("ts_auth", {"op": "feature", "key": key}, b"", False)


auth = AuthClient()


class SecretsClient:
    def get(self, *, name):
        return call("ts_secrets", {"op": "get", "name": name}, b"", False)


secrets = SecretsClient()


class HttpFetchClient:
    def fetch(self, *, url, method=None, headers=None, timeout_ms=None, client_certificate=None, secret_headers=None, body=b""):
        return call("ts_http_fetch", {"op": "fetch", "url": url, "method": method, "headers": headers, "timeoutMs": timeout_ms, "clientCertificate": client_certificate, "secretHeaders": secret_headers}, body, True)


http_fetch = HttpFetchClient()


class CryptoClient:
    def sign_xml(self, *, certificate, reference_id, algorithm, body=b""):
        return call("ts_crypto", {"op": "signXml", "certificate": certificate, "referenceId": reference_id, "algorithm": algorithm}, body, True)
    def sign(self, *, key, algorithm, body=b""):
        return call("ts_crypto", {"op": "sign", "key": key, "algorithm": algorithm}, body, True)
    def verify(self, *, key, algorithm, signature, body=b""):
        return call("ts_crypto", {"op": "verify", "key": key, "algorithm": algorithm, "signature": signature}, body, False)
    def certificate(self, *, certificate):
        return call("ts_crypto", {"op": "certificate", "certificate": certificate}, b"", False)
    def hash(self, *, algorithm, body=b""):
        return call("ts_crypto", {"op": "hash", "algorithm": algorithm}, body, True)
    def hmac(self, *, secret, algorithm, body=b""):
        return call("ts_crypto", {"op": "hmac", "secret": secret, "algorithm": algorithm}, body, True)
    def random(self, *, bytes):
        return call("ts_crypto", {"op": "random", "bytes": bytes}, b"", True)


crypto = CryptoClient()


class RealtimeClient:
    def publish(self, *, room, event, data=None, body=b""):
        return call("ts_realtime", {"op": "publish", "room": room, "event": event, "data": data}, body, False)
    def purge_cache(self, *, tags=None, paths=None):
        return call("ts_realtime", {"op": "purgeCache", "tags": tags, "paths": paths}, b"", False)


realtime = RealtimeClient()


class LogClient:
    def write(self, *, level, message, fields=None):
        return call("ts_log", {"op": "write", "level": level, "message": message, "fields": fields}, b"", False)


log = LogClient()


class AppCallClient:
    def call(self, *, app, export, payload=None, body=b""):
        return call("ts_app_call", {"op": "call", "app": app, "export": export, "payload": payload}, body, True)
    def registry(self):
        return call("ts_app_call", {"op": "registry"}, b"", False)


app_call = AppCallClient()


class TelemetryClient:
    def capture_error(self, *, message, type, level=None, stack=None, fingerprint=None, tags=None, extra=None):
        return call("ts_telemetry", {"op": "captureError", "message": message, "type": type, "level": level, "stack": stack, "fingerprint": fingerprint, "tags": tags, "extra": extra}, b"", False)
    def event(self, *, name, properties=None):
        return call("ts_telemetry", {"op": "event", "name": name, "properties": properties}, b"", False)
    def metric(self, *, name, kind, value, tags=None):
        return call("ts_telemetry", {"op": "metric", "name": name, "kind": kind, "value": value, "tags": tags}, b"", False)
    def span(self, *, name, start_ago_us, duration_us, parent=None, attributes=None):
        return call("ts_telemetry", {"op": "span", "name": name, "startAgoUs": start_ago_us, "durationUs": duration_us, "parent": parent, "attributes": attributes}, b"", False)


telemetry = TelemetryClient()
