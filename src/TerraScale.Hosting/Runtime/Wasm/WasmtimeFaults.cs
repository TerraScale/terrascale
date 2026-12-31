using System.Globalization;
using System.Text;
using TerraScale.Hosting.Runtime.Wasm.Native;

namespace TerraScale.Hosting;

public readonly record struct WasmtimeTrapFrame(
    uint FuncIndex,
    string? ModuleName,
    string? FuncName,
    nuint ModuleOffset,
    nuint CodeOffset);

internal static unsafe class WasmtimeFaults
{
    public static GuestFailure FromTrap(nint trap, GuestFault? overrideFault = null, string? overrideMessage = null)
    {
        if (trap == 0)
        {
            return new GuestFailure(overrideFault ?? GuestFault.Trap, Truncate(overrideMessage ?? "The application trapped."));
        }

        try
        {
            var hasCode = WasmtimeNative.TrapCode(trap, out var rawCode);
            var trapCode = (WasmtimeTrapCode)rawCode;
            var rawMessage = ReadTrapMessage(trap);
            var frames = ReadTrapFrames(trap);

            var fault = overrideFault ?? ClassifyTrap(hasCode, trapCode, rawMessage);
            var headline = !string.IsNullOrEmpty(overrideMessage)
                ? overrideMessage
                : BuildHeadline(hasCode, trapCode, rawMessage);

            var formatted = FormatWithBacktrace(headline, frames);
            return new GuestFailure(fault, Truncate(formatted));
        }
        finally
        {
            WasmtimeNative.TrapDelete(trap);
        }
    }

    public static GuestFailure FromError(nint error, GuestFault? overrideFault = null, string? overrideMessage = null)
    {
        if (error == 0)
        {
            return new GuestFailure(overrideFault ?? GuestFault.Trap, Truncate(overrideMessage ?? "The application execution failed."));
        }

        try
        {
            var frames = ReadErrorFrames(error);
            WasmtimeNative.ErrorMessage(error, out var msgVec);
            string rawMessage;
            try
            {
                rawMessage = WasmtimeNative.ReadUtf8TrimmedNull(msgVec);
            }
            finally
            {
                WasmtimeNative.ByteVecDelete(ref msgVec);
            }

            var fault = overrideFault ?? ClassifyErrorMessage(rawMessage);
            var headline = !string.IsNullOrEmpty(overrideMessage)
                ? overrideMessage
                : ExtractFirstLine(rawMessage);
            var formatted = FormatWithBacktrace(headline, frames);
            return new GuestFailure(fault, Truncate(formatted));
        }
        finally
        {
            WasmtimeNative.ErrorDelete(error);
        }
    }

    public static List<WasmtimeTrapFrame> ReadTrapFrames(nint trap)
    {
        WasmtimeNative.TrapTrace(trap, out var vec);
        return ReadFrameVec(ref vec);
    }

    public static List<WasmtimeTrapFrame> ReadErrorFrames(nint error)
    {
        WasmtimeNative.ErrorWasmTrace(error, out var vec);
        return ReadFrameVec(ref vec);
    }

    public static string Truncate(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        if (message.Length <= AppPlatformLimits.MaxErrorText
            && Encoding.UTF8.GetByteCount(message) <= AppPlatformLimits.MaxErrorText)
        {
            return message;
        }

        var maxChars = Math.Min(message.Length, AppPlatformLimits.MaxErrorText);
        var bytes = 0;
        var end = 0;
        while (end < maxChars)
        {
            var next = char.IsHighSurrogate(message[end]) && end + 1 < maxChars && char.IsLowSurrogate(message[end + 1])
                ? end + 2
                : end + 1;
            var charBytes = Encoding.UTF8.GetByteCount(message.AsSpan(end, next - end));
            if (bytes + charBytes > AppPlatformLimits.MaxErrorText)
            {
                break;
            }

            bytes += charBytes;
            end = next;
        }

        return message[..end];
    }

    private static List<WasmtimeTrapFrame> ReadFrameVec(ref WasmPtrVec vec)
    {
        try
        {
            var count = (int)Math.Min(vec.Size, 64);
            var list = new List<WasmtimeTrapFrame>(count);
            for (var i = 0; i < count; i++)
            {
                var frame = vec.Data[i];
                if (frame == 0)
                {
                    continue;
                }

                var funcIndex = WasmtimeNative.FrameFuncIndex(frame);
                var funcOffset = WasmtimeNative.FrameFuncOffset(frame);
                var moduleOffset = WasmtimeNative.FrameModuleOffset(frame);
                var modVec = WasmtimeNative.FrameModuleName(frame);
                var fnVec = WasmtimeNative.FrameFuncName(frame);
                var modName = modVec is not null && modVec->Size > 0 ? WasmtimeNative.ReadUtf8(modVec) : null;
                var fnName = fnVec is not null && fnVec->Size > 0 ? WasmtimeNative.ReadUtf8(fnVec) : null;
                list.Add(new WasmtimeTrapFrame(funcIndex, modName, fnName, moduleOffset, funcOffset));
            }

            return list;
        }
        finally
        {
            WasmtimeNative.FrameVecDelete(ref vec);
        }
    }

