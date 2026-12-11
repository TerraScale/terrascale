const std = @import("std");

pub fn build(b: *std.Build) void {
    const target = b.standardTargetOptions(.{});
    const optimize = b.standardOptimizeOption(.{});
    const sqlite_lib_dir = b.option([]const u8, "sqlite-lib-dir", "Directory containing libe_sqlite3.so") orelse
        "/home/mariogk/.nuget/packages/sqlite/3.53.4/runtimes/linux-x64/native";

    const mod = b.createModule(.{
        .root_source_file = b.path("src/main.zig"),
        .target = target,
        .optimize = optimize,
        .link_libc = true,
    });

    const exe = b.addExecutable(.{
        .name = "core-bench-zig",
        .root_module = mod,
    });
    exe.addLibraryPath(.{ .cwd_relative = sqlite_lib_dir });
    exe.addRPath(.{ .cwd_relative = sqlite_lib_dir });
    mod.linkSystemLibrary("e_sqlite3", .{ .needed = true });
    mod.linkSystemLibrary("m", .{ .needed = true });
    b.installArtifact(exe);
}
