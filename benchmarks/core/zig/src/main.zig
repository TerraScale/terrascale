const std = @import("std");
const builtin = @import("builtin");
const sql = @import("sqlite3.zig");
const eng = @import("engine.zig");

const categories: usize = 8;
const insert_single_count: usize = 500;
const bulk_batches: usize = 4;
const bulk_batch_size: usize = 250;
const get_by_id_count: usize = 5000;
const update_partial_count: usize = 500;
const query_count: usize = 1000;
const search_count: usize = 1000;
const aggregate_count: usize = 500;
const concurrent_readers: usize = 8;
const concurrent_reads_per_reader: usize = 500;
const concurrent_writes: usize = 400;

const topics = [_][]const u8{
    "distributed sqlite replication hybrid storage",
    "causal consistency multi region edge routing",
    "zstd cold tiering snapshot backup recovery",
    "reactive live queries optimistic ui mutations",
    "fulltext bm25 search indexing analytics",
    "atomic transactions relational foreign keys",
    "streaming cursor pagination ndjson export",
    "hmac webhook delivery cryptographic verification",
};

const search_terms = [_][]const u8{
    "sqlite",
    "causal",
    "zstd",
    "reactive",
    "bm25",
    "atomic",
    "cursor",
    "hmac",
};

const BenchMetric = struct {
    name: []const u8,
    ops: usize,
    totalMs: f64,
    opsPerSec: f64,
    p50Us: f64,
    p95Us: f64,
    p99Us: f64,
    bytesOut: u64,
};

const BenchReport = struct {
    lang: []const u8,
    runtime: []const u8,
    sqliteVersion: []const u8,
    setupMs: f64,
    peakRssKb: u64,
    benchmarks: []const BenchMetric,
};

pub fn main() !void {
    const allocator = std.heap.c_allocator;

    const args = try std.process.argsAlloc(allocator);
    defer std.process.argsFree(allocator, args);

    var data_dir: []const u8 = "/tmp/ts-core-bench-zig";
    var cold_mode = false;
    var i: usize = 1;
    while (i < args.len) : (i += 1) {
        if (std.mem.eql(u8, args[i], "--data-dir") and i + 1 < args.len) {
            data_dir = args[i + 1];
            i += 1;
        } else if (std.mem.eql(u8, args[i], "--cold-check")) {
            cold_mode = true;
        }
    }

    const dbs_dir = try std.fmt.allocPrint(allocator, "{s}/dbs", .{data_dir});
    defer allocator.free(dbs_dir);
    try std.fs.cwd().makePath(dbs_dir);

    var clock = eng.Hlc{};
    var ulids = eng.UlidGen.init();

    const t_boot = std.time.nanoTimestamp();

    if (cold_mode) {
        const cold_path = try std.fmt.allocPrint(allocator, "{s}/cold.db", .{dbs_dir});
        defer allocator.free(cold_path);
        const db = try eng.DbHandle.open(allocator, cold_path, "bench-node", &clock, &ulids);
        defer db.close();
        var authors: [8][26]u8 = undefined;
        try seedAuthors(db, "cold", &authors);
        var buf: [512]u8 = undefined;
        const payload = makeArticlePayload(&buf, 0, &authors[0]);
        const ins = try db.insertArticle(payload);
        _ = try db.getArticle(&ins.id);
        const elapsed_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_boot)) / 1e6;
        var out_buf: [64]u8 = undefined;
        const line = try std.fmt.bufPrint(&out_buf, "{d:.3}\n", .{elapsed_ms});
        try std.fs.File.stdout().writeAll(line);
        return;
    }

    try runWarmup(allocator, dbs_dir, &clock, &ulids);

    const t_setup = std.time.nanoTimestamp();
    const bench_path = try std.fmt.allocPrint(allocator, "{s}/bench.db", .{dbs_dir});
    defer allocator.free(bench_path);
    const db = try eng.DbHandle.open(allocator, bench_path, "bench-node", &clock, &ulids);
    defer db.close();
    var authors: [8][26]u8 = undefined;
    try seedAuthors(db, "bench", &authors);
    const setup_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_setup)) / 1e6;

    const total_seeded = insert_single_count + (bulk_batches * bulk_batch_size);
    const article_ids = try allocator.alloc([26]u8, total_seeded);
    defer allocator.free(article_ids);

    var metrics: [8]BenchMetric = undefined;
    metrics[0] = try benchInsertSingle(allocator, db, &authors, article_ids[0..insert_single_count]);
    metrics[1] = try benchBulkInsert(allocator, db, &authors, article_ids[insert_single_count..total_seeded]);
    metrics[2] = try benchGetById(allocator, db, article_ids);
    metrics[3] = try benchUpdatePartial(allocator, db, article_ids);
    metrics[4] = try benchQueryFilteredSort(allocator, db);
    metrics[5] = try benchSearchFts(allocator, db);
    metrics[6] = try benchAggregateGroupBy(allocator, db);
    metrics[7] = try benchConcurrentRw(allocator, db, &authors, article_ids);

    const report = BenchReport{
        .lang = "zig",
        .runtime = "zig " ++ builtin.zig_version_string,
        .sqliteVersion = sql.libVersion(),
        .setupMs = round3(setup_ms),
        .peakRssKb = readPeakRssKb(),
        .benchmarks = &metrics,
    };
    const json_out = try std.json.Stringify.valueAlloc(allocator, report, .{});
    defer allocator.free(json_out);
    try std.fs.File.stdout().writeAll(json_out);
    try std.fs.File.stdout().writeAll("\n");
}

