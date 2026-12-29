package terrascale

import (
	"context"
	"encoding/json"
	"net/http"
	"net/url"
	"strings"
	"unicode/utf8"
)

type StorageTier string

const (
	StorageTierHot  StorageTier = "hot"
	StorageTierCold StorageTier = "cold"
)

type BackupStatus string

const (
	BackupCompleted BackupStatus = "completed"
	BackupFailed    BackupStatus = "failed"
)

type DatabaseStorageStatus struct {
	DatabaseKey     string      `json:"databaseKey"`
	ProjectID       string      `json:"projectId"`
	DatabaseName    string      `json:"databaseName"`
	Tier            StorageTier `json:"tier"`
	TieringEnabled  bool        `json:"tieringEnabled"`
	LocalBytes      int64       `json:"localBytes"`
	LastSeq         int64       `json:"lastSeq"`
	MaxHLC          int64       `json:"maxHlc"`
	RawBytes        int64       `json:"rawBytes"`
	CompressedBytes int64       `json:"compressedBytes"`
	RawSHA256       string      `json:"rawSha256,omitempty"`
	S3Key           string      `json:"s3Key,omitempty"`
	LastEvictedAt   string      `json:"lastEvictedAt,omitempty"`
	LastEvictedNode string      `json:"lastEvictedNode,omitempty"`
	RestoreEpoch    int64       `json:"restoreEpoch"`
}

type EvictDatabaseResponse struct {
	DatabaseKey      string      `json:"databaseKey"`
	DatabaseName     string      `json:"databaseName"`
	Tier             StorageTier `json:"tier"`
	S3Key            string      `json:"s3Key"`
	LastSeq          int64       `json:"lastSeq"`
	MaxHLC           int64       `json:"maxHlc"`
	RawBytes         int64       `json:"rawBytes"`
	CompressedBytes  int64       `json:"compressedBytes"`
	RawSHA256        string      `json:"rawSha256"`
	CompressedSHA256 string      `json:"compressedSha256"`
	RestoreEpoch     int64       `json:"restoreEpoch"`
	EvictedAt        string      `json:"evictedAt"`
}

type HydrateDatabaseResponse struct {
	DatabaseKey  string      `json:"databaseKey"`
	DatabaseName string      `json:"databaseName"`
	Tier         StorageTier `json:"tier"`
	Hydrated     bool        `json:"hydrated"`
	RawBytes     int64       `json:"rawBytes"`
}

type BackupInfo struct {
	Format           string       `json:"format"`
	ChainDepth       int          `json:"chainDepth"`
	BaseBackupID     string       `json:"baseBackupId,omitempty"`
	ParentBackupID   string       `json:"parentBackupId,omitempty"`
	ID               string       `json:"id"`
	ProjectID        string       `json:"projectId"`
	DatabaseName     string       `json:"databaseName"`
	DatabaseKey      string       `json:"databaseKey"`
	Status           BackupStatus `json:"status"`
	StorageBackend   string       `json:"storageBackend"`
	ObjectKey        string       `json:"objectKey"`
	RawBytes         int64        `json:"rawBytes"`
	CompressedBytes  int64        `json:"compressedBytes"`
	RawSHA256        string       `json:"rawSha256,omitempty"`
	CompressedSHA256 string       `json:"compressedSha256,omitempty"`
	LastSeq          int64        `json:"lastSeq"`
	MaxHLC           int64        `json:"maxHlc"`
	CreatedByNode    string       `json:"createdByNode"`
	Label            string       `json:"label,omitempty"`
	CreatedAt        string       `json:"createdAt"`
}

type BackupSchedule struct {
	Enabled        bool   `json:"enabled"`
	IntervalHours  int64  `json:"intervalHours"`
	RetentionCount int64  `json:"retentionCount"`
	RetentionDays  int64  `json:"retentionDays"`
	DayOfWeek      string `json:"dayOfWeek,omitempty"`
	HourUtc        *int64 `json:"hourUtc,omitempty"`
}

type BackupList struct {
	Items    []BackupInfo    `json:"items"`
	Schedule *BackupSchedule `json:"schedule,omitempty"`
}

type RestoreBackupResponse struct {
	BackupID       string `json:"backupId"`
	DatabaseName   string `json:"databaseName"`
	DatabaseKey    string `json:"databaseKey"`
	RestoreEpoch   int64  `json:"restoreEpoch"`
	LastSeq        int64  `json:"lastSeq"`
	MaxHLC         int64  `json:"maxHlc"`
	RawBytes       int64  `json:"rawBytes"`
	RawSHA256      string `json:"rawSha256"`
	RestoredByNode string `json:"restoredByNode"`
	RestoredAt     string `json:"restoredAt"`
}

type BackupDeletedResponse struct {
	ID      string `json:"id"`
	Deleted bool   `json:"deleted"`
}

type DownloadedBackup struct {
	DownloadedObject
	BackupID string
	FileName string
}

func dbFetch[T any](ctx context.Context, db *Database, method string, body any, rest ...string) (*T, error) {
	path, err := db.path(rest...)
	if err != nil {
		return nil, err
	}
	return fetchJSON[T](ctx, db.t, &call{method: method, path: path, json: body, idem: method == http.MethodDelete})
}

