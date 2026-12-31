using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TerraScale.Cli.Auth;

internal static partial class CliConnections
{
    private static async Task WriteAsync(string path, string data, CancellationToken ct)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(data), ct);
            }
            File.Move(temp, path, true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private sealed class SessionStore
    {
        private readonly string account;
        private readonly string path;

        public SessionStore(Uri endpoint)
        {
            account = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri)));
            var folder = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            if (!Path.IsPathFullyQualified(folder))
            {
                throw new IOException();
            }
            path = Path.Combine(folder, "terrascale", account + ".json");
            Trusted = endpoint.IsLoopback || endpoint.AbsoluteUri == DefaultEndpoint + "/" || File.Exists(path + ".trusted");

        }

        public bool Trusted { get; }

        public Task TrustAsync(Uri endpoint, CancellationToken ct) => WriteAsync(path + ".trusted", endpoint.AbsoluteUri, ct);

        public async Task<FileStream> LockAsync(CancellationToken ct)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var start = Clock.GetTimestamp();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return File.Open(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                catch (IOException) when (Clock.GetElapsedTime(start).TotalSeconds < 30)
                {
                    await Task.Delay(100, ct);
                }
            }
        }

        public async Task<Session?> ReadAsync(CancellationToken ct)
        {
            if (!File.Exists(path))
            {
                return null;
            }
            var json = await File.ReadAllTextAsync(path, ct);
            if (json == "keychain")
            {
                var encoded = await KeychainAsync("read", null, ct) ?? throw new IOException();
                try
                {
                    json = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                }
                catch (FormatException)
                {
                    throw new IOException();
                }
            }
            return JsonSerializer.Deserialize<Session>(json, Program.CompactJson);
        }

        public async Task SaveAsync(Session session)
        {
            var json = JsonSerializer.Serialize(session, Program.CompactJson);
            var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
            var stored = await KeychainAsync("save", encoded, CancellationToken.None);
            if (OperatingSystem.IsMacOS() && stored != null && await KeychainAsync("read", null, CancellationToken.None) != encoded)
            {
                stored = null;
            }
            await WriteAsync(path, stored == null ? json : "keychain", CancellationToken.None);
        }

        public async Task DeleteAsync()
        {
            if (File.Exists(path) && await File.ReadAllTextAsync(path) == "keychain"
                && await KeychainAsync("delete", null, CancellationToken.None) == null)
            {
                throw new IOException();
            }
            File.Delete(path);
        }

        private async Task<string?> KeychainAsync(string operation, string? value, CancellationToken ct)
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsVault.Access("TerraScale/" + account, operation, value);
            }
            var mac = OperatingSystem.IsMacOS();
            var tool = mac ? "/usr/bin/security" : File.Exists("/usr/bin/secret-tool")
                ? "/usr/bin/secret-tool" : "/run/current-system/sw/bin/secret-tool";
            if (!File.Exists(tool) || (!mac && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"))))
            {
                return null;
            }
            var start = new ProcessStartInfo(tool)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                StandardInputEncoding = new UTF8Encoding(false),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            string[] args = (mac, operation) switch
            {
                (true, "save") => ["-i"],
                (true, "read") => ["find-generic-password", "-s", "TerraScale", "-a", account, "-w"],
                (true, _) => ["delete-generic-password", "-s", "TerraScale", "-a", account],
                (false, "save") => ["store", "--label=TerraScale CLI", "service", "TerraScale", "account", account],
                (false, "read") => ["lookup", "service", "TerraScale", "account", account],
                (false, _) => ["clear", "service", "TerraScale", "account", account],
            };
            foreach (var arg in args)
            {
                start.ArgumentList.Add(arg);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            try
            {
                using var process = Process.Start(start);
                if (process == null)
                {
                    return null;
                }
                using var registration = timeout.Token.Register(() =>
                {
                    try { process.Kill(); }
                    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                });
                var output = process.StandardOutput.ReadToEndAsync(ct);
                var errors = process.StandardError.ReadToEndAsync(ct);
                if (value != null)
                {
                    await process.StandardInput.WriteAsync(mac ? $"add-generic-password -U -s TerraScale -a {account} -w {value}\n" : value);
                }
                process.StandardInput.Close();
                await process.WaitForExitAsync(ct);
                var result = (await output).Trim();
                await errors;
                if (process.ExitCode != 0)
                {
                    return null;
                }
                return result;
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }
    }

    private static class WindowsVault
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct Credential
        {
            public int Flags;
            public int Type;
            public string Target;
            public IntPtr Comment;
            public long LastWritten;
            public int Size;
            public IntPtr Blob;
            public int Persist;
            public int Count;
            public IntPtr Attributes;
            public IntPtr Alias;
            public string User;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern bool CredWriteW(ref Credential credential, int flags);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern bool CredReadW(string target, int type, int flags, out IntPtr result);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern bool CredDeleteW(string target, int type, int flags);
        [DllImport("advapi32.dll")]
        private static extern void CredFree(IntPtr credential);

        public static string? Access(string target, string operation, string? value)
        {
            if (operation == "delete")
            {
                return CredDeleteW(target, 1, 0) ? "" : null;
            }
            if (value != null)
            {
                var blob = Marshal.StringToCoTaskMemUTF8(value);
                try
                {
                    var credential = new Credential { Target = target, User = "TerraScale", Type = 1, Persist = 2, Size = value.Length, Blob = blob };
                    return CredWriteW(ref credential, 0) ? "" : null;
                }
                finally
                {
                    Marshal.ZeroFreeCoTaskMemUTF8(blob);
                }
            }
            if (!CredReadW(target, 1, 0, out var pointer))
            {
                return null;
            }
            try
            {
                var item = Marshal.PtrToStructure<Credential>(pointer);
                return Marshal.PtrToStringUTF8(item.Blob, item.Size);
            }
            finally
            {
                CredFree(pointer);
            }
        }
    }
}
