using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using Jint;
using Jint.Native;
using Jint.Native.Json;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace TerraScale.Functions.JavaScript;

internal static class Natives
{
    private const int MaxBinaryBytes = 32 * 1024 * 1024;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly string[] Levels = ["debug", "info", "warn", "error"];

    public static JsObject Install(Engine engine, RunState state)
    {
        var native = new JsObject(engine);
        Add(engine, native, "hostCall", (_, args) => state.HostCall(Text(args, 0), At(args, 1)));
        Add(engine, native, "hostSync", (_, args) => state.HostSync(Text(args, 0), At(args, 1)));
        Add(engine, native, "log", (_, args) => Log(engine, state, Text(args, 0), At(args, 1)));
        Add(engine, native, "timer", (_, args) => state.AddTimer(At(args, 0), TypeConverter.ToNumber(At(args, 1)), TypeConverter.ToBoolean(At(args, 2)), At(args, 3)));
        Add(engine, native, "clearTimer", (_, args) => { state.ClearTimer((long)TypeConverter.ToNumber(At(args, 0))); return JsValue.Undefined; });
        Add(engine, native, "now", (_, _) => state.ElapsedMilliseconds);
        native.Set("timeOrigin", state.TimeOrigin);
        Add(engine, native, "utf8Encode", (_, args) => Bytes(engine, Encoding.UTF8.GetBytes(Text(args, 0))));
        Add(engine, native, "utf8Decode", (_, args) => Utf8Decode(engine, ReadBytes(engine, At(args, 0)), TypeConverter.ToBoolean(At(args, 1))));
        Add(engine, native, "base64Encode", (_, args) => Convert.ToBase64String(ReadBytes(engine, At(args, 0))));
        Add(engine, native, "base64Decode", (_, args) => Bytes(engine, Base64(engine, Text(args, 0))));
        Add(engine, native, "btoa", (_, args) => Btoa(engine, Text(args, 0)));
        Add(engine, native, "atob", (_, args) => Atob(engine, Text(args, 0)));
        Add(engine, native, "random", (_, args) => Random(engine, state, At(args, 0)));
        Add(engine, native, "uuid", (_, _) => Uuid(state));
        Add(engine, native, "digest", (_, args) => Bytes(engine, Digest(engine, Text(args, 0), ReadBytes(engine, At(args, 1)))));
        Add(engine, native, "hmac", (_, args) => Bytes(engine, Hmac(engine, Text(args, 0), ReadBytes(engine, At(args, 1)), ReadBytes(engine, At(args, 2)))));
        Add(engine, native, "equalBytes", (_, args) => CryptographicOperations.FixedTimeEquals(ReadBytes(engine, At(args, 0)), ReadBytes(engine, At(args, 1))));
        Add(engine, native, "parseUrl", (_, args) => Url(engine, UrlParser.Parse(Text(args, 0), At(args, 1).IsUndefined() ? null : Text(args, 1))));
        Add(engine, native, "buildUrl", (_, args) => UrlParser.Build(StringArray(At(args, 0))) is { } built ? built : JsValue.Null);
        InstallConsole(engine, state);
        return native;
    }

    public static byte[] ReadBytes(Engine engine, JsValue value)
    {
        if (value.IsUint8Array())
        {
            return value.AsUint8Array();
        }

        throw new JavaScriptException(engine.Intrinsics.TypeError, "expected a Uint8Array");
    }

    public static JsValue Bytes(Engine engine, ReadOnlySpan<byte> bytes) => engine.Intrinsics.Uint8Array.Construct(bytes);

    public static string Text(JsValue[] args, int index) => TypeConverter.ToString(At(args, index));

    public static JsValue At(JsValue[] args, int index) => index < args.Length ? args[index] : JsValue.Undefined;

    public static string Format(Engine engine, JsValue value) => value switch
    {
        JsString text => text.ToString(),
        ObjectInstance error when error.HasProperty("stack") && error.Get("stack") is JsString stack
            && error.Get("message") is JsString => stack.ToString(),
        ObjectInstance obj => Serialize(engine, obj),
        _ => TypeConverter.ToString(value),
    };

    private static void Add(Engine engine, JsObject target, string name, Func<JsValue, JsValue[], JsValue> body) =>
        target.Set(name, new ClrFunction(engine, name, body));

    private static void InstallConsole(Engine engine, RunState state)
    {
        var console = new JsObject(engine);
        foreach (var (name, level) in new[] { ("log", "info"), ("info", "info"), ("debug", "debug"), ("warn", "warn"), ("error", "error"), ("trace", "debug") })
        {
            Add(engine, console, name, (_, args) => Log(engine, state, level, engine.Intrinsics.Array.ConstructFast(args)));
        }

        _ = console.PreventExtensions();
        engine.SetValue("console", console);
    }

    private static JsValue Log(Engine engine, RunState state, string level, JsValue items)
    {
        if (!Levels.Contains(level))
        {
            level = "info";
        }

        var parts = new List<string>();
        if (items is JsArray array)
        {
            for (uint index = 0; index < array.Length; index++)
            {
                parts.Add(Format(engine, array[index]));
            }
        }

        state.Log(level, string.Join(' ', parts), engine.Advanced.StackTrace);
        return JsValue.Undefined;
    }

