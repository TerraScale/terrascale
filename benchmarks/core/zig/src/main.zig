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

const category_names = [_][]const u8{
    "cat-0",
    "cat-1",
    "cat-2",
    "cat-3",
    "cat-4",
    "cat-5",
    "cat-6",
    "cat-7",
};

const BenchMetric = struct {
    name: []const u8,
    ops: usize,
    totalMs: f64,
    opsPerSec: f64,
    p50Us: f64,
    p95Us: f64,
    p99Us: f64,
    cpuMs: f64,
    bytesOut: u64,
};

const BenchReport = struct {
    engine: []const u8,
    runtime: []const u8,
    sqliteVersion: []const u8,
    coldStartMs: f64,
    setupMs: f64,
    totalCpuMs: f64,
    userCpuMs: f64,
    sysCpuMs: f64,
    peakRssMb: f64,
    benchmarks: []const BenchMetric,
};

const CpuUsage = struct {
    user_ms: f64,
    sys_ms: f64,
};

const BenchRun = struct {
    metric: BenchMetric,
    cpu: CpuUsage,
};

fn monoNs() u64 {
    const ts = std.posix.clock_gettime(.MONOTONIC) catch unreachable;
    return @as(u64, @intCast(ts.sec)) * 1_000_000_000 + @as(u64, @intCast(ts.nsec));
}

fn elapsedMs(start_ns: u64) f64 {
    return @as(f64, @floatFromInt(monoNs() - start_ns)) / 1e6;
}

fn elapsedUs(start_ns: u64) f64 {
    return @as(f64, @floatFromInt(monoNs() - start_ns)) / 1e3;
}

fn timevalToMs(tv: std.posix.timeval) f64 {
    return @as(f64, @floatFromInt(tv.sec)) * 1000.0 + @as(f64, @floatFromInt(tv.usec)) / 1000.0;
}

fn getRusage() std.posix.rusage {
    return std.posix.getrusage(std.posix.rusage.SELF);
}

fn cpuDelta(start: std.posix.rusage, end: std.posix.rusage) CpuUsage {
    const u = @max(0.0, timevalToMs(end.utime) - timevalToMs(start.utime));
    const s = @max(0.0, timevalToMs(end.stime) - timevalToMs(start.stime));
    return .{ .user_ms = u, .sys_ms = s };
}

