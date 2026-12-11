package main

/*
#include <stdlib.h>
#include "sqlite_shim.h"
*/
import "C"

import (
	"crypto/rand"
	"encoding/json"
	"errors"
	"fmt"
	"math"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"time"
	"unicode/utf8"
	"unsafe"
)

const (
	sqlitePragmas = "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -8192; PRAGMA mmap_size = 67108864; PRAGMA wal_autocheckpoint = 4000; PRAGMA journal_size_limit = 67108864;"
	bootstrapSql  = `
CREATE TABLE IF NOT EXISTS _ts_collections (
    name TEXT PRIMARY KEY,
    definition TEXT NOT NULL,
    created_at TEXT NOT NULL,
    updated_at TEXT NOT NULL
);
CREATE TABLE IF NOT EXISTS _ts_oplog (
    seq INTEGER PRIMARY KEY AUTOINCREMENT,
    op_id TEXT NOT NULL UNIQUE,
    origin_node TEXT NOT NULL,
    hlc INTEGER NOT NULL,
    kind TEXT NOT NULL,
    collection TEXT NOT NULL,
    doc_id TEXT,
    payload TEXT NOT NULL,
    created_at TEXT NOT NULL,
    superseded INTEGER NOT NULL DEFAULT 0,
    epoch_hlc INTEGER,
    epoch_origin TEXT
);
CREATE INDEX IF NOT EXISTS idx_ts_oplog_origin_hlc ON _ts_oplog (origin_node, hlc);
CREATE INDEX IF NOT EXISTS idx_ts_oplog_hlc ON _ts_oplog (hlc);
CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_kind ON _ts_oplog (collection, kind);
CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_seq ON _ts_oplog (collection, seq);
CREATE INDEX IF NOT EXISTS idx_ts_oplog_doc ON _ts_oplog (collection, doc_id, hlc);
CREATE TABLE IF NOT EXISTS _ts_doc_versions (
    collection TEXT NOT NULL,
    doc_id TEXT NOT NULL,
    hlc INTEGER NOT NULL,
    origin_node TEXT NOT NULL,
    deleted INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (collection, doc_id)
);
CREATE TABLE IF NOT EXISTS _ts_origin_watermarks (
    origin_node TEXT PRIMARY KEY,
    max_seq INTEGER NOT NULL,
    max_hlc INTEGER NOT NULL,
    updated_at TEXT NOT NULL
);
`
	authorsDdl = `
CREATE TABLE IF NOT EXISTS "col_authors" (
    id TEXT PRIMARY KEY,
    _created_at TEXT NOT NULL,
    _updated_at TEXT NOT NULL,
    "f_name" TEXT NOT NULL CHECK(length("f_name") >= 1 AND length("f_name") <= 120),
    "f_email" TEXT NOT NULL UNIQUE,
    "f_region" TEXT NOT NULL
);
`
	articlesDdl = `
CREATE TABLE IF NOT EXISTS "col_articles" (
    id TEXT PRIMARY KEY,
    _created_at TEXT NOT NULL,
    _updated_at TEXT NOT NULL,
    "f_title" TEXT NOT NULL CHECK(length("f_title") <= 200),
    "f_body" TEXT NOT NULL CHECK(length("f_body") <= 2000),
    "f_category" TEXT NOT NULL,
    "f_score" INTEGER NOT NULL CHECK("f_score" >= 0),
    "f_views" INTEGER DEFAULT 0 CHECK("f_views" >= 0),
    "f_published" INTEGER CHECK("f_published" IN (0, 1)),
    "f_rating" REAL CHECK("f_rating" >= 0 AND "f_rating" <= 5),
    "f_author_id" TEXT NOT NULL REFERENCES "col_authors"(id) ON DELETE CASCADE,
    _extra TEXT NOT NULL DEFAULT '{}'
);
CREATE INDEX IF NOT EXISTS "idx_articles_by_category_score" ON "col_articles" ("f_category", "f_score");
CREATE INDEX IF NOT EXISTS "idx_articles_by_author" ON "col_articles" ("f_author_id");
CREATE VIRTUAL TABLE IF NOT EXISTS "_ts_fts_articles" USING fts5(doc_id UNINDEXED, content);
`
	sqlInsertAuthor   = `INSERT INTO "col_authors" (id, _created_at, _updated_at, "f_name", "f_email", "f_region") VALUES (?1, ?2, ?3, ?4, ?5, ?6);`
	sqlInsertArticle  = `INSERT INTO "col_articles" (id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12) RETURNING rowid;`
	sqlFtsUpsert      = `INSERT OR REPLACE INTO "_ts_fts_articles" (rowid, doc_id, content) VALUES (?1, ?2, ?3);`
	sqlInsertOpLog    = `INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, NULL, NULL);`
	sqlUpsertDocVer   = `INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted) VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT(collection, doc_id) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted = excluded.deleted;`
	sqlUpsertWatermk  = `INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at) VALUES (?1, ?2, ?3, ?4) ON CONFLICT(origin_node) DO UPDATE SET max_seq = MAX(max_seq, excluded.max_seq), max_hlc = MAX(max_hlc, excluded.max_hlc), updated_at = excluded.updated_at;`
	sqlGetArticle     = `SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE id = ?1 LIMIT 1;`
	sqlUpdateArticle  = `UPDATE "col_articles" SET _updated_at = ?1, "f_score" = ?2, "f_views" = ?3 WHERE id = ?4 RETURNING rowid, _created_at, "f_title", "f_body", "f_category", "f_published", "f_rating", "f_author_id", _extra;`
	sqlQueryFiltered  = `SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE "f_category" = ?1 AND "f_score" >= ?2 ORDER BY "f_score" DESC LIMIT ?3;`
	sqlSearchFts      = `SELECT t0.id, t0._created_at, t0._updated_at, t0."f_title", t0."f_body", t0."f_category", t0."f_score", t0."f_views", t0."f_published", t0."f_rating", t0."f_author_id", t0._extra FROM "_ts_fts_articles" f INNER JOIN "col_articles" t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE "_ts_fts_articles" MATCH ?1 ORDER BY bm25("_ts_fts_articles") LIMIT ?2;`
	sqlAggregateGroup = `SELECT "f_category", COUNT(*), AVG("f_score"), SUM("f_views"), MAX("f_rating") FROM "col_articles" GROUP BY "f_category";`
	sqlBeginImmediate = `BEGIN IMMEDIATE;`
	sqlCommit         = `COMMIT;`
	sqlRollback       = `ROLLBACK;`
)

const crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ"

func sqliteVersion() string {
	return C.GoString(C.sqlite3_libversion())
}

type HLC struct {
	mu      sync.Mutex
	lastMs  int64
	counter int64
}

func (c *HLC) Next(nowMs int64) int64 {
	c.mu.Lock()
	if nowMs > c.lastMs {
		c.lastMs = nowMs
		c.counter = 0
	} else {
		c.counter++
	}
	res := (c.lastMs << 16) | (c.counter & 0xFFFF)
	c.mu.Unlock()
	return res
}

type UlidGen struct {
	mu   sync.Mutex
	seed [10]byte
	seq  uint64
}

func NewUlidGen() *UlidGen {
	g := &UlidGen{}
	_, _ = rand.Read(g.seed[:])
	return g
}

func (g *UlidGen) Next(ms uint64) string {
	var buf [26]byte
	buf[0] = crockford[(ms>>45)&31]
	buf[1] = crockford[(ms>>40)&31]
	buf[2] = crockford[(ms>>35)&31]
	buf[3] = crockford[(ms>>30)&31]
	buf[4] = crockford[(ms>>25)&31]
	buf[5] = crockford[(ms>>20)&31]
	buf[6] = crockford[(ms>>15)&31]
	buf[7] = crockford[(ms>>10)&31]
	buf[8] = crockford[(ms>>5)&31]
	buf[9] = crockford[ms&31]

	g.mu.Lock()
	g.seq++
	s := g.seq
	var r [10]byte
	copy(r[:], g.seed[:])
	g.mu.Unlock()

	r[9] ^= byte(s)
	r[8] ^= byte(s >> 8)
	r[7] ^= byte(s >> 16)
	r[6] ^= byte(s >> 24)
	r[5] ^= byte(s >> 32)

	buf[10] = crockford[(r[0]&248)>>3]
	buf[11] = crockford[((r[0]&7)<<2)|((r[1]&192)>>6)]
	buf[12] = crockford[(r[1]&62)>>1]
	buf[13] = crockford[((r[1]&1)<<4)|((r[2]&240)>>4)]
	buf[14] = crockford[((r[2]&15)<<1)|((r[3]&128)>>7)]
	buf[15] = crockford[(r[3]&124)>>2]
	buf[16] = crockford[((r[3]&3)<<3)|((r[4]&224)>>5)]
	buf[17] = crockford[r[4]&31]
	buf[18] = crockford[(r[5]&248)>>3]
	buf[19] = crockford[((r[5]&7)<<2)|((r[6]&192)>>6)]
	buf[20] = crockford[(r[6]&62)>>1]
	buf[21] = crockford[((r[6]&1)<<4)|((r[7]&240)>>4)]
	buf[22] = crockford[((r[7]&15)<<1)|((r[8]&128)>>7)]
	buf[23] = crockford[(r[8]&124)>>2]
	buf[24] = crockford[((r[8]&3)<<3)|((r[9]&224)>>5)]
	buf[25] = crockford[r[9]&31]
	return string(buf[:])
}

