using System.Buffers;
using System.Text.Json;
using Extism.Sdk;
using Extism.Sdk.Native;

namespace TerraScale.Hosting;

internal sealed class ExtismCallContext(AppInvocation invocation, CancellationToken hostCalls)
{
    public AppInvocation Invocation { get; } = invocation;
    public CancellationToken HostCalls { get; } = hostCalls;
}

internal static class ExtismHostBridge
{
    internal static readonly string[] StandardNames =
    [
        "ts_db",
        "ts_files",
        "ts_queues",
        "ts_jobs",
        "ts_auth",
        "ts_secrets",
        "ts_http_fetch",
        "ts_crypto",
        "ts_realtime",
        "ts_log",
    ];

    private const string HostNamespace = "extism:host/user";

    public static HostFunction[] CreateFunctions(IReadOnlyDictionary<string, IAppHostModule> modules)
    {
        var names = new List<string>(StandardNames.Length + modules.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var name in StandardNames)
        {
            if (seen.Add(name))
            {
                names.Add(name);
            }
        }

        foreach (var name in modules.Keys)
        {
            if (seen.Add(name))
            {
                names.Add(name);
            }
        }

        var functions = new HostFunction[names.Count];
        int created = 0;
        try
        {
            for (int i = 0; i < names.Count; i++)
            {
                var name = names[i];
                modules.TryGetValue(name, out var module);
                var maxCallBytes = string.Equals(name, "ts_files", StringComparison.Ordinal)
                    ? AppPlatformLimits.MaxFileCallBytes
                    : AppPlatformLimits.MaxHostCallBytes;
                var slot = new HostSlot(name, module, maxCallBytes);
                functions[i] = new HostFunction(
                    name,
                    [ExtismValType.I64],
                    [ExtismValType.I64],
                    slot,
                    static (current, inputs, outputs) => OnHostCall(current, inputs, outputs)).WithNamespace(HostNamespace);
                created++;
            }

            return functions;
        }
        catch
        {
            for (int i = 0; i < created; i++)
            {
                functions[i].Dispose();
            }

            throw;
        }
    }