pub fn main() !void {
    const t_boot = monoNs();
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

    var out_buf: std.ArrayList(u8) = .empty;
    defer out_buf.deinit(allocator);
    try out_buf.ensureTotalCapacity(allocator, 262144);

    if (cold_mode) {
        const cold_path = try std.fmt.allocPrint(allocator, "{s}/cold.db", .{dbs_dir});
        defer allocator.free(cold_path);
        const db = try eng.DbHandle.open(allocator, cold_path, "bench-node", &clock, &ulids);
        defer db.close();
        var authors: [8][26]u8 = undefined;
        try seedAuthors(db, "cold", &authors);
        var buf: [512]u8 = undefined;
        const payload = makeArticlePayload(&buf, 0, &authors[0]);
        const ins = try db.insertArticle(payload, &out_buf);
        _ = try db.getArticle(&ins.id, &out_buf);
        const elapsed_ms = elapsedMs(t_boot);
        var line_buf: [64]u8 = undefined;
        const line = try std.fmt.bufPrint(&line_buf, "{d:.3}\n", .{elapsed_ms});
        try std.fs.File.stdout().writeAll(line);
        return;
    }

    const cold_start_ms = try runWarmup(allocator, dbs_dir, &clock, &ulids, &out_buf, t_boot);

    const t_setup = monoNs();
    const bench_path = try std.fmt.allocPrint(allocator, "{s}/bench.db", .{dbs_dir});
    defer allocator.free(bench_path);
    const db = try eng.DbHandle.open(allocator, bench_path, "bench-node", &clock, &ulids);
    defer db.close();
    var authors: [8][26]u8 = undefined;
    try seedAuthors(db, "bench", &authors);
    const setup_ms = elapsedMs(t_setup);

    const total_seeded = insert_single_count + (bulk_batches * bulk_batch_size);
    const article_ids = try allocator.alloc([26]u8, total_seeded);
    defer allocator.free(article_ids);

    var runs: [8]BenchRun = undefined;
    runs[0] = try benchInsertSingle(allocator, db, &authors, article_ids[0..insert_single_count], &out_buf);
    runs[1] = try benchBulkInsert(allocator, db, &authors, article_ids[insert_single_count..total_seeded], &out_buf);
    runs[2] = try benchGetById(allocator, db, article_ids, &out_buf);
    runs[3] = try benchUpdatePartial(allocator, db, article_ids, &out_buf);
    runs[4] = try benchQueryFilteredSort(allocator, db, &out_buf);
    runs[5] = try benchSearchFts(allocator, db, &out_buf);
    runs[6] = try benchAggregateGroupBy(allocator, db, &out_buf);
    runs[7] = try benchConcurrentRw(allocator, db, &authors, article_ids);

    var metrics: [8]BenchMetric = undefined;
    var user_cpu_ms: f64 = 0;
    var sys_cpu_ms: f64 = 0;
    for (runs, 0..) |r, idx| {
        metrics[idx] = r.metric;
        user_cpu_ms += r.cpu.user_ms;
        sys_cpu_ms += r.cpu.sys_ms;
    }

    const ru_final = getRusage();
    const peak_rss_mb = round2(@as(f64, @floatFromInt(ru_final.maxrss)) / 1024.0);

    const report = BenchReport{
        .engine = "zig",
        .runtime = "zig " ++ builtin.zig_version_string,
        .sqliteVersion = sql.libVersion(),
        .coldStartMs = round3(cold_start_ms),
        .setupMs = round3(setup_ms),
        .totalCpuMs = round3(user_cpu_ms + sys_cpu_ms),
        .userCpuMs = round3(user_cpu_ms),
        .sysCpuMs = round3(sys_cpu_ms),
        .peakRssMb = peak_rss_mb,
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

fn runWarmup(allocator: std.mem.Allocator, dbs_dir: []const u8, clock: *eng.Hlc, ulids: *eng.UlidGen, out_buf: *std.ArrayList(u8), t_boot: u64) !f64 {
    const path = try std.fmt.allocPrint(allocator, "{s}/warmup.db", .{dbs_dir});
    defer allocator.free(path);
    const db = try eng.DbHandle.open(allocator, path, "bench-node", clock, ulids);
    defer db.close();

    var authors: [8][26]u8 = undefined;
    try seedAuthors(db, "warmup", &authors);

    var ids: [120][26]u8 = undefined;
    var pbuf: [512]u8 = undefined;

    const first_res = try db.insertArticle(makeArticlePayload(&pbuf, 0, &authors[0]), out_buf);
    ids[0] = first_res.id;
    _ = try db.getArticle(&ids[0], out_buf);
    const cold_start_ms = elapsedMs(t_boot);

    for (1..60) |i| {
        const res = try db.insertArticle(makeArticlePayload(&pbuf, i, &authors[i % 8]), out_buf);
        ids[i] = res.id;
    }

    var batch_bufs: [60][512]u8 = undefined;
    var batch_slices: [60][]const u8 = undefined;
    for (0..60) |i| {
        batch_slices[i] = makeArticlePayload(&batch_bufs[i], 60 + i, &authors[(60 + i) % 8]);
    }
    _ = try db.bulkInsertArticles(&batch_slices, ids[60..120], out_buf);

    for (1..1000) |i| {
        _ = try db.getArticle(&ids[i % 120], out_buf);
    }
    for (0..200) |i| {
        const patch = try std.fmt.bufPrint(&pbuf, "{{\"score\":{d},\"views\":{d}}}", .{ (i * 19) % 1000, i + 10 });
        _ = try db.updateArticlePartial(&ids[i % 120], patch, out_buf);
    }
    for (0..400) |i| {
        _ = try db.queryFilteredSort(category_names[i % categories], 250, 20, out_buf);
    }
    for (0..200) |i| {
        _ = try db.searchFts(search_terms[i % search_terms.len], 20, out_buf);
    }
    for (0..100) |_| {
        _ = try db.aggregateGroupBy(out_buf);
    }
    std.Thread.sleep(100 * std.time.ns_per_ms);
    return cold_start_ms;
}

fn benchInsertSingle(allocator: std.mem.Allocator, db: *eng.DbHandle, authors: *const [8][26]u8, out_ids: [][26]u8, out_buf: *std.ArrayList(u8)) !BenchRun {
    const samples = try allocator.alloc(f64, insert_single_count);
    defer allocator.free(samples);
    const pbufs = try allocator.alloc([512]u8, insert_single_count);
    defer allocator.free(pbufs);
    const payloads = try allocator.alloc([]const u8, insert_single_count);
    defer allocator.free(payloads);
    for (0..insert_single_count) |i| {
        payloads[i] = makeArticlePayload(&pbufs[i], i, &authors[i % 8]);
    }

    var bytes_out: u64 = 0;
    const ru0 = getRusage();
    const t_all = monoNs();
    for (0..insert_single_count) |i| {
        const t0 = monoNs();
        const res = try db.insertArticle(payloads[i], out_buf);
        samples[i] = elapsedUs(t0);
        bytes_out += res.bytes_len;
        out_ids[i] = res.id;
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());
    return .{
        .metric = buildMetric("insert_single", insert_single_count, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

fn benchBulkInsert(allocator: std.mem.Allocator, db: *eng.DbHandle, authors: *const [8][26]u8, out_ids: [][26]u8, out_buf: *std.ArrayList(u8)) !BenchRun {
    const total_bulk = bulk_batches * bulk_batch_size;
    const samples = try allocator.alloc(f64, bulk_batches);
    defer allocator.free(samples);
    const batch_bufs = try allocator.alloc([512]u8, total_bulk);
    defer allocator.free(batch_bufs);
    const batch_slices = try allocator.alloc([]const u8, total_bulk);
    defer allocator.free(batch_slices);

    for (0..total_bulk) |k| {
        const idx = insert_single_count + k;
        batch_slices[k] = makeArticlePayload(&batch_bufs[k], idx, &authors[idx % 8]);
    }

    var bytes_out: u64 = 0;
    const ru0 = getRusage();
    const t_all = monoNs();
    for (0..bulk_batches) |b| {
        const start = b * bulk_batch_size;
        const batch = batch_slices[start .. start + bulk_batch_size];
        const t0 = monoNs();
        const len = try db.bulkInsertArticles(batch, out_ids[start .. start + bulk_batch_size], out_buf);
        samples[b] = elapsedUs(t0);
        bytes_out += len;
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());
    return .{
        .metric = buildMetric("bulk_insert_250", total_bulk, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

fn benchGetById(allocator: std.mem.Allocator, db: *eng.DbHandle, ids: []const [26]u8, out_buf: *std.ArrayList(u8)) !BenchRun {
    const samples = try allocator.alloc(f64, get_by_id_count);
    defer allocator.free(samples);
    const target_ids = try allocator.alloc([]const u8, get_by_id_count);
    defer allocator.free(target_ids);
    for (0..get_by_id_count) |i| {
        target_ids[i] = &ids[i % ids.len];
    }

    var bytes_out: u64 = 0;
    const ru0 = getRusage();
    const t_all = monoNs();
    for (0..get_by_id_count) |i| {
        const t0 = monoNs();
        const len = try db.getArticle(target_ids[i], out_buf);
        samples[i] = elapsedUs(t0);
        bytes_out += len;
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());
    return .{
        .metric = buildMetric("get_by_id", get_by_id_count, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

fn benchUpdatePartial(allocator: std.mem.Allocator, db: *eng.DbHandle, ids: []const [26]u8, out_buf: *std.ArrayList(u8)) !BenchRun {
    const samples = try allocator.alloc(f64, update_partial_count);
    defer allocator.free(samples);
    const pbufs = try allocator.alloc([128]u8, update_partial_count);
    defer allocator.free(pbufs);
    const patches = try allocator.alloc([]const u8, update_partial_count);
    defer allocator.free(patches);
    const target_ids = try allocator.alloc([]const u8, update_partial_count);
    defer allocator.free(target_ids);
    for (0..update_partial_count) |i| {
        patches[i] = try std.fmt.bufPrint(&pbufs[i], "{{\"score\":{d},\"views\":{d}}}", .{ ((i * 53) + 17) % 1000, 100 + i });
        target_ids[i] = &ids[i % ids.len];
    }

    var bytes_out: u64 = 0;
    const ru0 = getRusage();
    const t_all = monoNs();
    for (0..update_partial_count) |i| {
        const t0 = monoNs();
        const len = try db.updateArticlePartial(target_ids[i], patches[i], out_buf);
        samples[i] = elapsedUs(t0);
        bytes_out += len;
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());
    return .{
        .metric = buildMetric("update_partial", update_partial_count, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

fn benchQueryFilteredSort(allocator: std.mem.Allocator, db: *eng.DbHandle, out_buf: *std.ArrayList(u8)) !BenchRun {
    const samples = try allocator.alloc(f64, query_count);
    defer allocator.free(samples);
    const query_cats = try allocator.alloc([]const u8, query_count);
    defer allocator.free(query_cats);
    for (0..query_count) |i| {
        query_cats[i] = category_names[i % categories];
    }

    var bytes_out: u64 = 0;
    const ru0 = getRusage();
    const t_all = monoNs();
    for (0..query_count) |i| {
        const t0 = monoNs();
        const res = try db.queryFilteredSort(query_cats[i], 250, 20, out_buf);
        samples[i] = elapsedUs(t0);
        if (res.count == 0) return error.EmptyQueryResult;
        bytes_out += res.bytes_len;
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());
    return .{
        .metric = buildMetric("query_filtered_sort", query_count, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

fn benchSearchFts(allocator: std.mem.Allocator, db: *eng.DbHandle, out_buf: *std.ArrayList(u8)) !BenchRun {
    const samples = try allocator.alloc(f64, search_count);
    defer allocator.free(samples);
    const terms = try allocator.alloc([]const u8, search_count);
    defer allocator.free(terms);
    for (0..search_count) |i| {
        terms[i] = search_terms[i % search_terms.len];
    }

    var bytes_out: u64 = 0;
    const ru0 = getRusage();
    const t_all = monoNs();
    for (0..search_count) |i| {
        const t0 = monoNs();
        const res = try db.searchFts(terms[i], 20, out_buf);
        samples[i] = elapsedUs(t0);
        if (res.count == 0) return error.EmptySearchResult;
        bytes_out += res.bytes_len;
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());
    return .{
        .metric = buildMetric("search_fts_bm25", search_count, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

fn benchAggregateGroupBy(allocator: std.mem.Allocator, db: *eng.DbHandle, out_buf: *std.ArrayList(u8)) !BenchRun {
    const samples = try allocator.alloc(f64, aggregate_count);
    defer allocator.free(samples);
    var bytes_out: u64 = 0;
    const ru0 = getRusage();
    const t_all = monoNs();
    for (0..aggregate_count) |i| {
        const t0 = monoNs();
        const res = try db.aggregateGroupBy(out_buf);
        samples[i] = elapsedUs(t0);
        if (res.count != categories) return error.UnexpectedAggregateCount;
        bytes_out += res.bytes_len;
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());
    return .{
        .metric = buildMetric("aggregate_groupby", aggregate_count, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

const StartBarrier = struct {
    mu: std.Thread.Mutex = .{},
    cond: std.Thread.Condition = .{},
    ready_count: usize = 0,
    total_workers: usize,
    go: bool = false,

    fn waitReadyAndGo(self: *StartBarrier) void {
        self.mu.lock();
        self.ready_count += 1;
        if (self.ready_count == self.total_workers) {
            self.cond.broadcast();
        }
        while (!self.go) {
            self.cond.wait(&self.mu);
        }
        self.mu.unlock();
    }

    fn waitAllReady(self: *StartBarrier) void {
        self.mu.lock();
        while (self.ready_count < self.total_workers) {
            self.cond.wait(&self.mu);
        }
        self.mu.unlock();
    }

    fn release(self: *StartBarrier) void {
        self.mu.lock();
        self.go = true;
        self.cond.broadcast();
        self.mu.unlock();
    }
};

const ReaderCtx = struct {
    db: *eng.DbHandle,
    ids: []const [26]u8,
    samples: []f64,
    reader_idx: usize,
    barrier: *StartBarrier,
    out_buf: std.ArrayList(u8),
    bytes_out: u64 = 0,
};

const WriterCtx = struct {
    db: *eng.DbHandle,
    payloads: []const []const u8,
    samples: []f64,
    barrier: *StartBarrier,
    out_buf: std.ArrayList(u8),
    bytes_out: u64 = 0,
};

fn readerWorker(ctx: *ReaderCtx) void {
    ctx.barrier.waitReadyAndGo();
    var local: u64 = 0;
    for (0..concurrent_reads_per_reader) |i| {
        const id = &ctx.ids[(ctx.reader_idx * 97 + i) % ctx.ids.len];
        const t0 = monoNs();
        const len = ctx.db.getArticle(id, &ctx.out_buf) catch unreachable;
        ctx.samples[i] = elapsedUs(t0);
        local += len;
    }
    ctx.bytes_out = local;
}

fn writerWorker(ctx: *WriterCtx) void {
    ctx.barrier.waitReadyAndGo();
    var local: u64 = 0;
    for (0..concurrent_writes) |i| {
        const t0 = monoNs();
        const res = ctx.db.insertArticle(ctx.payloads[i], &ctx.out_buf) catch unreachable;
        ctx.samples[i] = elapsedUs(t0);
        local += res.bytes_len;
    }
    ctx.bytes_out = local;
}

fn benchConcurrentRw(allocator: std.mem.Allocator, db: *eng.DbHandle, authors: *const [8][26]u8, ids: []const [26]u8) !BenchRun {
    const total_ops = (concurrent_readers * concurrent_reads_per_reader) + concurrent_writes;
    const samples = try allocator.alloc(f64, total_ops);
    defer allocator.free(samples);

    const w_bufs = try allocator.alloc([512]u8, concurrent_writes);
    defer allocator.free(w_bufs);
    const w_payloads = try allocator.alloc([]const u8, concurrent_writes);
    defer allocator.free(w_payloads);
    const base_idx = insert_single_count + (bulk_batches * bulk_batch_size);
    for (0..concurrent_writes) |i| {
        w_payloads[i] = makeArticlePayload(&w_bufs[i], base_idx + i, &authors[i % 8]);
    }

    var barrier = StartBarrier{ .total_workers = concurrent_readers + 1 };
    var r_ctxs: [concurrent_readers]ReaderCtx = undefined;
    var r_init_count: usize = 0;
    defer {
        for (0..r_init_count) |idx| {
            r_ctxs[idx].out_buf.deinit(allocator);
        }
    }
    for (0..concurrent_readers) |r| {
        const start = r * concurrent_reads_per_reader;
        var r_buf: std.ArrayList(u8) = .empty;
        try r_buf.ensureTotalCapacity(allocator, 4096);
        r_ctxs[r] = .{
            .db = db,
            .ids = ids,
            .samples = samples[start .. start + concurrent_reads_per_reader],
            .reader_idx = r,
            .barrier = &barrier,
            .out_buf = r_buf,
        };
        r_init_count = r + 1;
    }

    var w_ctx = WriterCtx{
        .db = db,
        .payloads = w_payloads,
        .samples = samples[concurrent_readers * concurrent_reads_per_reader .. total_ops],
        .barrier = &barrier,
        .out_buf = .empty,
    };
    try w_ctx.out_buf.ensureTotalCapacity(allocator, 4096);
    defer w_ctx.out_buf.deinit(allocator);

    var threads: [concurrent_readers + 1]std.Thread = undefined;
    for (0..concurrent_readers) |r| {
        threads[r] = try std.Thread.spawn(.{}, readerWorker, .{&r_ctxs[r]});
    }
    threads[concurrent_readers] = try std.Thread.spawn(.{}, writerWorker, .{&w_ctx});

    barrier.waitAllReady();

    const ru0 = getRusage();
    const t_all = monoNs();
    barrier.release();

    for (&threads) |*t| {
        t.join();
    }
    const total_ms = elapsedMs(t_all);
    const cpu = cpuDelta(ru0, getRusage());

    var bytes_out: u64 = w_ctx.bytes_out;
    for (&r_ctxs) |ctx| {
        bytes_out += ctx.bytes_out;
    }
    return .{
        .metric = buildMetric("concurrent_rw", total_ops, total_ms, samples, cpu.user_ms + cpu.sys_ms, bytes_out),
        .cpu = cpu,
    };
}

fn buildMetric(name: []const u8, ops: usize, total_ms: f64, samples: []f64, cpu_ms: f64, bytes_out: u64) BenchMetric {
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
        .cpuMs = round3(cpu_ms),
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