    private static string Serialize(Engine engine, ObjectInstance value)
    {
        try
        {
            var json = new JsonSerializer(engine).Serialize(value);
            return json.IsUndefined() ? TypeConverter.ToString(value) : json.ToString();
        }
        catch (JavaScriptException)
        {
            return "[object]";
        }
    }

    private static JsValue Utf8Decode(Engine engine, byte[] bytes, bool fatal)
    {
        try
        {
            return fatal ? StrictUtf8.GetString(bytes) : Encoding.UTF8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, "The encoded data was not valid utf-8");
        }
    }

    private static byte[] Base64(Engine engine, string text)
    {
        var buffer = new byte[(text.Length * 3 / 4) + 3];
        if (text.Length > MaxBinaryBytes * 2 || !Convert.TryFromBase64String(text, buffer, out var written))
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, "invalid base64");
        }

        return buffer[..written];
    }

    private static JsValue Btoa(Engine engine, string text)
    {
        var bytes = new byte[text.Length];
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] > 0xFF)
            {
                throw new JavaScriptException(engine.Intrinsics.Error, "btoa: the string contains characters outside of the Latin1 range");
            }

            bytes[index] = (byte)text[index];
        }

        return Convert.ToBase64String(bytes);
    }

    private static JsValue Atob(Engine engine, string text)
    {
        var clean = new string([.. text.Where(c => !char.IsWhiteSpace(c))]);
        if (clean.Length % 4 != 0)
        {
            clean = clean.TrimEnd('=');
            clean = clean.PadRight(clean.Length + ((4 - (clean.Length % 4)) % 4), '=');
        }

        var bytes = Base64(engine, clean);
        return string.Create(bytes.Length, bytes, static (span, source) =>
        {
            for (var index = 0; index < source.Length; index++)
            {
                span[index] = (char)source[index];
            }
        });
    }

    private static string Uuid(RunState state)
    {
        Span<byte> bytes = stackalloc byte[16];
        state.Random(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes, true).ToString("D");
    }

    private static JsValue Random(Engine engine, RunState state, JsValue target)
    {
        if (target is not JsTypedArray array || !target.IsUint8Array() || array.Length > 65536)
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, "random needs a Uint8Array of at most 65536 bytes");
        }

        var bytes = new byte[(int)array.Length];
        state.Random(bytes);
        for (var index = 0; index < bytes.Length; index++)
        {
            array[index] = (int)bytes[index];
        }

        return target;
    }

    [SuppressMessage("Security", "CA5350", Justification = "Web Crypto offers SHA-1 for legacy webhook signatures.")]
    private static byte[] Digest(Engine engine, string algorithm, byte[] data) => algorithm switch
    {
        "SHA-1" => SHA1.HashData(data),
        "SHA-256" => SHA256.HashData(data),
        "SHA-384" => SHA384.HashData(data),
        "SHA-512" => SHA512.HashData(data),
        _ => throw new JavaScriptException(engine.Intrinsics.TypeError, $"digest algorithm {algorithm} is not supported"),
    };

    [SuppressMessage("Security", "CA5350", Justification = "Web Crypto offers SHA-1 for legacy webhook signatures.")]
    private static byte[] Hmac(Engine engine, string algorithm, byte[] key, byte[] data) => algorithm.ToUpperInvariant() switch
    {
        "SHA-1" => HMACSHA1.HashData(key, data),
        "SHA-256" => HMACSHA256.HashData(key, data),
        "SHA-384" => HMACSHA384.HashData(key, data),
        "SHA-512" => HMACSHA512.HashData(key, data),
        _ => throw new JavaScriptException(engine.Intrinsics.TypeError, $"HMAC hash {algorithm} is not supported"),
    };

    private static JsValue Url(Engine engine, string[]? parts)
    {
        if (parts is null)
        {
            return JsValue.Null;
        }

        var values = new JsValue[parts.Length];
        for (var index = 0; index < parts.Length; index++)
        {
            values[index] = parts[index];
        }

        return engine.Intrinsics.Array.ConstructFast(values);
    }

    private static string[] StringArray(JsValue value)
    {
        if (value is not JsArray array || array.Length > 16)
        {
            return [];
        }

        var result = new string[array.Length];
        for (uint index = 0; index < array.Length; index++)
        {
            result[index] = TypeConverter.ToString(array[index]);
        }

        return result;
    }

    public static ReadOnlyMemory<byte> ToJson(Engine engine, JsValue value)
    {
        var writer = new ArrayBufferWriter<byte>();
        return new JsonSerializer(engine).Serialize(value, writer) ? writer.WrittenMemory : "null"u8.ToArray();
    }

    public static JsValue FromJson(Engine engine, ReadOnlySpan<byte> json) =>
        json.IsEmpty ? JsValue.Undefined : new JsonParser(engine).Parse(json);
}