fn seedAuthors(db: *eng.DbHandle, key: []const u8, out: *[8][26]u8) !void {
    var buf: [256]u8 = undefined;
    for (0..8) |i| {
        const region: []const u8 = if (i % 2 == 0) "gru" else "fra";
        const payload = try std.fmt.bufPrint(&buf, "{{\"name\":\"Author {d}\",\"email\":\"author-{s}-{d}@example.com\",\"region\":\"{s}\"}}", .{ i, key, i, region });
        out[i] = try db.insertAuthor(payload);
    }
}

fn makeArticlePayload(buf: []u8, index: usize, author_id: []const u8) []const u8 {
    const topic = topics[index % topics.len];
    const cat = index % categories;
    const score = (index * 37) % 1000;
    const views = index % 50;
    const published: []const u8 = if (index % 5 != 0) "true" else "false";
    const rating: f64 = @as(f64, @floatFromInt((index % 50) + 1)) / 10.0;
    return std.fmt.bufPrint(
        buf,
        "{{\"title\":\"Article {d}: {s}\",\"body\":\"TerraScale benchmark document {d} covering {s} across cloud regions with predictable latency.\",\"category\":\"cat-{d}\",\"score\":{d},\"views\":{d},\"published\":{s},\"rating\":{d:.1},\"author_id\":\"{s}\"}}",
        .{ index, topic, index, topic, cat, score, views, published, rating, author_id },
    ) catch unreachable;
}

