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
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unicode/utf8"
	"unsafe"
)

const (
	readerPoolSize    = 8
	sqliteInitPragmas = "PRAGMA auto_vacuum = NONE; PRAGMA journal_mode = WAL;"
	sqlitePragmas     = "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -8192; PRAGMA mmap_size = 67108864; PRAGMA wal_autocheckpoint = 4000; PRAGMA journal_size_limit = 67108864;"
	bootstrapSql      = `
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
CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_kind ON _ts_oplog (collection, kind) WHERE kind NOT IN ('doc_insert', 'doc_update', 'doc_upsert', 'doc_delete');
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
CREATE INDEX IF NOT EXISTS "idx_articles_by_category_score" ON "col_articles" ("f_category", "f_score", id);
CREATE INDEX IF NOT EXISTS "idx_articles_by_author" ON "col_articles" ("f_author_id", id);
CREATE INDEX IF NOT EXISTS "idx_articles_created" ON "col_articles" (_created_at, id);
CREATE VIRTUAL TABLE IF NOT EXISTS "_ts_fts_articles" USING fts5(doc_id UNINDEXED, content);
`
	sqlInsertAuthor   = `INSERT INTO "col_authors" (id, _created_at, _updated_at, "f_name", "f_email", "f_region") VALUES (?1, ?2, ?3, ?4, ?5, ?6);`
	sqlInsertArticle  = `INSERT INTO "col_articles" (id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12);`
	sqlFtsUpsert      = `INSERT OR REPLACE INTO "_ts_fts_articles" (rowid, doc_id, content) VALUES (?1, ?2, ?3);`
	sqlInsertOpLog    = `INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, NULL, NULL);`
	sqlUpsertDocVer   = `INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted) VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT(collection, doc_id) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted = excluded.deleted;`
	sqlGetArticle     = `SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE id = ?1 LIMIT 1;`
	sqlUpdateArticle  = `UPDATE "col_articles" SET _updated_at = ?1, "f_score" = ?2, "f_views" = ?3 WHERE id = ?4 RETURNING rowid, _created_at, "f_title", "f_body", "f_category", "f_published", "f_rating", "f_author_id", _extra;`
	sqlQueryFiltered  = `SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE "f_category" = ?1 AND "f_score" >= ?2 ORDER BY "f_score" DESC, id DESC LIMIT ?3;`
	sqlSearchFts      = `SELECT t0.id, t0._created_at, t0._updated_at, t0."f_title", t0."f_body", t0."f_category", t0."f_score", t0."f_views", t0."f_published", t0."f_rating", t0."f_author_id", t0._extra FROM "_ts_fts_articles" f INNER JOIN "col_articles" t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE "_ts_fts_articles" MATCH ?1 ORDER BY f.rank ASC LIMIT ?2;`
	sqlAggregateGroup = `SELECT "f_category", COUNT(*), AVG("f_score"), SUM("f_views"), MAX("f_rating") FROM "col_articles" GROUP BY "f_category" ORDER BY "f_category";`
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

func (g *UlidGen) NextBuf(ms uint64, buf *[26]byte) {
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
}

func (g *UlidGen) Next(ms uint64) string {
	var buf [26]byte
	g.NextBuf(ms, &buf)
	return string(buf[:])
}

type SqliteConn struct {
	db                 *C.sqlite3
	stmts              map[string]*C.sqlite3_stmt
	stmtGetArticle     *C.sqlite3_stmt
	stmtQueryFiltered  *C.sqlite3_stmt
	stmtSearchFts      *C.sqlite3_stmt
	stmtAggregateGroup *C.sqlite3_stmt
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
		if err := conn.exec(sqliteInitPragmas); err != nil {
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

func (c *SqliteConn) prepareReaderStmts() error {
	var err error
	if c.stmtGetArticle, err = c.prepare(sqlGetArticle); err != nil {
		return err
	}
	if c.stmtQueryFiltered, err = c.prepare(sqlQueryFiltered); err != nil {
		return err
	}
	if c.stmtSearchFts, err = c.prepare(sqlSearchFts); err != nil {
		return err
	}
	if c.stmtAggregateGroup, err = c.prepare(sqlAggregateGroup); err != nil {
		return err
	}
	return nil
}

func (c *SqliteConn) close() {
	for _, s := range c.stmts {
		C.sqlite3_finalize(s)
	}
	c.stmts = nil
	c.stmtGetArticle = nil
	c.stmtQueryFiltered = nil
	c.stmtSearchFts = nil
	c.stmtAggregateGroup = nil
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

func bindBytes(stmt *C.sqlite3_stmt, idx int, b []byte) {
	if len(b) == 0 {
		C.ts_bind_text_copy(stmt, C.int(idx), nil, 0)
		return
	}
	ptr := (*C.char)(unsafe.Pointer(unsafe.SliceData(b)))
	C.ts_bind_text_copy(stmt, C.int(idx), ptr, C.int(len(b)))
}

func appendJsonString(dst []byte, s string) []byte {
	dst = append(dst, '"')
	start := 0
	for i := 0; i < len(s); i++ {
		c := s[i]
		if c >= 0x20 && c != '"' && c != '\\' {
			continue
		}
		if i > start {
			dst = append(dst, s[start:i]...)
		}
		dst = appendJsonEscapedByte(dst, c)
		start = i + 1
	}
	if start < len(s) {
		dst = append(dst, s[start:]...)
	}
	return append(dst, '"')
}

func appendJsonStringBytes(dst, s []byte) []byte {
	dst = append(dst, '"')
	start := 0
	for i := 0; i < len(s); i++ {
		c := s[i]
		if c >= 0x20 && c != '"' && c != '\\' {
			continue
		}
		if i > start {
			dst = append(dst, s[start:i]...)
		}
		dst = appendJsonEscapedByte(dst, c)
		start = i + 1
	}
	if start < len(s) {
		dst = append(dst, s[start:]...)
	}
	return append(dst, '"')
}

func appendJsonEscapedByte(dst []byte, c byte) []byte {
	switch c {
	case '"':
		return append(dst, '\\', '"')
	case '\\':
		return append(dst, '\\', '\\')
	case '\b':
		return append(dst, '\\', 'b')
	case '\f':
		return append(dst, '\\', 'f')
	case '\n':
		return append(dst, '\\', 'n')
	case '\r':
		return append(dst, '\\', 'r')
	case '\t':
		return append(dst, '\\', 't')
	default:
		const hex = "0123456789abcdef"
		return append(dst, '\\', 'u', '0', '0', hex[c>>4], hex[c&0x0f])
	}
}

func appendJsonFloat(dst []byte, v float64) []byte {
	if math.IsNaN(v) || math.IsInf(v, 0) {
		return append(dst, '0')
	}
	return strconv.AppendFloat(dst, v, 'g', -1, 64)
}

func appendColJsonString(dst []byte, stmt *C.sqlite3_stmt, col C.int) []byte {
	var n C.int
	ptr := C.ts_column_text_len(stmt, col, &n)
	if n <= 0 || ptr == nil {
		return append(dst, '"', '"')
	}
	b := unsafe.Slice((*byte)(unsafe.Pointer(ptr)), int(n))
	return appendJsonStringBytes(dst, b)
}

func appendArticleJson(dst []byte, id string, createdAt, updatedAt []byte, title, body, category string, score, views int64, published bool, rating *float64, authorId string) []byte {
	dst = append(dst, "{\"id\":"...)
	dst = appendJsonString(dst, id)
	dst = append(dst, ",\"createdAt\":"...)
	dst = appendJsonStringBytes(dst, createdAt)
	dst = append(dst, ",\"updatedAt\":"...)
	dst = appendJsonStringBytes(dst, updatedAt)
	dst = append(dst, ",\"data\":{\"title\":"...)
	dst = appendJsonString(dst, title)
	dst = append(dst, ",\"body\":"...)
	dst = appendJsonString(dst, body)
	dst = append(dst, ",\"category\":"...)
	dst = appendJsonString(dst, category)
	dst = append(dst, ",\"score\":"...)
	dst = strconv.AppendInt(dst, score, 10)
	dst = append(dst, ",\"views\":"...)
	dst = strconv.AppendInt(dst, views, 10)
	dst = append(dst, ",\"published\":"...)
	if published {
		dst = append(dst, "true"...)
	} else {
		dst = append(dst, "false"...)
	}
	if rating != nil {
		dst = append(dst, ",\"rating\":"...)
		dst = appendJsonFloat(dst, *rating)
	}
	dst = append(dst, ",\"author_id\":"...)
	dst = appendJsonString(dst, authorId)
	return append(dst, "}}"...)
}

func appendArticleRowJson(dst []byte, stmt *C.sqlite3_stmt) []byte {
	dst = append(dst, "{\"id\":"...)
	dst = appendColJsonString(dst, stmt, 0)
	dst = append(dst, ",\"createdAt\":"...)
	dst = appendColJsonString(dst, stmt, 1)
	dst = append(dst, ",\"updatedAt\":"...)
	dst = appendColJsonString(dst, stmt, 2)
	dst = append(dst, ",\"data\":{\"title\":"...)
	dst = appendColJsonString(dst, stmt, 3)
	dst = append(dst, ",\"body\":"...)
	dst = appendColJsonString(dst, stmt, 4)
	dst = append(dst, ",\"category\":"...)
	dst = appendColJsonString(dst, stmt, 5)
	dst = append(dst, ",\"score\":"...)
	dst = strconv.AppendInt(dst, int64(C.sqlite3_column_int64(stmt, 6)), 10)
	dst = append(dst, ",\"views\":"...)
	dst = strconv.AppendInt(dst, int64(C.sqlite3_column_int64(stmt, 7)), 10)
	dst = append(dst, ",\"published\":"...)
	if C.sqlite3_column_int64(stmt, 8) != 0 {
		dst = append(dst, "true"...)
	} else {
		dst = append(dst, "false"...)
	}
	if C.sqlite3_column_type(stmt, 9) != C.SQLITE_NULL {
		dst = append(dst, ",\"rating\":"...)
		dst = appendJsonFloat(dst, float64(C.sqlite3_column_double(stmt, 9)))
	}
	dst = append(dst, ",\"author_id\":"...)
	dst = appendColJsonString(dst, stmt, 10)
	return append(dst, "}}"...)
}

func appendFtsPrefixQuery(dst []byte, raw string) []byte {
	dst = append(dst, '"')
	for i := 0; i < len(raw); i++ {
		if raw[i] == '"' {
			dst = append(dst, '"', '"')
		} else {
			dst = append(dst, raw[i])
		}
	}
	return append(dst, '"', '*')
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

type ReaderPool struct {
	mu    sync.Mutex
	cond  *sync.Cond
	stack []*SqliteConn
	all   []*SqliteConn
}

func newReaderPool(conns []*SqliteConn) *ReaderPool {
	stack := make([]*SqliteConn, len(conns))
	copy(stack, conns)
	p := &ReaderPool{
		stack: stack,
		all:   conns,
	}
	p.cond = sync.NewCond(&p.mu)
	return p
}

func (p *ReaderPool) acquire() *SqliteConn {
	p.mu.Lock()
	for len(p.stack) == 0 {
		p.cond.Wait()
	}
	n := len(p.stack) - 1
	c := p.stack[n]
	p.stack[n] = nil
	p.stack = p.stack[:n]
	p.mu.Unlock()
	return c
}

func (p *ReaderPool) release(c *SqliteConn) {
	p.mu.Lock()
	p.stack = append(p.stack, c)
	p.cond.Signal()
	p.mu.Unlock()
}

func (p *ReaderPool) close() {
	p.mu.Lock()
	for _, c := range p.all {
		c.close()
	}
	p.all = nil
	p.stack = nil
	p.mu.Unlock()
}

type DbHandle struct {
	path              string
	writeMu           sync.Mutex
	writer            *SqliteConn
	readers           *ReaderPool
	nodeId            string
	clock             *HLC
	ulids             *UlidGen
	watermarkSeq      atomic.Int64
	watermarkHlc      atomic.Int64
	stmtBegin         *C.sqlite3_stmt
	stmtCommit        *C.sqlite3_stmt
	stmtRollback      *C.sqlite3_stmt
	stmtInsertAuthor  *C.sqlite3_stmt
	stmtInsertArticle *C.sqlite3_stmt
	stmtFtsUpsert     *C.sqlite3_stmt
	stmtInsertOpLog   *C.sqlite3_stmt
	stmtUpsertDocVer  *C.sqlite3_stmt
	stmtUpdateArticle *C.sqlite3_stmt
	ftsBuf            []byte
	docBuf            []byte
}

func (h *DbHandle) close() {
	if h.writer != nil {
		h.writer.close()
		h.writer = nil
	}
	if h.readers != nil {
		h.readers.close()
		h.readers = nil
	}
}

func (h *DbHandle) recordWatermark(seq, hlc int64) {
	for {
		cur := h.watermarkSeq.Load()
		if seq <= cur || h.watermarkSeq.CompareAndSwap(cur, seq) {
			break
		}
	}
	for {
		cur := h.watermarkHlc.Load()
		if hlc <= cur || h.watermarkHlc.CompareAndSwap(cur, hlc) {
			break
		}
	}
}

func (h *DbHandle) beginTx() error {
	rc := C.sqlite3_step(h.stmtBegin)
	C.sqlite3_reset(h.stmtBegin)
	if rc != C.SQLITE_DONE {
		return fmt.Errorf("begin tx: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	return nil
}

func (h *DbHandle) commitTx() error {
	rc := C.sqlite3_step(h.stmtCommit)
	C.sqlite3_reset(h.stmtCommit)
	if rc != C.SQLITE_DONE {
		return fmt.Errorf("commit tx: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	return nil
}

func (h *DbHandle) rollbackTx() {
	C.sqlite3_step(h.stmtRollback)
	C.sqlite3_reset(h.stmtRollback)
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

	h := &DbHandle{
		path:   p,
		writer: w,
		nodeId: e.nodeId,
		clock:  e.clock,
		ulids:  e.ulids,
		ftsBuf: make([]byte, 0, 2048),
		docBuf: make([]byte, 0, 1024),
	}

	if h.stmtBegin, err = w.prepare(sqlBeginImmediate); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtCommit, err = w.prepare(sqlCommit); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtRollback, err = w.prepare(sqlRollback); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtInsertAuthor, err = w.prepare(sqlInsertAuthor); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtInsertArticle, err = w.prepare(sqlInsertArticle); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtFtsUpsert, err = w.prepare(sqlFtsUpsert); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtInsertOpLog, err = w.prepare(sqlInsertOpLog); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtUpsertDocVer, err = w.prepare(sqlUpsertDocVer); err != nil {
		w.close()
		return nil, err
	}
	if h.stmtUpdateArticle, err = w.prepare(sqlUpdateArticle); err != nil {
		w.close()
		return nil, err
	}

	readers := make([]*SqliteConn, 0, readerPoolSize)
	for range readerPoolSize {
		r, err := openSqlite(p, true)
		if err != nil {
			for _, prev := range readers {
				prev.close()
			}
			w.close()
			return nil, err
		}
		if err := r.prepareReaderStmts(); err != nil {
			r.close()
			for _, prev := range readers {
				prev.close()
			}
			w.close()
			return nil, err
		}
		readers = append(readers, r)
	}
	h.readers = newReaderPool(readers)
	e.dbs[key] = h
	return h, nil
}

func (e *Engine) CloseDatabase(key string) {
	e.mu.Lock()
	h, ok := e.dbs[key]
	if ok {
		delete(e.dbs, key)
	}
	e.mu.Unlock()
	if ok && h != nil {
		h.close()
	}
}

func (e *Engine) Close() {
	e.mu.Lock()
	dbs := e.dbs
	e.dbs = nil
	e.mu.Unlock()
	for _, h := range dbs {
		h.close()
	}
}

func formatNowBytes(dst []byte, t time.Time) []byte {
	return t.UTC().AppendFormat(dst[:0], "2006-01-02T15:04:05.0000000Z")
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

func (h *DbHandle) appendOpLog(collection, kind, docId string, payload, now []byte, nowMs uint64, hlc int64) (int64, error) {
	var opIdBuf [26]byte
	h.ulids.NextBuf(nowMs, &opIdBuf)
	bindBytes(h.stmtInsertOpLog, 1, opIdBuf[:])
	bindText(h.stmtInsertOpLog, 2, h.nodeId)
	C.sqlite3_bind_int64(h.stmtInsertOpLog, 3, C.int64_t(hlc))
	bindText(h.stmtInsertOpLog, 4, kind)
	bindText(h.stmtInsertOpLog, 5, collection)
	bindText(h.stmtInsertOpLog, 6, docId)
	bindBytes(h.stmtInsertOpLog, 7, payload)
	bindBytes(h.stmtInsertOpLog, 8, now)
	rc := C.sqlite3_step(h.stmtInsertOpLog)
	C.sqlite3_reset(h.stmtInsertOpLog)
	if rc != C.SQLITE_DONE {
		return 0, fmt.Errorf("oplog insert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	seq := int64(C.sqlite3_last_insert_rowid(h.writer.db))

	bindText(h.stmtUpsertDocVer, 1, collection)
	bindText(h.stmtUpsertDocVer, 2, docId)
	C.sqlite3_bind_int64(h.stmtUpsertDocVer, 3, C.int64_t(hlc))
	bindText(h.stmtUpsertDocVer, 4, h.nodeId)
	C.sqlite3_bind_int64(h.stmtUpsertDocVer, 5, 0)
	rc = C.sqlite3_step(h.stmtUpsertDocVer)
	C.sqlite3_reset(h.stmtUpsertDocVer)
	if rc != C.SQLITE_DONE {
		return 0, fmt.Errorf("doc_versions upsert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	return seq, nil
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
	var nowBuf [32]byte
	now := formatNowBytes(nowBuf[:0], nowTime)
	nowMs := nowTime.UnixMilli()
	nowMsU := uint64(nowMs)
	id := h.ulids.Next(nowMsU)
	hlc := h.clock.Next(nowMs)

	if err := h.beginTx(); err != nil {
		return "", err
	}
	bindText(h.stmtInsertAuthor, 1, id)
	bindBytes(h.stmtInsertAuthor, 2, now)
	bindBytes(h.stmtInsertAuthor, 3, now)
	bindText(h.stmtInsertAuthor, 4, in.Name)
	bindText(h.stmtInsertAuthor, 5, in.Email)
	bindText(h.stmtInsertAuthor, 6, in.Region)
	rc := C.sqlite3_step(h.stmtInsertAuthor)
	C.sqlite3_reset(h.stmtInsertAuthor)
	if rc != C.SQLITE_DONE {
		h.rollbackTx()
		return "", fmt.Errorf("insert author: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	seq, err := h.appendOpLog("authors", "doc_insert", id, raw, now, nowMsU, hlc)
	if err != nil {
		h.rollbackTx()
		return "", err
	}
	if err := h.commitTx(); err != nil {
		return "", err
	}
	h.recordWatermark(seq, hlc)
	return id, nil
}

func (h *DbHandle) InsertArticle(raw []byte, dst []byte) (string, []byte, error) {
	if !utf8.Valid(raw) {
		return "", dst[:0], errors.New("invalid utf8")
	}
	var in ArticleInput
	if err := json.Unmarshal(raw, &in); err != nil {
		return "", dst[:0], err
	}
	if err := validateArticle(&in); err != nil {
		return "", dst[:0], err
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
	var nowBuf [32]byte
	now := formatNowBytes(nowBuf[:0], nowTime)
	nowMs := nowTime.UnixMilli()
	nowMsU := uint64(nowMs)
	id := h.ulids.Next(nowMsU)
	hlc := h.clock.Next(nowMs)

	if err := h.beginTx(); err != nil {
		return "", dst[:0], err
	}
	bindText(h.stmtInsertArticle, 1, id)
	bindBytes(h.stmtInsertArticle, 2, now)
	bindBytes(h.stmtInsertArticle, 3, now)
	bindText(h.stmtInsertArticle, 4, in.Title)
	bindText(h.stmtInsertArticle, 5, in.Body)
	bindText(h.stmtInsertArticle, 6, in.Category)
	C.sqlite3_bind_int64(h.stmtInsertArticle, 7, C.int64_t(in.Score))
	C.sqlite3_bind_int64(h.stmtInsertArticle, 8, C.int64_t(views))
	C.sqlite3_bind_int64(h.stmtInsertArticle, 9, C.int64_t(pubInt))
	if in.Rating != nil {
		C.sqlite3_bind_double(h.stmtInsertArticle, 10, C.double(*in.Rating))
	} else {
		C.sqlite3_bind_null(h.stmtInsertArticle, 10)
	}
	bindText(h.stmtInsertArticle, 11, in.AuthorId)
	bindText(h.stmtInsertArticle, 12, "{}")

	rc := C.sqlite3_step(h.stmtInsertArticle)
	C.sqlite3_reset(h.stmtInsertArticle)
	if rc != C.SQLITE_DONE {
		h.rollbackTx()
		return "", dst[:0], fmt.Errorf("insert article: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}
	rowid := int64(C.sqlite3_last_insert_rowid(h.writer.db))

	h.ftsBuf = append(h.ftsBuf[:0], in.Title...)
	h.ftsBuf = append(h.ftsBuf, '\n')
	h.ftsBuf = append(h.ftsBuf, in.Body...)
	C.sqlite3_bind_int64(h.stmtFtsUpsert, 1, C.int64_t(rowid))
	bindText(h.stmtFtsUpsert, 2, id)
	bindBytes(h.stmtFtsUpsert, 3, h.ftsBuf)
	rc = C.sqlite3_step(h.stmtFtsUpsert)
	C.sqlite3_reset(h.stmtFtsUpsert)
	if rc != C.SQLITE_DONE {
		h.rollbackTx()
		return "", dst[:0], fmt.Errorf("fts upsert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}

	out := appendArticleJson(dst[:0], id, now, now, in.Title, in.Body, in.Category, in.Score, views, pub, in.Rating, in.AuthorId)
	seq, err := h.appendOpLog("articles", "doc_insert", id, out, now, nowMsU, hlc)
	if err != nil {
		h.rollbackTx()
		return "", out[:0], err
	}
	if err := h.commitTx(); err != nil {
		return "", out[:0], err
	}
	h.recordWatermark(seq, hlc)
	return id, out, nil
}

func (h *DbHandle) BulkInsertArticles(payloads [][]byte, dst []byte) ([]string, []byte, error) {
	parsed := make([]ArticleInput, len(payloads))
	for i, raw := range payloads {
		if !utf8.Valid(raw) {
			return nil, dst[:0], errors.New("invalid utf8")
		}
		if err := json.Unmarshal(raw, &parsed[i]); err != nil {
			return nil, dst[:0], err
		}
		if err := validateArticle(&parsed[i]); err != nil {
			return nil, dst[:0], err
		}
	}

	h.writeMu.Lock()
	defer h.writeMu.Unlock()

	nowTime := time.Now().UTC()
	var nowBuf [32]byte
	now := formatNowBytes(nowBuf[:0], nowTime)
	nowMs := nowTime.UnixMilli()
	nowMsU := uint64(nowMs)

	if err := h.beginTx(); err != nil {
		return nil, dst[:0], err
	}

	ids := make([]string, len(parsed))
	out := append(dst[:0], "{\"results\":["...)
	var maxSeq, maxHlc int64

	for i := range parsed {
		in := &parsed[i]
		id := h.ulids.Next(nowMsU)
		hlc := h.clock.Next(nowMs)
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

		bindText(h.stmtInsertArticle, 1, id)
		bindBytes(h.stmtInsertArticle, 2, now)
		bindBytes(h.stmtInsertArticle, 3, now)
		bindText(h.stmtInsertArticle, 4, in.Title)
		bindText(h.stmtInsertArticle, 5, in.Body)
		bindText(h.stmtInsertArticle, 6, in.Category)
		C.sqlite3_bind_int64(h.stmtInsertArticle, 7, C.int64_t(in.Score))
		C.sqlite3_bind_int64(h.stmtInsertArticle, 8, C.int64_t(views))
		C.sqlite3_bind_int64(h.stmtInsertArticle, 9, C.int64_t(pubInt))
		if in.Rating != nil {
			C.sqlite3_bind_double(h.stmtInsertArticle, 10, C.double(*in.Rating))
		} else {
			C.sqlite3_bind_null(h.stmtInsertArticle, 10)
		}
		bindText(h.stmtInsertArticle, 11, in.AuthorId)
		bindText(h.stmtInsertArticle, 12, "{}")

		rc := C.sqlite3_step(h.stmtInsertArticle)
		C.sqlite3_reset(h.stmtInsertArticle)
		if rc != C.SQLITE_DONE {
			h.rollbackTx()
			return nil, out[:0], fmt.Errorf("bulk insert: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
		}
		rowid := int64(C.sqlite3_last_insert_rowid(h.writer.db))

		h.ftsBuf = append(h.ftsBuf[:0], in.Title...)
		h.ftsBuf = append(h.ftsBuf, '\n')
		h.ftsBuf = append(h.ftsBuf, in.Body...)
		C.sqlite3_bind_int64(h.stmtFtsUpsert, 1, C.int64_t(rowid))
		bindText(h.stmtFtsUpsert, 2, id)
		bindBytes(h.stmtFtsUpsert, 3, h.ftsBuf)
		rc = C.sqlite3_step(h.stmtFtsUpsert)
		C.sqlite3_reset(h.stmtFtsUpsert)
		if rc != C.SQLITE_DONE {
			h.rollbackTx()
			return nil, out[:0], fmt.Errorf("bulk fts: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
		}

		h.docBuf = appendArticleJson(h.docBuf[:0], id, now, now, in.Title, in.Body, in.Category, in.Score, views, pub, in.Rating, in.AuthorId)
		seq, err := h.appendOpLog("articles", "doc_insert", id, h.docBuf, now, nowMsU, hlc)
		if err != nil {
			h.rollbackTx()
			return nil, out[:0], err
		}
		if seq > maxSeq {
			maxSeq = seq
		}
		if hlc > maxHlc {
			maxHlc = hlc
		}
		ids[i] = id
		if i > 0 {
			out = append(out, ',')
		}
		out = append(out, "{\"op\":\"Create\",\"collection\":\"articles\",\"id\":"...)
		out = appendJsonString(out, id)
		out = append(out, ",\"document\":"...)
		out = append(out, h.docBuf...)
		out = append(out, '}')
	}

	if err := h.commitTx(); err != nil {
		return nil, out[:0], err
	}
	if maxSeq > 0 {
		h.recordWatermark(maxSeq, maxHlc)
	}
	out = append(out, "]}"...)
	return ids, out, nil
}

func (h *DbHandle) GetArticle(id string, dst []byte) ([]byte, error) {
	r := h.readers.acquire()
	defer h.readers.release(r)

	stmt := r.stmtGetArticle
	bindText(stmt, 1, id)
	rc := C.sqlite3_step(stmt)
	if rc != C.SQLITE_ROW {
		C.sqlite3_reset(stmt)
		return dst[:0], errors.New("not found")
	}
	out := appendArticleRowJson(dst[:0], stmt)
	C.sqlite3_reset(stmt)
	return out, nil
}

func (h *DbHandle) UpdateArticlePartial(id string, raw []byte, dst []byte) ([]byte, error) {
	if !utf8.Valid(raw) {
		return dst[:0], errors.New("invalid utf8")
	}
	var patch ArticlePatch
	if err := json.Unmarshal(raw, &patch); err != nil {
		return dst[:0], err
	}
	if patch.Score == nil || *patch.Score < 0 || patch.Views == nil || *patch.Views < 0 {
		return dst[:0], errors.New("invalid patch")
	}

	h.writeMu.Lock()
	defer h.writeMu.Unlock()

	nowTime := time.Now().UTC()
	var nowBuf [32]byte
	now := formatNowBytes(nowBuf[:0], nowTime)
	nowMs := nowTime.UnixMilli()
	nowMsU := uint64(nowMs)
	hlc := h.clock.Next(nowMs)

	if err := h.beginTx(); err != nil {
		return dst[:0], err
	}
	bindBytes(h.stmtUpdateArticle, 1, now)
	C.sqlite3_bind_int64(h.stmtUpdateArticle, 2, C.int64_t(*patch.Score))
	C.sqlite3_bind_int64(h.stmtUpdateArticle, 3, C.int64_t(*patch.Views))
	bindText(h.stmtUpdateArticle, 4, id)

	rc := C.sqlite3_step(h.stmtUpdateArticle)
	if rc != C.SQLITE_ROW {
		C.sqlite3_reset(h.stmtUpdateArticle)
		h.rollbackTx()
		return dst[:0], errors.New("not found")
	}

	out := dst[:0]
	out = append(out, "{\"id\":"...)
	out = appendJsonString(out, id)
	out = append(out, ",\"createdAt\":"...)
	out = appendColJsonString(out, h.stmtUpdateArticle, 1)
	out = append(out, ",\"updatedAt\":"...)
	out = appendJsonStringBytes(out, now)
	out = append(out, ",\"data\":{\"title\":"...)
	out = appendColJsonString(out, h.stmtUpdateArticle, 2)
	out = append(out, ",\"body\":"...)
	out = appendColJsonString(out, h.stmtUpdateArticle, 3)
	out = append(out, ",\"category\":"...)
	out = appendColJsonString(out, h.stmtUpdateArticle, 4)
	out = append(out, ",\"score\":"...)
	out = strconv.AppendInt(out, *patch.Score, 10)
	out = append(out, ",\"views\":"...)
	out = strconv.AppendInt(out, *patch.Views, 10)
	out = append(out, ",\"published\":"...)
	if C.sqlite3_column_int64(h.stmtUpdateArticle, 5) != 0 {
		out = append(out, "true"...)
	} else {
		out = append(out, "false"...)
	}
	if C.sqlite3_column_type(h.stmtUpdateArticle, 6) != C.SQLITE_NULL {
		out = append(out, ",\"rating\":"...)
		out = appendJsonFloat(out, float64(C.sqlite3_column_double(h.stmtUpdateArticle, 6)))
	}
	out = append(out, ",\"author_id\":"...)
	out = appendColJsonString(out, h.stmtUpdateArticle, 7)
	out = append(out, "}}"...)

	rc = C.sqlite3_step(h.stmtUpdateArticle)
	C.sqlite3_reset(h.stmtUpdateArticle)
	if rc != C.SQLITE_DONE {
		h.rollbackTx()
		return out[:0], fmt.Errorf("update article: %s", C.GoString(C.sqlite3_errmsg(h.writer.db)))
	}

	seq, err := h.appendOpLog("articles", "doc_update", id, out, now, nowMsU, hlc)
	if err != nil {
		h.rollbackTx()
		return out[:0], err
	}
	if err := h.commitTx(); err != nil {
		return out[:0], err
	}
	h.recordWatermark(seq, hlc)
	return out, nil
}

func (h *DbHandle) QueryFilteredSort(category string, minScore int64, limit int, dst []byte) ([]byte, int, error) {
	r := h.readers.acquire()
	defer h.readers.release(r)

	stmt := r.stmtQueryFiltered
	bindText(stmt, 1, category)
	C.sqlite3_bind_int64(stmt, 2, C.int64_t(minScore))
	C.sqlite3_bind_int64(stmt, 3, C.int64_t(limit))

	out := append(dst[:0], "{\"items\":["...)
	count := 0
	for {
		rc := C.sqlite3_step(stmt)
		if rc == C.SQLITE_ROW {
			if count > 0 {
				out = append(out, ',')
			}
			out = appendArticleRowJson(out, stmt)
			count++
			continue
		}
		C.sqlite3_reset(stmt)
		if rc != C.SQLITE_DONE {
			return out[:0], 0, fmt.Errorf("query: %s", C.GoString(C.sqlite3_errmsg(r.db)))
		}
		break
	}
	out = append(out, "],\"total\":-1,\"limit\":"...)
	out = strconv.AppendInt(out, int64(limit), 10)
	out = append(out, ",\"offset\":0}"...)
	return out, count, nil
}

func (h *DbHandle) SearchFts(query string, limit int, dst []byte) ([]byte, int, error) {
	r := h.readers.acquire()
	defer h.readers.release(r)

	stmt := r.stmtSearchFts
	var qBuf [128]byte
	ftsQuery := appendFtsPrefixQuery(qBuf[:0], query)
	bindBytes(stmt, 1, ftsQuery)
	C.sqlite3_bind_int64(stmt, 2, C.int64_t(limit))

	out := append(dst[:0], "{\"items\":["...)
	count := 0
	for {
		rc := C.sqlite3_step(stmt)
		if rc == C.SQLITE_ROW {
			if count > 0 {
				out = append(out, ',')
			}
			out = appendArticleRowJson(out, stmt)
			count++
			continue
		}
		C.sqlite3_reset(stmt)
		if rc != C.SQLITE_DONE {
			return out[:0], 0, fmt.Errorf("search: %s", C.GoString(C.sqlite3_errmsg(r.db)))
		}
		break
	}
	out = append(out, "],\"total\":-1,\"limit\":"...)
	out = strconv.AppendInt(out, int64(limit), 10)
	out = append(out, ",\"offset\":0}"...)
	return out, count, nil
}

func (h *DbHandle) AggregateGroupBy(dst []byte) ([]byte, int, error) {
	r := h.readers.acquire()
	defer h.readers.release(r)

	stmt := r.stmtAggregateGroup
	out := append(dst[:0], "{\"rows\":["...)
	count := 0
	for {
		rc := C.sqlite3_step(stmt)
		if rc == C.SQLITE_ROW {
			if count > 0 {
				out = append(out, ',')
			}
			out = append(out, "{\"category\":"...)
			out = appendColJsonString(out, stmt, 0)
			out = append(out, ",\"count\":"...)
			out = strconv.AppendInt(out, int64(C.sqlite3_column_int64(stmt, 1)), 10)
			out = append(out, ",\"avg_score\":"...)
			out = appendJsonFloat(out, float64(C.sqlite3_column_double(stmt, 2)))
			out = append(out, ",\"sum_views\":"...)
			out = strconv.AppendInt(out, int64(C.sqlite3_column_int64(stmt, 3)), 10)
			out = append(out, ",\"max_rating\":"...)
			out = appendJsonFloat(out, float64(C.sqlite3_column_double(stmt, 4)))
			out = append(out, '}')
			count++
			continue
		}
		C.sqlite3_reset(stmt)
		if rc != C.SQLITE_DONE {
			return out[:0], 0, fmt.Errorf("aggregate: %s", C.GoString(C.sqlite3_errmsg(r.db)))
		}
		break
	}
	out = append(out, "]}"...)
	return out, count, nil
}
