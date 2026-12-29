using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal sealed record AppSecretPayload(string Kind, string Value, string? Password);

internal readonly union AppSecretPayloadResult(AppSecretPayload, HostingError);

internal static class AppSecretInput
{
    private const int MaxSecretBytes = AppPlatformLimits.MaxSecretBytes;

    internal static async ValueTask<AppSecretPayloadResult> ReadAsync(
        string name,
        string kind,
        string? filePath,
        bool fromStdin,
        string? passwordFile,
        bool passwordStdin,
        CancellationToken ct)
    {
        if (kind is not ("text" or "pem" or "pkcs12"))
        {
            return HostingError.Invalid("Secret kind must be text, pem or pkcs12.");
        }

        if (filePath is not null && fromStdin)
        {
            return HostingError.Invalid("Choose either --file or --stdin, not both.");
        }

        if (passwordFile is not null && passwordStdin)
        {
            return HostingError.Invalid("Choose either --password-file or --password-stdin, not both.");
        }

        if (kind != "pkcs12" && (passwordFile is not null || passwordStdin))
        {
            return HostingError.Invalid("A password is only allowed for pkcs12 secrets.");
        }

        if (fromStdin && passwordStdin)
        {
            return HostingError.Invalid("Use --file for the certificate when supplying the password via --password-stdin.");
        }

        byte[]? rawBytes = null;
        char[]? passwordChars = null;
        try
        {
            if (filePath is not null)
            {
                if (!File.Exists(filePath))
                {
                    return HostingError.Invalid($"Secret file '{filePath}' was not found.");
                }

                var info = new FileInfo(filePath);
                if (info.Length == 0)
                {
                    return HostingError.Invalid($"Secret file '{filePath}' is empty.");
                }

                if (info.Length > MaxSecretBytes)
                {
                    return HostingError.Invalid($"Secret file '{filePath}' exceeds the {MaxSecretBytes}-byte limit.");
                }

                rawBytes = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            }
            else if (fromStdin || Console.IsInputRedirected)
            {
                rawBytes = await ReadBoundedStdinAsync(MaxSecretBytes, ct).ConfigureAwait(false);
                if (rawBytes is null)
                {
                    return HostingError.Invalid($"Secret input exceeds the {MaxSecretBytes}-byte limit.");
                }

                if (rawBytes.Length == 0)
                {
                    return HostingError.Invalid("Secret value from stdin is empty.");
                }
            }
            else
            {
                if (kind == "pkcs12")
                {
                    return HostingError.Invalid("Provide pkcs12 bytes with --file PATH or --stdin.");
                }

                var prompted = ReadHiddenLine($"Enter value for secret {name}: ", ct);
                if (prompted is null)
                {
                    return HostingError.Invalid("Canceled.");
                }

                if (prompted.Length == 0)
                {
                    return HostingError.Invalid("Secret value cannot be empty.");
                }

                try
                {
                    rawBytes = Encoding.UTF8.GetBytes(prompted);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(prompted.AsSpan()));
                }

                if (rawBytes.Length > MaxSecretBytes)
                {
                    return HostingError.Invalid($"Secret value exceeds the {MaxSecretBytes}-byte limit.");
                }
            }

            string value;
            if (kind == "pkcs12")
            {
                value = Convert.ToBase64String(rawBytes);
            }
            else
            {
                var trimmedLength = TrimTrailingNewline(rawBytes);
                if (trimmedLength == 0)
                {
                    return HostingError.Invalid("Secret value cannot be empty.");
                }

                try
                {
                    value = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(rawBytes, 0, trimmedLength);
                }
                catch (DecoderFallbackException)
                {
                    return HostingError.Invalid("Secret value must be valid UTF-8 for kind text or pem.");
                }
            }

            string? password = null;
            if (kind == "pkcs12")
            {
                if (passwordFile is not null)
                {
                    if (!File.Exists(passwordFile))
                    {
                        return HostingError.Invalid($"Password file '{passwordFile}' was not found.");
                    }

                    var passBytes = await File.ReadAllBytesAsync(passwordFile, ct).ConfigureAwait(false);
                    try
                    {
                        var trimmed = TrimTrailingNewline(passBytes);
                        password = Encoding.UTF8.GetString(passBytes, 0, trimmed);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(passBytes);
                    }
                }
                else if (passwordStdin)
                {
                    var passBytes = await ReadBoundedStdinAsync(4096, ct).ConfigureAwait(false);
                    if (passBytes is null)
                    {
                        return HostingError.Invalid("Password input is too long.");
                    }

                    try
                    {
                        var trimmed = TrimTrailingNewline(passBytes);
                        password = Encoding.UTF8.GetString(passBytes, 0, trimmed);
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(passBytes);
                    }
                }
                else if (!Console.IsInputRedirected)
                {
                    passwordChars = ReadHiddenLine($"Enter password for PKCS#12 secret {name} (leave empty if none): ", ct);
                    if (passwordChars is null)
                    {
                        return HostingError.Invalid("Canceled.");
                    }

                    if (passwordChars.Length > 0)
                    {
                        password = new string(passwordChars);
                    }
                }
            }

            return new AppSecretPayload(kind, value, password);
        }
        finally
        {
            if (rawBytes is not null)
            {
                CryptographicOperations.ZeroMemory(rawBytes);
            }

            if (passwordChars is not null)
            {
                CryptographicOperations.ZeroMemory(System.Runtime.InteropServices.MemoryMarshal.AsBytes(passwordChars.AsSpan()));
            }
        }
    }

    private static int TrimTrailingNewline(byte[] bytes)
    {
        var length = bytes.Length;
        if (length > 0 && bytes[length - 1] == '\n')
        {
            length--;
            if (length > 0 && bytes[length - 1] == '\r')
            {
                length--;
            }
        }

        return length;
    }

    private static async ValueTask<byte[]?> ReadBoundedStdinAsync(int maxBytes, CancellationToken ct)
    {
        using var stdin = Console.OpenStandardInput();
        using var ms = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var read = await stdin.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    return ms.ToArray();
                }

                if (ms.Length + read > maxBytes)
                {
                    return null;
                }

                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static char[]? ReadHiddenLine(string prompt, CancellationToken ct)
    {
        Console.Error.Write(prompt);
        var chars = new List<char>(64);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var key = Console.ReadKey(intercept: true);
                if (key.Key == ConsoleKey.Enter)
                {
                    Console.Error.WriteLine();
                    return [.. chars];
                }

                if (key.Key == ConsoleKey.Backspace)
                {
                    if (chars.Count > 0)
                    {
                        chars.RemoveAt(chars.Count - 1);
                    }

                    continue;
                }

                if (key.Key == ConsoleKey.C && (key.Modifiers & ConsoleModifiers.Control) != 0)
                {
                    Console.Error.WriteLine();
                    return null;
                }

                if (!char.IsControl(key.KeyChar))
                {
                    chars.Add(key.KeyChar);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine();
            return null;
        }
        finally
        {
            for (var i = 0; i < chars.Count; i++)
            {
                chars[i] = '\0';
            }
        }
    }
}
