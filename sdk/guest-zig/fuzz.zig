const std = @import("std");
const ts = @import("terrascale.zig");
export fn LLVMFuzzerTestOneInput(ptr: [*]const u8, len: usize) c_int {
    var buffer: [65536]u8 = undefined;
    var arena = std.heap.FixedBufferAllocator.init(&buffer);
    const data = ptr[0..len];
    const frame = ts.decode(data) catch ts.Frame{ .meta = data, .body = "" };
    var context = ts.Context{ .allocator = arena.allocator(), .request = frame };
    _ = context.input(ts.Request) catch {};
    _ = context.input(std.json.Value) catch {};
    return 0;
}