fn runWarmup(allocator: std.mem.Allocator, dbs_dir: []const u8, clock: *eng.Hlc, ulids: *eng.UlidGen) !void {
    const path = try std.fmt.allocPrint(allocator, "{s}/warmup.db", .{dbs_dir});
    defer allocator.free(path);
    const db = try eng.DbHandle.open(allocator, path, "bench-node", clock, ulids);
    defer db.close();

    var authors: [8][26]u8 = undefined;
    try seedAuthors(db, "warmup", &authors);

    var ids: [120][26]u8 = undefined;
    var pbuf: [512]u8 = undefined;
    for (0..60) |i| {
        const res = try db.insertArticle(makeArticlePayload(&pbuf, i, &authors[i % 8]));
        ids[i] = res.id;
    }

    var batch_bufs: [60][512]u8 = undefined;
    var batch_slices: [60][]const u8 = undefined;
    for (0..60) |i| {
        batch_slices[i] = makeArticlePayload(&batch_bufs[i], 60 + i, &authors[(60 + i) % 8]);
    }
    _ = try db.bulkInsertArticles(&batch_slices, ids[60..120]);

    for (0..200) |i| {
        _ = try db.getArticle(&ids[i % 120]);
    }
    for (0..40) |i| {
        const patch = try std.fmt.bufPrint(&pbuf, "{{\"score\":{d},\"views\":{d}}}", .{ (i * 19) % 1000, i + 10 });
        _ = try db.updateArticlePartial(&ids[i % 120], patch);
    }
    for (0..80) |i| {
        const cat = try std.fmt.bufPrint(&pbuf, "cat-{d}", .{i % categories});
        _ = try db.queryFilteredSort(cat, 250, 20);
    }
    for (0..80) |i| {
        _ = try db.searchFts(search_terms[i % search_terms.len], 20);
    }
    for (0..40) |_| {
        _ = try db.aggregateGroupBy();
    }
}