func dbLong[T any](ctx context.Context, db *Database, body any, rest ...string) (*T, error) {
	path, err := db.path(rest...)
	if err != nil {
		return nil, err
	}
	return fetchJSON[T](ctx, db.t, &call{method: http.MethodPost, path: path, json: body, long: true})
}

func (db *Database) GetStorage(ctx context.Context) (*DatabaseStorageStatus, error) {
	return dbFetch[DatabaseStorageStatus](ctx, db, http.MethodGet, nil, "storage")
}

func (db *Database) Evict(ctx context.Context) (*EvictDatabaseResponse, error) {
	return dbLong[EvictDatabaseResponse](ctx, db, nil, "evict")
}

func (db *Database) Hydrate(ctx context.Context) (*HydrateDatabaseResponse, error) {
	return dbLong[HydrateDatabaseResponse](ctx, db, nil, "hydrate")
}

var emptyObjectBody = json.RawMessage(`{}`)

func (db *Database) CreateBackup(ctx context.Context, label string) (*BackupInfo, error) {
	body := emptyObjectBody
	if label != "" {
		b := make([]byte, 0, len(label)+12)
		b = append(b, `{"label":`...)
		b = appendJSONString(b, label)
		body = append(b, '}')
	}
	return dbLong[BackupInfo](ctx, db, body, "backups")
}

func (db *Database) ListBackups(ctx context.Context) ([]BackupInfo, error) {
	path, err := db.path("backups")
	if err != nil {
		return nil, err
	}
	return fetchItems[BackupInfo](ctx, db.t, &call{method: http.MethodGet, path: path})
}

func (db *Database) BackupList(ctx context.Context) (*BackupList, error) {
	return dbFetch[BackupList](ctx, db, http.MethodGet, nil, "backups")
}

func (db *Database) DownloadBackup(ctx context.Context, backupID string) (*DownloadedBackup, error) {
	path, err := db.path("backups", backupID, "download")
	if err != nil {
		return nil, err
	}
	resp, err := db.t.stream(ctx, &call{method: http.MethodGet, path: path, long: true})
	if err != nil {
		return nil, err
	}
	obj, err := newDownloadedObject(backupID, resp, nil)
	if err != nil {
		return nil, err
	}
	name := backupFileName(headerValue(resp.Header, canonContentDisposition))
	return &DownloadedBackup{DownloadedObject: *obj, BackupID: backupID, FileName: name}, nil
}

func (db *Database) RestoreBackup(ctx context.Context, backupID string) (*RestoreBackupResponse, error) {
	return dbLong[RestoreBackupResponse](ctx, db, nil, "backups", backupID, "restore")
}

func (db *Database) DeleteBackup(ctx context.Context, backupID string) (*BackupDeletedResponse, error) {
	return dbFetch[BackupDeletedResponse](ctx, db, http.MethodDelete, nil, "backups", backupID)
}

var canonContentDisposition = http.CanonicalHeaderKey("Content-Disposition")

func indexFold(s, sub string, from int) int {
	n := len(sub)
	for i := from; i+n <= len(s); i++ {
		match := true
		for j := 0; j < n; j++ {
			c := s[i+j]
			if 'A' <= c && c <= 'Z' {
				c += 'a' - 'A'
			}
			if c != sub[j] {
				match = false
				break
			}
		}
		if match {
			return i
		}
	}
	return -1
}

func runToSemicolon(s string, from int) int {
	end := from
	for end < len(s) && s[end] != ';' {
		end++
	}
	return end
}

func backupFileName(disposition string) string {
	if value, ok := starFileName(disposition); ok {
		trimmed := trimJSSpace(value)
		unquoted := strings.TrimSuffix(strings.TrimPrefix(trimmed, `"`), `"`)
		decoded, err := url.PathUnescape(unquoted)
		if err != nil || !utf8.ValidString(decoded) {
			return trimmed
		}
		return decoded
	}
	return plainFileName(disposition)
}

func starFileName(s string) (string, bool) {
	const key = "filename*="
	const charset = "utf-8''"
	for from := 0; ; {
		i := indexFold(s, key, from)
		if i < 0 {
			return "", false
		}
		start := i + len(key)
		if indexFold(s[:min(len(s), start+len(charset))], charset, start) == start {
			if end := runToSemicolon(s, start+len(charset)); end > start+len(charset) {
				return s[start+len(charset) : end], true
			}
		}
		if end := runToSemicolon(s, start); end > start {
			return s[start:end], true
		}
		from = i + 1
	}
}

func plainFileName(s string) string {
	const key = "filename="
	for from := 0; ; {
		i := indexFold(s, key, from)
		if i < 0 {
			return ""
		}
		start := i + len(key)
		if start < len(s) && s[start] == '"' {
			end := start + 1
			for end < len(s) && s[end] != '"' && s[end] != ';' {
				end++
			}
			if end > start+1 && end < len(s) && s[end] == '"' {
				return s[start+1 : end]
			}
		} else {
			end := start
			for end < len(s) && s[end] != '"' && s[end] != ';' {
				end++
			}
			if end > start {
				return s[start:end]
			}
		}
		from = i + 1
	}
}