type SqliteConn struct {
	db    *C.sqlite3
	stmts map[string]*C.sqlite3_stmt
}

func openSqlite(path string, readOnly bool) (*SqliteConn, error) {
	cPath := C.CString(path)
	defer C.free(unsafe.Pointer(cPath))

	flags := C.int(C.SQLITE_OPEN_READWRITE | C.SQLITE_OPEN_CREATE | C.SQLITE_OPEN_NOMUTEX)
	if readOnly {
		flags = C.int(C.SQLITE_OPEN_READONLY | C.SQLITE_OPEN_NOMUTEX)
	}

	var db *C.sqlite3
	if rc := C.sqlite3_open_v2(cPath, &db, flags, nil); rc != C.SQLITE_OK {
		if db != nil {
			msg := C.GoString(C.sqlite3_errmsg(db))
			C.sqlite3_close_v2(db)
			return nil, fmt.Errorf("sqlite3_open_v2: %s", msg)
		}
		return nil, fmt.Errorf("sqlite3_open_v2 failed: %d", int(rc))
	}

	conn := &SqliteConn{db: db, stmts: make(map[string]*C.sqlite3_stmt, 16)}
	if !readOnly {
		if err := conn.exec("PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = WAL;"); err != nil {
			conn.close()
			return nil, err
		}
	}
	if err := conn.exec(sqlitePragmas); err != nil {
		conn.close()
		return nil, err
	}
	return conn, nil
}

func (c *SqliteConn) exec(sql string) error {
	cSql := C.CString(sql)
	defer C.free(unsafe.Pointer(cSql))
	var errMsg *C.char
	if rc := C.sqlite3_exec(c.db, cSql, nil, nil, &errMsg); rc != C.SQLITE_OK {
		msg := ""
		if errMsg != nil {
			msg = C.GoString(errMsg)
			C.sqlite3_free(unsafe.Pointer(errMsg))
		}
		return fmt.Errorf("sqlite3_exec(%d): %s", int(rc), msg)
	}
	return nil
}

func (c *SqliteConn) prepare(sql string) (*C.sqlite3_stmt, error) {
	if s, ok := c.stmts[sql]; ok {
		return s, nil
	}
	cSql := C.CString(sql)
	defer C.free(unsafe.Pointer(cSql))
	var stmt *C.sqlite3_stmt
	if rc := C.sqlite3_prepare_v2(c.db, cSql, C.int(len(sql)), &stmt, nil); rc != C.SQLITE_OK {
		return nil, fmt.Errorf("sqlite3_prepare_v2(%d): %s", int(rc), C.GoString(C.sqlite3_errmsg(c.db)))
	}
	c.stmts[sql] = stmt
	return stmt, nil
}

func (c *SqliteConn) close() {
	for _, s := range c.stmts {
		C.sqlite3_finalize(s)
	}
	c.stmts = nil
	if c.db != nil {
		C.sqlite3_close_v2(c.db)
		c.db = nil
	}
}

func bindText(stmt *C.sqlite3_stmt, idx int, s string) {
	if len(s) == 0 {
		C.ts_bind_text_copy(stmt, C.int(idx), nil, 0)
		return
	}
	ptr := (*C.char)(unsafe.Pointer(unsafe.StringData(s)))
	C.ts_bind_text_copy(stmt, C.int(idx), ptr, C.int(len(s)))
}

func colString(stmt *C.sqlite3_stmt, col int) string {
	n := C.sqlite3_column_bytes(stmt, C.int(col))
	if n <= 0 {
		return ""
	}
	ptr := C.sqlite3_column_text(stmt, C.int(col))
	return C.GoStringN((*C.char)(unsafe.Pointer(ptr)), n)
}

type AuthorInput struct {
	Name   string `json:"name"`
	Email  string `json:"email"`
	Region string `json:"region"`
}

type ArticleInput struct {
	Title     string   `json:"title"`
	Body      string   `json:"body"`
	Category  string   `json:"category"`
	Score     int64    `json:"score"`
	Views     *int64   `json:"views"`
	Published *bool    `json:"published"`
	Rating    *float64 `json:"rating"`
	AuthorId  string   `json:"author_id"`
}

type ArticlePatch struct {
	Score *int64 `json:"score"`
	Views *int64 `json:"views"`
}

type ArticleData struct {
	Title     string   `json:"title"`
	Body      string   `json:"body"`
	Category  string   `json:"category"`
	Score     int64    `json:"score"`
	Views     int64    `json:"views"`
	Published bool     `json:"published"`
	Rating    *float64 `json:"rating,omitempty"`
	AuthorId  string   `json:"author_id"`
}

type StoredArticle struct {
	Id        string      `json:"id"`
	CreatedAt string      `json:"createdAt"`
	UpdatedAt string      `json:"updatedAt"`
	Data      ArticleData `json:"data"`
}