fn benchInsertSingle(allocator: std.mem.Allocator, db: *eng.DbHandle, authors: *const [8][26]u8, out_ids: [][26]u8) !BenchMetric {
    const samples = try allocator.alloc(f64, insert_single_count);
    defer allocator.free(samples);
    var bytes_out: u64 = 0;
    var pbuf: [512]u8 = undefined;
    const t_all = std.time.nanoTimestamp();
    for (0..insert_single_count) |i| {
        const payload = makeArticlePayload(&pbuf, i, &authors[i % 8]);
        const t0 = std.time.nanoTimestamp();
        const res = try db.insertArticle(payload);
        samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        bytes_out += res.bytes_len;
        out_ids[i] = res.id;
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;
    return buildMetric("insert_single", insert_single_count, total_ms, samples, bytes_out);
}

fn benchBulkInsert(allocator: std.mem.Allocator, db: *eng.DbHandle, authors: *const [8][26]u8, out_ids: [][26]u8) !BenchMetric {
    const samples = try allocator.alloc(f64, bulk_batches);
    defer allocator.free(samples);
    const batch_bufs = try allocator.alloc([512]u8, bulk_batch_size);
    defer allocator.free(batch_bufs);
    const batch_slices = try allocator.alloc([]const u8, bulk_batch_size);
    defer allocator.free(batch_slices);

    var bytes_out: u64 = 0;
    const t_all = std.time.nanoTimestamp();
    for (0..bulk_batches) |b| {
        for (0..bulk_batch_size) |k| {
            const idx = insert_single_count + (b * bulk_batch_size) + k;
            batch_slices[k] = makeArticlePayload(&batch_bufs[k], idx, &authors[idx % 8]);
        }
        const t0 = std.time.nanoTimestamp();
        const start = b * bulk_batch_size;
        const len = try db.bulkInsertArticles(batch_slices, out_ids[start .. start + bulk_batch_size]);
        samples[b] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        bytes_out += len;
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;
    return buildMetric("bulk_insert_250", bulk_batches * bulk_batch_size, total_ms, samples, bytes_out);
}

fn benchGetById(allocator: std.mem.Allocator, db: *eng.DbHandle, ids: []const [26]u8) !BenchMetric {
    const samples = try allocator.alloc(f64, get_by_id_count);
    defer allocator.free(samples);
    var bytes_out: u64 = 0;
    const t_all = std.time.nanoTimestamp();
    for (0..get_by_id_count) |i| {
        const t0 = std.time.nanoTimestamp();
        const len = try db.getArticle(&ids[i % ids.len]);
        samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        bytes_out += len;
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;
    return buildMetric("get_by_id", get_by_id_count, total_ms, samples, bytes_out);
}

fn benchUpdatePartial(allocator: std.mem.Allocator, db: *eng.DbHandle, ids: []const [26]u8) !BenchMetric {
    const samples = try allocator.alloc(f64, update_partial_count);
    defer allocator.free(samples);
    var bytes_out: u64 = 0;
    var pbuf: [128]u8 = undefined;
    const t_all = std.time.nanoTimestamp();
    for (0..update_partial_count) |i| {
        const patch = try std.fmt.bufPrint(&pbuf, "{{\"score\":{d},\"views\":{d}}}", .{ ((i * 53) + 17) % 1000, 100 + i });
        const t0 = std.time.nanoTimestamp();
        const len = try db.updateArticlePartial(&ids[i % ids.len], patch);
        samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        bytes_out += len;
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;
    return buildMetric("update_partial", update_partial_count, total_ms, samples, bytes_out);
}

fn benchQueryFilteredSort(allocator: std.mem.Allocator, db: *eng.DbHandle) !BenchMetric {
    const samples = try allocator.alloc(f64, query_count);
    defer allocator.free(samples);
    var bytes_out: u64 = 0;
    var cbuf: [32]u8 = undefined;
    const t_all = std.time.nanoTimestamp();
    for (0..query_count) |i| {
        const cat = try std.fmt.bufPrint(&cbuf, "cat-{d}", .{i % categories});
        const t0 = std.time.nanoTimestamp();
        const res = try db.queryFilteredSort(cat, 250, 20);
        samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        if (res.count == 0) return error.EmptyQueryResult;
        bytes_out += res.bytes_len;
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;
    return buildMetric("query_filtered_sort", query_count, total_ms, samples, bytes_out);
}

fn benchSearchFts(allocator: std.mem.Allocator, db: *eng.DbHandle) !BenchMetric {
    const samples = try allocator.alloc(f64, search_count);
    defer allocator.free(samples);
    var bytes_out: u64 = 0;
    const t_all = std.time.nanoTimestamp();
    for (0..search_count) |i| {
        const term = search_terms[i % search_terms.len];
        const t0 = std.time.nanoTimestamp();
        const res = try db.searchFts(term, 20);
        samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        if (res.count == 0) return error.EmptySearchResult;
        bytes_out += res.bytes_len;
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;
    return buildMetric("search_fts_bm25", search_count, total_ms, samples, bytes_out);
}

fn benchAggregateGroupBy(allocator: std.mem.Allocator, db: *eng.DbHandle) !BenchMetric {
    const samples = try allocator.alloc(f64, aggregate_count);
    defer allocator.free(samples);
    var bytes_out: u64 = 0;
    const t_all = std.time.nanoTimestamp();
    for (0..aggregate_count) |i| {
        const t0 = std.time.nanoTimestamp();
        const res = try db.aggregateGroupBy();
        samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        if (res.count != categories) return error.UnexpectedAggregateCount;
        bytes_out += res.bytes_len;
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;
    return buildMetric("aggregate_groupby", aggregate_count, total_ms, samples, bytes_out);
}

const ReaderCtx = struct {
    db: *eng.DbHandle,
    ids: []const [26]u8,
    samples: []f64,
    reader_idx: usize,
    bytes_out: u64 = 0,
};

const WriterCtx = struct {
    db: *eng.DbHandle,
    authors: *const [8][26]u8,
    samples: []f64,
    bytes_out: u64 = 0,
};

fn readerWorker(ctx: *ReaderCtx) void {
    var local: u64 = 0;
    for (0..concurrent_reads_per_reader) |i| {
        const id = &ctx.ids[(ctx.reader_idx * 97 + i) % ctx.ids.len];
        const t0 = std.time.nanoTimestamp();
        const len = ctx.db.getArticle(id) catch unreachable;
        ctx.samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        local += len;
    }
    ctx.bytes_out = local;
}

fn writerWorker(ctx: *WriterCtx) void {
    var local: u64 = 0;
    var pbuf: [512]u8 = undefined;
    const base_idx = insert_single_count + (bulk_batches * bulk_batch_size);
    for (0..concurrent_writes) |i| {
        const payload = makeArticlePayload(&pbuf, base_idx + i, &ctx.authors[i % 8]);
        const t0 = std.time.nanoTimestamp();
        const res = ctx.db.insertArticle(payload) catch unreachable;
        ctx.samples[i] = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t0)) / 1e3;
        local += res.bytes_len;
    }
    ctx.bytes_out = local;
}

fn benchConcurrentRw(allocator: std.mem.Allocator, db: *eng.DbHandle, authors: *const [8][26]u8, ids: []const [26]u8) !BenchMetric {
    const total_ops = (concurrent_readers * concurrent_reads_per_reader) + concurrent_writes;
    const samples = try allocator.alloc(f64, total_ops);
    defer allocator.free(samples);

    var r_ctxs: [concurrent_readers]ReaderCtx = undefined;
    var threads: [concurrent_readers + 1]std.Thread = undefined;

    const t_all = std.time.nanoTimestamp();
    for (0..concurrent_readers) |r| {
        const start = r * concurrent_reads_per_reader;
        r_ctxs[r] = .{
            .db = db,
            .ids = ids,
            .samples = samples[start .. start + concurrent_reads_per_reader],
            .reader_idx = r,
        };
        threads[r] = try std.Thread.spawn(.{}, readerWorker, .{&r_ctxs[r]});
    }

    var w_ctx = WriterCtx{
        .db = db,
        .authors = authors,
        .samples = samples[concurrent_readers * concurrent_reads_per_reader .. total_ops],
    };
    threads[concurrent_readers] = try std.Thread.spawn(.{}, writerWorker, .{&w_ctx});

    for (&threads) |*t| {
        t.join();
    }
    const total_ms = @as(f64, @floatFromInt(std.time.nanoTimestamp() - t_all)) / 1e6;

    var bytes_out: u64 = w_ctx.bytes_out;
    for (&r_ctxs) |ctx| {
        bytes_out += ctx.bytes_out;
    }
    return buildMetric("concurrent_rw", total_ops, total_ms, samples, bytes_out);
}

fn buildMetric(name: []const u8, ops: usize, total_ms: f64, samples: []f64, bytes_out: u64) BenchMetric {
    std.mem.sort(f64, samples, {}, std.sort.asc(f64));
    const ops_per_sec = @round((@as(f64, @floatFromInt(ops)) / (total_ms / 1000.0)) * 10.0) / 10.0;
    return .{
        .name = name,
        .ops = ops,
        .totalMs = round3(total_ms),
        .opsPerSec = ops_per_sec,
        .p50Us = round2(percentile(samples, 0.50)),
        .p95Us = round2(percentile(samples, 0.95)),
        .p99Us = round2(percentile(samples, 0.99)),
        .bytesOut = bytes_out,
    };
}

fn percentile(sorted: []const f64, p: f64) f64 {
    if (sorted.len == 0) return 0;
    const raw = @ceil(p * @as(f64, @floatFromInt(sorted.len)));
    const idx_signed: isize = @as(isize, @intFromFloat(raw)) - 1;
    const idx: usize = if (idx_signed < 0) 0 else @min(@as(usize, @intCast(idx_signed)), sorted.len - 1);
    return sorted[idx];
}

fn round2(v: f64) f64 {
    return @round(v * 100.0) / 100.0;
}

fn round3(v: f64) f64 {
    return @round(v * 1000.0) / 1000.0;
}

fn readPeakRssKb() u64 {
    const f = std.fs.openFileAbsolute("/proc/self/status", .{}) catch return 0;
    defer f.close();
    var buf: [4096]u8 = undefined;
    const n = f.readAll(&buf) catch return 0;
    var lines = std.mem.splitScalar(u8, buf[0..n], '\n');
    while (lines.next()) |line| {
        if (std.mem.startsWith(u8, line, "VmHWM:")) {
            var toks = std.mem.tokenizeAny(u8, line["VmHWM:".len..], " \t");
            if (toks.next()) |num| {
                return std.fmt.parseInt(u64, num, 10) catch 0;
            }
        }
    }
    return 0;
}