    private static string ReadTrapMessage(nint trap)
    {
        WasmtimeNative.TrapMessage(trap, out var vec);
        try
        {
            return WasmtimeNative.ReadUtf8TrimmedNull(vec);
        }
        finally
        {
            WasmtimeNative.ByteVecDelete(ref vec);
        }
    }

    private static GuestFault ClassifyTrap(bool hasCode, WasmtimeTrapCode code, string message)
    {
        if (hasCode)
        {
            return code switch
            {
                WasmtimeTrapCode.Interrupt => GuestFault.Cancelled,
                WasmtimeTrapCode.OutOfFuel => GuestFault.Fuel,
                WasmtimeTrapCode.AllocationTooLarge => GuestFault.Memory,
                _ => GuestFault.Trap,
            };
        }

        return ClassifyErrorMessage(message);
    }

    private static GuestFault ClassifyErrorMessage(string message)
    {
        if (message.Contains("epoch deadline", StringComparison.OrdinalIgnoreCase)
            || message.Contains("interrupt", StringComparison.OrdinalIgnoreCase))
        {
            return GuestFault.Cancelled;
        }

        if (message.Contains("out of fuel", StringComparison.OrdinalIgnoreCase))
        {
            return GuestFault.Fuel;
        }

        if (message.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
            || message.Contains("memory minimum size", StringComparison.OrdinalIgnoreCase)
            || message.Contains("cannot grow memory", StringComparison.OrdinalIgnoreCase)
            || message.Contains("GC heap growth failed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("exceeds limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("resource limit", StringComparison.OrdinalIgnoreCase))
        {
            return GuestFault.Memory;
        }

        return GuestFault.Trap;
    }

    private static string BuildHeadline(bool hasCode, WasmtimeTrapCode code, string rawMessage)
    {
        if (hasCode)
        {
            return code switch
            {
                WasmtimeTrapCode.StackOverflow => "wasm trap: call stack exhausted",
                WasmtimeTrapCode.MemoryOutOfBounds => "wasm trap: out of bounds memory access",
                WasmtimeTrapCode.HeapMisaligned => "wasm trap: unaligned atomic",
                WasmtimeTrapCode.TableOutOfBounds => "wasm trap: undefined element: out of bounds table access",
                WasmtimeTrapCode.IndirectCallToNull => "wasm trap: uninitialized element",
                WasmtimeTrapCode.BadSignature => "wasm trap: indirect call type mismatch",
                WasmtimeTrapCode.IntegerOverflow => "wasm trap: integer overflow",
                WasmtimeTrapCode.IntegerDivisionByZero => "wasm trap: integer divide by zero",
                WasmtimeTrapCode.BadConversionToInteger => "wasm trap: invalid conversion to integer",
                WasmtimeTrapCode.UnreachableCodeReached => "wasm trap: wasm `unreachable` instruction executed",
                WasmtimeTrapCode.Interrupt => "wasm trap: interrupt",
                WasmtimeTrapCode.OutOfFuel => "wasm trap: out of fuel",
                WasmtimeTrapCode.NullReference => "wasm trap: null reference",
                WasmtimeTrapCode.AllocationTooLarge => "wasm trap: allocation too large",
                _ => ExtractFirstLine(rawMessage),
            };
        }

        var first = ExtractFirstLine(rawMessage);
        return string.IsNullOrEmpty(first) ? "wasm trap" : first;
    }

    private static string FormatWithBacktrace(string headline, List<WasmtimeTrapFrame> frames)
    {
        if (frames.Count == 0)
        {
            return headline;
        }

        var sb = new StringBuilder(Math.Min(AppPlatformLimits.MaxErrorText, headline.Length + frames.Count * 80 + 48));
        sb.Append(headline);
        sb.Append('\n');
        sb.Append("error while executing at wasm backtrace:");

        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            var mod = string.IsNullOrEmpty(f.ModuleName) ? "<module>" : f.ModuleName;
            var fn = string.IsNullOrEmpty(f.FuncName)
                ? $"wasm-function[{f.FuncIndex.ToString(CultureInfo.InvariantCulture)}]"
                : f.FuncName;
            sb.Append('\n');
            sb.Append("    ");
            sb.Append(i.ToString(CultureInfo.InvariantCulture));
            sb.Append(": 0x");
            sb.Append(((ulong)f.ModuleOffset).ToString("x", CultureInfo.InvariantCulture));
            sb.Append(" - ");
            sb.Append(mod);
            sb.Append('!');
            sb.Append(fn);
            sb.Append('\n');
            sb.Append("       code: 0x");
            sb.Append(((ulong)f.CodeOffset).ToString("x", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static string ExtractFirstLine(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var nl = text.IndexOf('\n');
        var line = nl >= 0 ? text[..nl] : text;
        return line.Trim();
    }
}