type QueryResp struct {
	Items  []StoredArticle `json:"items"`
	Total  int64           `json:"total"`
	Limit  int             `json:"limit"`
	Offset int             `json:"offset"`
}

type AggRow struct {
	Category  string  `json:"category"`
	Count     int64   `json:"count"`
	AvgScore  float64 `json:"avg_score"`
	SumViews  int64   `json:"sum_views"`
	MaxRating float64 `json:"max_rating"`
}

type AggResp struct {
	Rows []AggRow `json:"rows"`
}

type TxResultItem struct {
	Op         string         `json:"op"`
	Collection string         `json:"collection"`
	Id         string         `json:"id"`
	Document   *StoredArticle `json:"document,omitempty"`
}

type TxResp struct {
	Results []TxResultItem `json:"results"`
}

type DbHandle struct {
	path    string
	writeMu sync.Mutex
	writer  *SqliteConn
	readers chan *SqliteConn
	nodeId  string
	clock   *HLC
	ulids   *UlidGen
}

type Engine struct {
	dataDir string
	nodeId  string
	mu      sync.Mutex
	dbs     map[string]*DbHandle
	clock   *HLC
	ulids   *UlidGen
}

func NewEngine(dataDir, nodeId string) (*Engine, error) {
	if err := os.MkdirAll(filepath.Join(dataDir, "dbs"), 0o755); err != nil {
		return nil, err
	}
	return &Engine{
		dataDir: dataDir,
		nodeId:  nodeId,
		dbs:     make(map[string]*DbHandle),
		clock:   &HLC{},
		ulids:   NewUlidGen(),
	}, nil
}

func (e *Engine) OpenDatabase(key string) (*DbHandle, error) {
	e.mu.Lock()
	defer e.mu.Unlock()
	if h, ok := e.dbs[key]; ok {
		return h, nil
	}
	p := filepath.Join(e.dataDir, "dbs", key+".db")
	w, err := openSqlite(p, false)
	if err != nil {
		return nil, err
	}
	if err := w.exec(bootstrapSql); err != nil {
		w.close()
		return nil, err
	}
	if err := w.exec(authorsDdl); err != nil {
		w.close()
		return nil, err
	}
	if err := w.exec(articlesDdl); err != nil {
		w.close()
		return nil, err
	}
	pool := make(chan *SqliteConn, 16)
	for range 12 {
		r, err := openSqlite(p, true)
		if err != nil {
			w.close()
			return nil, err
		}
		pool <- r
	}
	h := &DbHandle{
		path:    p,
		writer:  w,
		readers: pool,
		nodeId:  e.nodeId,
		clock:   e.clock,
		ulids:   e.ulids,
	}
	e.dbs[key] = h
	return h, nil
}

func (e *Engine) Close() {
	e.mu.Lock()
	defer e.mu.Unlock()
	for _, h := range e.dbs {
		h.writer.close()
		close(h.readers)
		for r := range h.readers {
			r.close()
		}
	}
	e.dbs = nil
}

func formatNow(t time.Time) string {
	return t.UTC().Format("2006-01-02T15:04:05.0000000Z")
}

func validateArticle(in *ArticleInput) error {
	if len(in.Title) == 0 || len(in.Title) > 200 || strings.IndexByte(in.Title, 0) >= 0 {
		return errors.New("invalid title")
	}
	if len(in.Body) == 0 || len(in.Body) > 2000 || strings.IndexByte(in.Body, 0) >= 0 {
		return errors.New("invalid body")
	}
	if len(in.Category) == 0 || strings.IndexByte(in.Category, 0) >= 0 {
		return errors.New("invalid category")
	}
	if in.Score < 0 {
		return errors.New("invalid score")
	}
	if in.Views != nil && *in.Views < 0 {
		return errors.New("invalid views")
	}
	if in.Rating != nil && (math.IsNaN(*in.Rating) || math.IsInf(*in.Rating, 0) || *in.Rating < 0 || *in.Rating > 5) {
		return errors.New("invalid rating")
	}
	if len(in.AuthorId) == 0 {
		return errors.New("invalid author_id")
	}
	return nil
}

