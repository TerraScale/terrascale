#if NET10_0
using System.Runtime.InteropServices;
#else
using System.Runtime.InteropServices.WebAssembly;
#endif
using System.Text;
using System.Text.Json;

namespace TerraScale.Guest;

public enum HostModule
{
    Db,
    Files,
    Queues,
    Jobs,
    Auth,
    Secrets,
    HttpFetch,
    Crypto,
    Realtime,
    Log,
    AppCall,
    Telemetry,
}

public sealed record HostRawOk(JsonElement Result, ReadOnlyMemory<byte> Body);
public readonly union HostRawResult(HostRawOk, HostError);

public static unsafe class GuestAbi
{
    public const int MaxErrorBytes = 4096;

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "input_len")]
#else
    [WitImport("terrascale", "input-len")]
#endif
    private static extern int InputLength();

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "input_read")]
#else
    [WitImport("terrascale", "input-read")]
#endif
    private static extern void InputRead(int ptr);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "output_write")]
#else
    [WitImport("terrascale", "output-write")]
#endif
    private static extern void OutputWrite(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "error_write")]
#else
    [WitImport("terrascale", "error-write")]
#endif
    private static extern void ErrorWrite(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "response_read")]
#else
    [WitImport("terrascale", "response-read")]
#endif
    private static extern void ResponseRead(int ptr);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_db")]
#else
    [WitImport("terrascale", "ts-db")]
#endif
    private static extern int CallDb(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_files")]
#else
    [WitImport("terrascale", "ts-files")]
#endif
    private static extern int CallFiles(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_queues")]
#else
    [WitImport("terrascale", "ts-queues")]
#endif
    private static extern int CallQueues(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_jobs")]
#else
    [WitImport("terrascale", "ts-jobs")]
#endif
    private static extern int CallJobs(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_auth")]
#else
    [WitImport("terrascale", "ts-auth")]
#endif
    private static extern int CallAuth(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_secrets")]
#else
    [WitImport("terrascale", "ts-secrets")]
#endif
    private static extern int CallSecrets(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_http_fetch")]
#else
    [WitImport("terrascale", "ts-http-fetch")]
#endif
    private static extern int CallHttpFetch(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_crypto")]
#else
    [WitImport("terrascale", "ts-crypto")]
#endif
    private static extern int CallCrypto(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_realtime")]
#else
    [WitImport("terrascale", "ts-realtime")]
#endif
    private static extern int CallRealtime(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_log")]
#else
    [WitImport("terrascale", "ts-log")]
#endif
    private static extern int CallLog(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_app_call")]
#else
    [WitImport("terrascale", "ts-app-call")]
#endif
    private static extern int CallAppCall(int ptr, int length);

#if NET10_0
    [WasmImportLinkage, DllImport("terrascale", EntryPoint = "ts_telemetry")]
#else
    [WitImport("terrascale", "ts-telemetry")]
#endif
    private static extern int CallTelemetry(int ptr, int length);

    public static byte[] ReadInput()
    {
        var bytes = new byte[InputLength()];
        fixed (byte* ptr = bytes)
        {
            InputRead((int)ptr);
        }
        return bytes;
    }

    public static void WriteOutput(ReadOnlySpan<byte> data)
    {
        fixed (byte* ptr = data)
        {
            OutputWrite((int)ptr, data.Length);
        }
    }

    public static int Fail(string message)
    {
        var text = string.IsNullOrEmpty(message) ? "guest error" : message;
        var bytes = Encoding.UTF8.GetBytes(text);
        if (bytes.Length > MaxErrorBytes)
        {
            var limit = MaxErrorBytes;
            while (limit > 0 && (bytes[limit] & 0xC0) == 0x80)
            {
                limit--;
            }

            bytes = bytes[..limit];
        }

        fixed (byte* ptr = bytes)
        {
            ErrorWrite((int)ptr, bytes.Length);
        }
        return 1;
    }

    public static HostRawResult Call(HostModule module, Action<Utf8JsonWriter> writeMeta, ReadOnlySpan<byte> body = default)
    {
        var requestFrame = AbiFrame.Encode(writeMeta, body);
        int size;
        fixed (byte* ptr = requestFrame)
        {
            size = module switch
            {
                HostModule.Db => CallDb((int)ptr, requestFrame.Length),
                HostModule.Files => CallFiles((int)ptr, requestFrame.Length),
                HostModule.Queues => CallQueues((int)ptr, requestFrame.Length),
                HostModule.Jobs => CallJobs((int)ptr, requestFrame.Length),
                HostModule.Auth => CallAuth((int)ptr, requestFrame.Length),
                HostModule.Secrets => CallSecrets((int)ptr, requestFrame.Length),
                HostModule.HttpFetch => CallHttpFetch((int)ptr, requestFrame.Length),
                HostModule.Crypto => CallCrypto((int)ptr, requestFrame.Length),
                HostModule.Realtime => CallRealtime((int)ptr, requestFrame.Length),
                HostModule.Log => CallLog((int)ptr, requestFrame.Length),
                HostModule.AppCall => CallAppCall((int)ptr, requestFrame.Length),
                HostModule.Telemetry => CallTelemetry((int)ptr, requestFrame.Length),
                _ => 0,
            };
        }
        var responseBytes = new byte[size];
        fixed (byte* ptr = responseBytes)
        {
            ResponseRead((int)ptr);
        }

        return AbiFrame.Decode(responseBytes) switch
        {
            DecodedFrame decoded => ParseHostEnvelope(decoded),
            FrameError error => HostError.Internal(error.Message),
        };
    }

    private static HostRawResult ParseHostEnvelope(DecodedFrame frame)
    {
        var meta = frame.Meta;
        if (GuestJson.GetBool(meta, "ok"))
        {
            var result = GuestJson.GetElement(meta, "result");
            return new HostRawOk(result, frame.Body);
        }

        if (meta.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.Object)
        {
            return new HostError(
                GuestJson.GetString(errEl, "code", "internal"),
                GuestJson.GetString(errEl, "message", "Host call failed."),
                GuestJson.GetBool(errEl, "retryable"));
        }

        return HostError.Internal("Malformed host error envelope.");
    }
}