    private static void OnHostCall(CurrentPlugin current, ReadOnlySpan<ExtismVal> inputs, Span<ExtismVal> outputs)
    {
        AbiFormat responseFormat = AbiFormat.Json;
        try
        {
            var slot = current.GetUserData<HostSlot>();
            var callContext = current.GetCallHostContext<ExtismCallContext>();
            if (slot is null || callContext is null || inputs.Length < 1 || outputs.Length < 1)
            {
                WriteFailureSafe(current, outputs, responseFormat, HostFailure.Internal());
                return;
            }

            responseFormat = callContext.Invocation.Manifest.Wire;
            long offset = inputs[0].v.i64;
            long rawLength = current.BlockLength(offset);
            if (rawLength < 0 || rawLength > slot.MaxCallBytes + AbiFrame.HeaderSize)
            {
                _ = callContext.Invocation.TryCharge(0);
                WriteFailureSafe(current, outputs, responseFormat, HostFailure.Limit("The host call exceeds the maximum size."));
                return;
            }

            byte[] requestBytes = rawLength == 0 ? [] : current.ReadBytes(offset).ToArray();
            if (requestBytes.Length > 0)
            {
                responseFormat = requestBytes[0] switch
                {
                    (byte)AbiFormat.Json => AbiFormat.Json,
                    (byte)AbiFormat.MessagePack => AbiFormat.MessagePack,
                    _ => responseFormat,
                };
            }

            AbiReadResult readResult = AbiFrame.Read(requestBytes);

            if (!callContext.Invocation.TryCharge(requestBytes.Length))
            {
                WriteFailureSafe(current, outputs, responseFormat, HostFailure.Limit("The invocation host call limit was exceeded."));
                return;
            }

            if (requestBytes.Length - AbiFrame.HeaderSize > slot.MaxCallBytes)
            {
                WriteFailureSafe(current, outputs, responseFormat, HostFailure.Limit("The host call exceeds the maximum size."));
                return;
            }

            AbiMessage? maybeMessage = readResult switch
            {
                AbiMessage valid => valid,
                AbiMalformed malformed => FailMalformed(current, outputs, responseFormat, malformed),
            };
            if (maybeMessage is not { } message)
            {
                return;
            }

            responseFormat = message.Format;

            if (callContext.HostCalls.IsCancellationRequested)
            {
                WriteFailureSafe(current, outputs, responseFormat, HostFailure.Timeout());
                return;
            }

            if (!message.Meta.TryGetProperty("op", out var opElement)
                || opElement.ValueKind != JsonValueKind.String
                || opElement.GetString() is not { Length: > 0 } op)
            {
                WriteFailureSafe(current, outputs, responseFormat, HostFailure.Invalid("Host call meta must include a non-empty op."));
                return;
            }

            if (slot.Module is null)
            {
                WriteFailureSafe(current, outputs, responseFormat, HostFailure.Unavailable("The requested host capability is unavailable."));
                return;
            }

            HostCallResult callResult;
            try
            {
                var request = new HostRequest(op, message.Meta, message.Body);
                var vt = slot.Module.CallAsync(callContext.Invocation, request, callContext.HostCalls);
                callResult = vt.IsCompletedSuccessfully
                    ? vt.Result
                    : vt.AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (callContext.HostCalls.IsCancellationRequested)
            {
                callResult = HostFailure.Timeout();
            }

            byte[] responseFrame = callResult switch
            {
                HostAnswer answer => EncodeAnswerChecked(responseFormat, answer, slot.MaxCallBytes),
                HostFailure failure => EncodeFailure(responseFormat, failure),
            };

            WriteFrameSafe(current, outputs, responseFormat, responseFrame);
        }
        catch
        {
            WriteFailureSafe(current, outputs, responseFormat, HostFailure.Internal());
        }
    }

    private static byte[] EncodeAnswerChecked(AbiFormat format, HostAnswer answer, int maxCallBytes)
    {
        if (answer.Body.Length > maxCallBytes)
        {
            return EncodeFailure(format, HostFailure.Limit("The host call response exceeds the maximum size."));
        }

        byte[] frame = EncodeAnswer(format, answer);
        if (frame.Length - AbiFrame.HeaderSize > maxCallBytes)
        {
            return EncodeFailure(format, HostFailure.Limit("The host call response exceeds the maximum size."));
        }

        return frame;
    }

    private static byte[] EncodeAnswer(AbiFormat format, HostAnswer answer)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok"u8, true);
            writer.WritePropertyName("result"u8);
            if (answer.Result.ValueKind == JsonValueKind.Undefined)
            {
                writer.WriteNullValue();
            }
            else
            {
                answer.Result.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return AbiFrame.Write(format, doc.RootElement, answer.Body);
    }

    private static byte[] EncodeFailure(AbiFormat format, HostFailure failure)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("ok"u8, false);
            writer.WritePropertyName("error"u8);
            writer.WriteStartObject();
            writer.WriteString("code"u8, failure.Code);
            writer.WriteString("message"u8, ExtismFaults.Truncate(failure.Message));
            writer.WriteBoolean("retryable"u8, failure.Retryable);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return AbiFrame.Write(format, doc.RootElement, ReadOnlyMemory<byte>.Empty);
    }

    private static AbiMessage? FailMalformed(
        CurrentPlugin current, Span<ExtismVal> outputs, AbiFormat format, AbiMalformed malformed)
    {
        WriteFailureSafe(current, outputs, format, HostFailure.Invalid(malformed.Reason));
        return null;
    }

    private static void WriteFrameSafe(CurrentPlugin current, Span<ExtismVal> outputs, AbiFormat format, byte[] frame)
    {
        try
        {
            long offset = current.WriteBytes(frame);
            outputs[0] = new ExtismVal { t = ExtismValType.I64, v = new ExtismValUnion { i64 = offset } };
        }
        catch
        {
            WriteFailureSafe(current, outputs, format, HostFailure.Internal());
        }
    }

    private static void WriteFailureSafe(CurrentPlugin current, Span<ExtismVal> outputs, AbiFormat format, HostFailure failure)
    {
        if (outputs.Length < 1)
        {
            return;
        }

        long offset = 0;
        try
        {
            byte[] frame = EncodeFailure(format, failure);
            offset = current.WriteBytes(frame);
        }
        catch
        {
            offset = 0;
        }

        outputs[0] = new ExtismVal { t = ExtismValType.I64, v = new ExtismValUnion { i64 = offset } };
    }

    private sealed record HostSlot(string Name, IAppHostModule? Module, int MaxCallBytes);
}