func (h *DbHandle) appendOpLog(collection, kind, docId, payload, now string, hlc int64) (int64, error) {
	opStmt, err := h.writer.prepare(sqlInsertOpLog)
	if err != nil {
		return 0, err
	}
	opId := h.ulids.Next(uint64(time.Now().UnixMilli()))
	bindText(opStmt, 1, opId)
	bindText(opStmt, 2, h.nodeId)
	C.sqlite3_bind_int64(opStmt, 3, C.int64_t(hlc))
	bindText(opStmt, 4, kind)
	bindText(opStmt, 5, collection)
	bindText(opStmt, 6, docId)
	bindText(opStmt, 7, payload)
	bindText(opStmt, 8, now)
	rc := C.sqlite3_step(opStmt)
	C.sqlite3_reset(opStmt)
	if rc != C.SQLITE_DONE {
		return 0, fmt.Errorf("oplog insert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	seq := int64(C.sqlite3_last_insert_rowid(h.writer.db))

	verStmt, err := h.writer.prepare(sqlUpsertDocVer)
	if err != nil {
		return 0, err
	}
	bindText(verStmt, 1, collection)
	bindText(verStmt, 2, docId)
	C.sqlite3_bind_int64(verStmt, 3, C.int64_t(hlc))
	bindText(verStmt, 4, h.nodeId)
	C.sqlite3_bind_int64(verStmt, 5, 0)
	rc = C.sqlite3_step(verStmt)
	C.sqlite3_reset(verStmt)
	if rc != C.SQLITE_DONE {
		return 0, fmt.Errorf("doc_versions upsert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	return seq, nil
}

func (h *DbHandle) upsertWatermark(maxSeq, maxHlc int64, now string) error {
	wmStmt, err := h.writer.prepare(sqlUpsertWatermk)
	if err != nil {
		return err
	}
	bindText(wmStmt, 1, h.nodeId)
	C.sqlite3_bind_int64(wmStmt, 2, C.int64_t(maxSeq))
	C.sqlite3_bind_int64(wmStmt, 3, C.int64_t(maxHlc))
	bindText(wmStmt, 4, now)
	rc := C.sqlite3_step(wmStmt)
	C.sqlite3_reset(wmStmt)
	if rc != C.SQLITE_DONE {
		return fmt.Errorf("watermark upsert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	return nil
}

func (h *DbHandle) InsertAuthor(raw []byte) (string, error) {
	if !utf8.Valid(raw) {
		return "", errors.New("invalid utf8")
	}
	var in AuthorInput
	if err := json.Unmarshal(raw, &in); err != nil {
		return "", err
	}
	h.writeMu.Lock()
	defer h.writeMu.Unlock()

	nowTime := time.Now().UTC()
	now := formatNow(nowTime)
	id := h.ulids.Next(uint64(nowTime.UnixMilli()))
	hlc := h.clock.Next(nowTime.UnixMilli())

	if err := h.writer.exec(sqlBeginImmediate); err != nil {
		return "", err
	}
	stmt, err := h.writer.prepare(sqlInsertAuthor)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", err
	}
	bindText(stmt, 1, id)
	bindText(stmt, 2, now)
	bindText(stmt, 3, now)
	bindText(stmt, 4, in.Name)
	bindText(stmt, 5, in.Email)
	bindText(stmt, 6, in.Region)
	rc := C.sqlite3_step(stmt)
	C.sqlite3_reset(stmt)
	if rc != C.SQLITE_DONE {
		_ = h.writer.exec(sqlRollback)
		return "", fmt.Errorf("insert author: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	seq, err := h.appendOpLog("authors", "doc.insert", id, string(raw), now, hlc)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", err
	}
	if err := h.upsertWatermark(seq, hlc, now); err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", err
	}
	if err := h.writer.exec(sqlCommit); err != nil {
		return "", err
	}
	return id, nil
}

func (h *DbHandle) InsertArticle(raw []byte) (string, []byte, error) {
	if !utf8.Valid(raw) {
		return "", nil, errors.New("invalid utf8")
	}
	var in ArticleInput
	if err := json.Unmarshal(raw, &in); err != nil {
		return "", nil, err
	}
	if err := validateArticle(&in); err != nil {
		return "", nil, err
	}
	views := int64(0)
	if in.Views != nil {
		views = *in.Views
	}
	pub := true
	if in.Published != nil {
		pub = *in.Published
	}
	pubInt := int64(0)
	if pub {
		pubInt = 1
	}

	h.writeMu.Lock()
	defer h.writeMu.Unlock()

	nowTime := time.Now().UTC()
	now := formatNow(nowTime)
	id := h.ulids.Next(uint64(nowTime.UnixMilli()))
	hlc := h.clock.Next(nowTime.UnixMilli())

	if err := h.writer.exec(sqlBeginImmediate); err != nil {
		return "", nil, err
	}
	stmt, err := h.writer.prepare(sqlInsertArticle)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", nil, err
	}
	bindText(stmt, 1, id)
	bindText(stmt, 2, now)
	bindText(stmt, 3, now)
	bindText(stmt, 4, in.Title)
	bindText(stmt, 5, in.Body)
	bindText(stmt, 6, in.Category)
	C.sqlite3_bind_int64(stmt, 7, C.int64_t(in.Score))
	C.sqlite3_bind_int64(stmt, 8, C.int64_t(views))
	C.sqlite3_bind_int64(stmt, 9, C.int64_t(pubInt))
	if in.Rating != nil {
		C.sqlite3_bind_double(stmt, 10, C.double(*in.Rating))
	} else {
		C.sqlite3_bind_null(stmt, 10)
	}
	bindText(stmt, 11, in.AuthorId)
	bindText(stmt, 12, "{}")

	rc := C.sqlite3_step(stmt)
	var rowid int64
	if rc == C.SQLITE_ROW {
		rowid = int64(C.sqlite3_column_int64(stmt, 0))
		rc = C.sqlite3_step(stmt)
	}
	C.sqlite3_reset(stmt)
	if rc != C.SQLITE_DONE {
		_ = h.writer.exec(sqlRollback)
		return "", nil, fmt.Errorf("insert article: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}

	ftsStmt, err := h.writer.prepare(sqlFtsUpsert)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", nil, err
	}
	C.sqlite3_bind_int64(ftsStmt, 1, C.int64_t(rowid))
	bindText(ftsStmt, 2, id)
	bindText(ftsStmt, 3, in.Title+"\n"+in.Body)
	rc = C.sqlite3_step(ftsStmt)
	C.sqlite3_reset(ftsStmt)
	if rc != C.SQLITE_DONE {
		_ = h.writer.exec(sqlRollback)
		return "", nil, fmt.Errorf("fts upsert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}

	doc := StoredArticle{
		Id:        id,
		CreatedAt: now,
		UpdatedAt: now,
		Data: ArticleData{
			Title:     in.Title,
			Body:      in.Body,
			Category:  in.Category,
			Score:     in.Score,
			Views:     views,
			Published: pub,
			Rating:    in.Rating,
			AuthorId:  in.AuthorId,
		},
	}
	outBytes, err := json.Marshal(&doc)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", nil, err
	}
	seq, err := h.appendOpLog("articles", "doc.insert", id, string(outBytes), now, hlc)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", nil, err
	}
	if err := h.upsertWatermark(seq, hlc, now); err != nil {
		_ = h.writer.exec(sqlRollback)
		return "", nil, err
	}
	if err := h.writer.exec(sqlCommit); err != nil {
		return "", nil, err
	}
	return id, outBytes, nil
}

func (h *DbHandle) BulkInsertArticles(payloads [][]byte) ([]string, []byte, error) {
	parsed := make([]ArticleInput, len(payloads))
	for i, raw := range payloads {
		if !utf8.Valid(raw) {
			return nil, nil, errors.New("invalid utf8")
		}
		if err := json.Unmarshal(raw, &parsed[i]); err != nil {
			return nil, nil, err
		}
		if err := validateArticle(&parsed[i]); err != nil {
			return nil, nil, err
		}
	}

	h.writeMu.Lock()
	defer h.writeMu.Unlock()

	nowTime := time.Now().UTC()
	now := formatNow(nowTime)
	ms := uint64(nowTime.UnixMilli())

	if err := h.writer.exec(sqlBeginImmediate); err != nil {
		return nil, nil, err
	}
	stmt, err := h.writer.prepare(sqlInsertArticle)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return nil, nil, err
	}
	ftsStmt, err := h.writer.prepare(sqlFtsUpsert)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return nil, nil, err
	}

	ids := make([]string, len(parsed))
	results := make([]TxResultItem, len(parsed))
	var maxSeq, maxHlc int64

	for i := range parsed {
		in := &parsed[i]
		id := h.ulids.Next(ms)
		hlc := h.clock.Next(nowTime.UnixMilli())
		views := int64(0)
		if in.Views != nil {
			views = *in.Views
		}
		pub := true
		if in.Published != nil {
			pub = *in.Published
		}
		pubInt := int64(0)
		if pub {
			pubInt = 1
		}

		bindText(stmt, 1, id)
		bindText(stmt, 2, now)
		bindText(stmt, 3, now)
		bindText(stmt, 4, in.Title)
		bindText(stmt, 5, in.Body)
		bindText(stmt, 6, in.Category)
		C.sqlite3_bind_int64(stmt, 7, C.int64_t(in.Score))
		C.sqlite3_bind_int64(stmt, 8, C.int64_t(views))
		C.sqlite3_bind_int64(stmt, 9, C.int64_t(pubInt))
		if in.Rating != nil {
			C.sqlite3_bind_double(stmt, 10, C.double(*in.Rating))
		} else {
			C.sqlite3_bind_null(stmt, 10)
		}
		bindText(stmt, 11, in.AuthorId)
		bindText(stmt, 12, "{}")

		rc := C.sqlite3_step(stmt)
		var rowid int64
		if rc == C.SQLITE_ROW {
			rowid = int64(C.sqlite3_column_int64(stmt, 0))
			rc = C.sqlite3_step(stmt)
		}
		C.sqlite3_reset(stmt)
		if rc != C.SQLITE_DONE {
			_ = h.writer.exec(sqlRollback)
			return nil, nil, fmt.Errorf("bulk insert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
		}

		C.sqlite3_bind_int64(ftsStmt, 1, C.int64_t(rowid))
		bindText(ftsStmt, 2, id)
		bindText(ftsStmt, 3, in.Title+"\n"+in.Body)
		rc = C.sqlite3_step(ftsStmt)
		C.sqlite3_reset(ftsStmt)
		if rc != C.SQLITE_DONE {
			_ = h.writer.exec(sqlRollback)
			return nil, nil, fmt.Errorf("bulk fts: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
		}

		doc := StoredArticle{
			Id:        id,
			CreatedAt: now,
			UpdatedAt: now,
			Data: ArticleData{
				Title:     in.Title,
				Body:      in.Body,
				Category:  in.Category,
				Score:     in.Score,
				Views:     views,
				Published: pub,
				Rating:    in.Rating,
				AuthorId:  in.AuthorId,
			},
		}
		docJson, err := json.Marshal(&doc)
		if err != nil {
			_ = h.writer.exec(sqlRollback)
			return nil, nil, err
		}
		seq, err := h.appendOpLog("articles", "doc.insert", id, string(docJson), now, hlc)
		if err != nil {
			_ = h.writer.exec(sqlRollback)
			return nil, nil, err
		}
		if seq > maxSeq {
			maxSeq = seq
		}
		if hlc > maxHlc {
			maxHlc = hlc
		}
		ids[i] = id
		results[i] = TxResultItem{
			Op:         "Create",
			Collection: "articles",
			Id:         id,
			Document:   &doc,
		}
	}

	if err := h.upsertWatermark(maxSeq, maxHlc, now); err != nil {
		_ = h.writer.exec(sqlRollback)
		return nil, nil, err
	}
	if err := h.writer.exec(sqlCommit); err != nil {
		return nil, nil, err
	}
	respBytes, err := json.Marshal(&TxResp{Results: results})
	return ids, respBytes, err
}

func readArticleRow(stmt *C.sqlite3_stmt) StoredArticle {
	var rating *float64
	if C.sqlite3_column_type(stmt, 9) != C.SQLITE_NULL {
		v := float64(C.sqlite3_column_double(stmt, 9))
		rating = &v
	}
	return StoredArticle{
		Id:        colString(stmt, 0),
		CreatedAt: colString(stmt, 1),
		UpdatedAt: colString(stmt, 2),
		Data: ArticleData{
			Title:     colString(stmt, 3),
			Body:      colString(stmt, 4),
			Category:  colString(stmt, 5),
			Score:     int64(C.sqlite3_column_int64(stmt, 6)),
			Views:     int64(C.sqlite3_column_int64(stmt, 7)),
			Published: C.sqlite3_column_int64(stmt, 8) != 0,
			Rating:    rating,
			AuthorId:  colString(stmt, 10),
		},
	}
}

func (h *DbHandle) GetArticle(id string) ([]byte, error) {
	r := <-h.readers
	defer func() { h.readers <- r }()

	stmt, err := r.prepare(sqlGetArticle)
	if err != nil {
		return nil, err
	}
	bindText(stmt, 1, id)
	rc := C.sqlite3_step(stmt)
	if rc != C.SQLITE_ROW {
		C.sqlite3_reset(stmt)
		return nil, errors.New("not found")
	}
	doc := readArticleRow(stmt)
	C.sqlite3_reset(stmt)
	return json.Marshal(&doc)
}

func (h *DbHandle) UpdateArticlePartial(id string, raw []byte) ([]byte, error) {
	if !utf8.Valid(raw) {
		return nil, errors.New("invalid utf8")
	}
	var patch ArticlePatch
	if err := json.Unmarshal(raw, &patch); err != nil {
		return nil, err
	}
	if patch.Score == nil || *patch.Score < 0 || patch.Views == nil || *patch.Views < 0 {
		return nil, errors.New("invalid patch")
	}

	h.writeMu.Lock()
	defer h.writeMu.Unlock()

	nowTime := time.Now().UTC()
	now := formatNow(nowTime)
	hlc := h.clock.Next(nowTime.UnixMilli())

	if err := h.writer.exec(sqlBeginImmediate); err != nil {
		return nil, err
	}
	stmt, err := h.writer.prepare(sqlUpdateArticle)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return nil, err
	}
	bindText(stmt, 1, now)
	C.sqlite3_bind_int64(stmt, 2, C.int64_t(*patch.Score))
	C.sqlite3_bind_int64(stmt, 3, C.int64_t(*patch.Views))
	bindText(stmt, 4, id)

	rc := C.sqlite3_step(stmt)
	if rc != C.SQLITE_ROW {
		C.sqlite3_reset(stmt)
		_ = h.writer.exec(sqlRollback)
		return nil, errors.New("not found")
	}
	var rating *float64
	if C.sqlite3_column_type(stmt, 6) != C.SQLITE_NULL {
		v := float64(C.sqlite3_column_double(stmt, 6))
		rating = &v
	}
	doc := StoredArticle{
		Id:        id,
		CreatedAt: colString(stmt, 1),
		UpdatedAt: now,
		Data: ArticleData{
			Title:     colString(stmt, 2),
			Body:      colString(stmt, 3),
			Category:  colString(stmt, 4),
			Score:     *patch.Score,
			Views:     *patch.Views,
			Published: C.sqlite3_column_int64(stmt, 5) != 0,
			Rating:    rating,
			AuthorId:  colString(stmt, 7),
		},
	}
	rc = C.sqlite3_step(stmt)
	C.sqlite3_reset(stmt)
	if rc != C.SQLITE_DONE {
		_ = h.writer.exec(sqlRollback)
		return nil, fmt.Errorf("update article: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}

	outBytes, err := json.Marshal(&doc)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return nil, err
	}
	seq, err := h.appendOpLog("articles", "doc.update", id, string(outBytes), now, hlc)
	if err != nil {
		_ = h.writer.exec(sqlRollback)
		return nil, err
	}
	if err := h.upsertWatermark(seq, hlc, now); err != nil {
		_ = h.writer.exec(sqlRollback)
		return nil, err
	}
	if err := h.writer.exec(sqlCommit); err != nil {
		return nil, err
	}
	return outBytes, nil
}

func (h *DbHandle) QueryFilteredSort(category string, minScore int64, limit int) ([]byte, int, error) {
	r := <-h.readers
	defer func() { h.readers <- r }()

	stmt, err := r.prepare(sqlQueryFiltered)
	if err != nil {
		return nil, 0, err
	}
	bindText(stmt, 1, category)
	C.sqlite3_bind_int64(stmt, 2, C.int64_t(minScore))
	C.sqlite3_bind_int64(stmt, 3, C.int64_t(limit))

	items := make([]StoredArticle, 0, limit)
	for {
		rc := C.sqlite3_step(stmt)
		if rc == C.SQLITE_ROW {
			items = append(items, readArticleRow(stmt))
			continue
		}
		C.sqlite3_reset(stmt)
		if rc != C.SQLITE_DONE {
			return nil, 0, fmt.Errorf("query: %s", C.GoString(C.sqlite3_errmsg(r.db)))
		}
		break
	}
	resp, err := json.Marshal(&QueryResp{Items: items, Total: -1, Limit: limit, Offset: 0})
	return resp, len(items), err
}

func (h *DbHandle) SearchFts(query string, limit int) ([]byte, int, error) {
	r := <-h.readers
	defer func() { h.readers <- r }()

	stmt, err := r.prepare(sqlSearchFts)
	if err != nil {
		return nil, 0, err
	}
	bindText(stmt, 1, query)
	C.sqlite3_bind_int64(stmt, 2, C.int64_t(limit))

	items := make([]StoredArticle, 0, limit)
	for {
		rc := C.sqlite3_step(stmt)
		if rc == C.SQLITE_ROW {
			items = append(items, readArticleRow(stmt))
			continue
		}
		C.sqlite3_reset(stmt)
		if rc != C.SQLITE_DONE {
			return nil, 0, fmt.Errorf("search: %s", C.GoString(C.sqlite3_errmsg(r.db)))
		}
		break
	}
	resp, err := json.Marshal(&QueryResp{Items: items, Total: -1, Limit: limit, Offset: 0})
	return resp, len(items), err
}

func (h *DbHandle) AggregateGroupBy() ([]byte, int, error) {
	r := <-h.readers
	defer func() { h.readers <- r }()

	stmt, err := r.prepare(sqlAggregateGroup)
	if err != nil {
		return nil, 0, err
	}
	rows := make([]AggRow, 0, 8)
	for {
		rc := C.sqlite3_step(stmt)
		if rc == C.SQLITE_ROW {
			rows = append(rows, AggRow{
				Category:  colString(stmt, 0),
				Count:     int64(C.sqlite3_column_int64(stmt, 1)),
				AvgScore:  float64(C.sqlite3_column_double(stmt, 2)),
				SumViews:  int64(C.sqlite3_column_int64(stmt, 3)),
				MaxRating: float64(C.sqlite3_column_double(stmt, 4)),
			})
			continue
		}
		C.sqlite3_reset(stmt)
		if rc != C.SQLITE_DONE {
			return nil, 0, fmt.Errorf("aggregate: %s", C.GoString(C.sqlite3_errmsg(r.db)))
		}
		break
	}
	resp, err := json.Marshal(&AggResp{Rows: rows})
	return resp, len(rows), err
}
