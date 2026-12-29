package terrascale

import (
	"bytes"
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"math"
	"strconv"
	"unicode/utf8"
)

const (
	QueueRecordVersion     = 1
	DefaultQueueCollection = "queue_messages"
	QueueScanIndex         = "queue_scan"
	MaxQueueNameLength     = 128
	MaxQueueKeyLength      = 512
	MaxQueueErrorLength    = 2048
)

const (
	queueFieldFormat      = "format"
	queueFieldTenant      = "tenant"
	queueFieldQueue       = "queue"
	queueFieldKey         = "key"
	queueFieldState       = "state"
	queueFieldPayload     = "payload"
	queueFieldAttempts    = "attempts"
	queueFieldMaxAttempts = "max_attempts"
	queueFieldEnqueuedAt  = "enqueued_at"
	queueFieldVisibleAt   = "visible_at"
	queueFieldLeaseOwner  = "lease_owner"
	queueFieldLeaseID     = "lease_id"
	queueFieldLastError   = "last_error"
	queueFieldDeadReason  = "dead_reason"
	queueFieldFinishedAt  = "finished_at"
)

type QueueMessageState string

const (
	QueueReady  QueueMessageState = "ready"
	QueueLeased QueueMessageState = "leased"
	QueueDone   QueueMessageState = "done"
	QueueDead   QueueMessageState = "dead"
)

const (
	QueueReasonMaxAttempts    = "max_attempts"
	QueueReasonRejected       = "rejected"
	QueueReasonInvalidPayload = "invalid_payload"
)

func QueueScanIndexFields() []string {
	return []string{queueFieldTenant, queueFieldQueue, queueFieldState, queueFieldVisibleAt}
}

func isQueueNameChar(r byte) bool {
	return r >= 'a' && r <= 'z' || r >= 'A' && r <= 'Z' || r >= '0' && r <= '9' || r == '_' || r == '-' || r == '.' || r == ':'
}

func validQueueChars(s string) bool {
	for i := 0; i < len(s); i++ {
		if !isQueueNameChar(s[i]) {
			return false
		}
	}
	return true
}

func isValidQueueCollection(name string) bool {
	if len(name) < 1 || len(name) > 63 {
		return false
	}
	if name[0] < 'a' || name[0] > 'z' {
		return false
	}
	for i := 1; i < len(name); i++ {
		c := name[i]
		if !((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_') {
			return false
		}
	}
	return true
}

func IsValidQueueName(name string) bool {
	return len(name) >= 1 && len(name) <= MaxQueueNameLength && validQueueChars(name)
}

func IsValidQueueTenant(tenant string) bool {
	return len(tenant) <= MaxQueueNameLength && validQueueChars(tenant)
}

func IsValidQueueKey(key string) bool {
	n := 0
	for _, r := range key {
		if r == '\n' || r == 0 {
			return false
		}
		if r >= 0x10000 {
			n += 2
		} else {
			n++
		}
		if n > MaxQueueKeyLength {
			return false
		}
	}
	return n >= 1
}

func utf16Len(s string) int {
	n := 0
	for _, r := range s {
		if r >= 0x10000 {
			n += 2
		} else {
			n++
		}
	}
	return n
}

func QueueDocumentID(tenant, queue, key string) string {
	sum := sha256.Sum256([]byte(tenant + "\n" + queue + "\n" + key))
	return "q" + hex.EncodeToString(sum[:20])
}

func truncateQueueError(s string) string {
	if utf16Len(s) <= MaxQueueErrorLength {
		return s
	}
	n := 0
	for i, r := range s {
		w := 1
		if r >= 0x10000 {
			w = 2
		}
		if n+w > MaxQueueErrorLength {
			return s[:i]
		}
		n += w
	}
	return s
}

type queueRecord struct {
	id           string
	version      string
	tenant       string
	queue        string
	key          string
	hasKey       bool
	state        string
	payload      json.RawMessage
	attempts     int
	maxAttempts  int
	enqueuedAtMs int64
	visibleAtMs  int64
	lastError    string
	deadReason   string
	finishedAtMs int64
	hasFinished  bool
}

type queueFields = map[string]json.RawMessage

func readQueueRecord(doc StoredDocument[queueFields]) (queueRecord, bool) {
	data := doc.Data
	format, ok := queueRawInt(data[queueFieldFormat], math.MaxInt32)
	if !ok || format != QueueRecordVersion {
		return queueRecord{}, false
	}
	r := queueRecord{id: doc.ID, version: doc.UpdatedAt}
	var attempts, maxAttempts int64
	if r.tenant, ok = queueRawString(data[queueFieldTenant]); !ok {
		return queueRecord{}, false
	}
	if r.queue, ok = queueRawString(data[queueFieldQueue]); !ok {
		return queueRecord{}, false
	}
	if r.state, ok = queueRawString(data[queueFieldState]); !ok {
		return queueRecord{}, false
	}
	if attempts, ok = queueRawInt(data[queueFieldAttempts], math.MaxInt32); !ok {
		return queueRecord{}, false
	}
	if maxAttempts, ok = queueRawInt(data[queueFieldMaxAttempts], math.MaxInt32); !ok {
		return queueRecord{}, false
	}
	if r.enqueuedAtMs, ok = queueRawInt(data[queueFieldEnqueuedAt], math.MaxInt64); !ok {
		return queueRecord{}, false
	}
	if r.visibleAtMs, ok = queueRawInt(data[queueFieldVisibleAt], math.MaxInt64); !ok {
		return queueRecord{}, false
	}
	r.attempts = int(attempts)
	r.maxAttempts = int(maxAttempts)
	r.key, r.hasKey = queueRawString(data[queueFieldKey])
	r.payload = data[queueFieldPayload]
	r.lastError, _ = queueRawString(data[queueFieldLastError])
	r.deadReason, _ = queueRawString(data[queueFieldDeadReason])
	r.finishedAtMs, r.hasFinished = queueRawInt(data[queueFieldFinishedAt], math.MaxInt64)
	return r, true
}

func queueRawString(raw json.RawMessage) (string, bool) {
	raw = bytes.TrimSpace(raw)
	if len(raw) == 0 || raw[0] != '"' {
		return "", false
	}
	var s string
	if json.Unmarshal(raw, &s) != nil {
		return "", false
	}
	return s, true
}

func queueRawInt(raw json.RawMessage, limit int64) (int64, bool) {
	raw = bytes.TrimSpace(raw)
	if len(raw) == 0 || !utf8.Valid(raw) {
		return 0, false
	}
	v, err := strconv.ParseInt(string(raw), 10, 64)
	if err != nil || v > limit || v < -limit-1 {
		return 0, false
	}
	return v, true
}

func newQueueRecord(id, tenant, queue, key string, hasKey bool, payload json.RawMessage, maxAttempts int, now, visibleAt int64) Document {
	doc := Document{
		queueFieldFormat:      QueueRecordVersion,
		queueFieldTenant:      tenant,
		queueFieldQueue:       queue,
		queueFieldState:       string(QueueReady),
		queueFieldPayload:     payload,
		queueFieldAttempts:    0,
		queueFieldMaxAttempts: maxAttempts,
		queueFieldEnqueuedAt:  now,
		queueFieldVisibleAt:   visibleAt,
	}
	if id != "" {
		doc["id"] = id
	}
	if hasKey {
		doc[queueFieldKey] = key
	} else {
		doc[queueFieldKey] = nil
	}
	return doc
}
