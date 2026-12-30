namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsTraceExamples
{
    public const string Go = """
        var err error
        defer ts.Telemetry.SpanWithError("file.read", &err)()
        _, body, err := ts.Files("files").Get("hello.txt")
        """;

    public const string TypeScript = """
        const file = startSpan("file.read", () =>
          c.env.files.bucket("files").get("hello.txt"));
        """;

    public const string Rust = """
        let (_, bytes) = telemetry().span("file.read", || {
            files("files").get("hello.txt", None)
        })?;
        """;

    public const string Python = """
        with span("file.read"):
            return files.get(bucket="files", key="hello.txt")[1]
        """;

    public const string Swift = """
        let file = try Telemetry.span("file.read") {
            try Files.get(.init(bucket: "files", key: "hello.txt"))
        }
        """;

    public const string C = """
        TS_SPAN(step, TS("file.read"));
        ts_files_get_result f = ts_files_get((ts_files_get_args){
            .bucket = TS("files"), .key = TS("hello.txt")});
        if (!f.response.ok) ts_span_fail(&step);
        """;

    public const string Cpp = """
        terra::Span step(TS("file.read"));
        auto f = terra::files_get(ts_files_get_args{
            .bucket = TS("files"), .key = TS("hello.txt")});
        if (!f.response.ok) step.fail();
        """;

    public const string Zig = """
        var step = ctx.span("file.read");
        defer step.end();
        errdefer step.fail();
        const f = try api.filesGet(ctx, .{ .bucket = "files", .key = "hello.txt" });
        if (f == .failure) step.fail();
        """;

    public const string Kotlin = """
        span("file.read") {
            text(filesGet("files", "hello.txt").body.decodeToString())
        }
        """;

    public const string Dart = """
        final file = await span('file.read', () =>
            filesGet(bucket: 'files', key: 'hello.txt'));
        """;
}
