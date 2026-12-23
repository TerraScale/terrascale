using System.Runtime.InteropServices;

namespace TerraScale.Functions.Runner.Launcher;

internal readonly union SpawnResult(SpawnedProcess, SpawnFailed);

internal sealed record SpawnedProcess(int Pid, int Socket, int ErrorPipe, int Pidfd);

internal sealed record SpawnFailed(string Reason);

internal static unsafe partial class PosixSpawn
{
    private const int AddressFamilyUnix = 1;
    private const int SocketStream = 1;
    private const int SocketCloseOnExec = 0x80000;
    private const int OpenReadWrite = 2;
    private const short SetSignalDefault = 0x04;
    private const short SetSignalMask = 0x08;
    private const int WaitNoHang = 1;
    private const int NoSuchProcess = 3;
    private const long PidfdOpen = 434;
    private const long PidfdSendSignal = 424;

    public const int SignalKill = 9;
    public const int SignalStop = 19;
    public const int SignalContinue = 18;
    private const int ChildDescriptor = 3;
    private const int ActionsBytes = 128;
    private const int AttributesBytes = 512;
    private const int SignalSetBytes = 128;

    [LibraryImport("libc", EntryPoint = "socketpair", SetLastError = true)]
    private static partial int SocketPair(int domain, int type, int protocol, int* sockets);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_init")]
    private static partial int ActionsInit(byte* actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_destroy")]
    private static partial int ActionsDestroy(byte* actions);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_adddup2")]
    private static partial int ActionsDuplicate(byte* actions, int descriptor, int target);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addopen", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int ActionsOpen(byte* actions, int descriptor, string path, int flags, uint mode);

    [LibraryImport("libc", EntryPoint = "posix_spawn_file_actions_addchdir_np", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int ActionsChangeDirectory(byte* actions, string path);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_init")]
    private static partial int AttributesInit(byte* attributes);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_destroy")]
    private static partial int AttributesDestroy(byte* attributes);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setflags")]
    private static partial int AttributesFlags(byte* attributes, short flags);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigdefault")]
    private static partial int AttributesSignalDefault(byte* attributes, byte* signals);

    [LibraryImport("libc", EntryPoint = "posix_spawnattr_setsigmask")]
    private static partial int AttributesSignalMask(byte* attributes, byte* signals);

    [LibraryImport("libc", EntryPoint = "sigfillset")]
    private static partial int FillSignals(byte* signals);

    [LibraryImport("libc", EntryPoint = "sigemptyset")]
    private static partial int EmptySignals(byte* signals);

    [LibraryImport("libc", EntryPoint = "posix_spawn", SetLastError = true)]
    private static partial int Spawn(int* pid, byte* path, byte* actions, byte* attributes, byte** argv, byte** envp);

    [LibraryImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static partial int WaitPid(int pid, int* status, int options);

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static partial long Syscall(long number, long first, long second, long third, long fourth);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);

    [LibraryImport("libc", EntryPoint = "pipe2", SetLastError = true)]
    private static partial int Pipe(int* descriptors, int flags);

    public static SpawnResult Start(string path, IReadOnlyList<string> arguments, IReadOnlyList<string> environment, string workingDirectory)
    {
        var sockets = stackalloc int[2];
        if (SocketPair(AddressFamilyUnix, SocketStream | SocketCloseOnExec, 0, sockets) != 0)
        {
            return new SpawnFailed($"socketpair failed (errno {Marshal.GetLastPInvokeError()})");
        }

        var errors = stackalloc int[2];
        if (Pipe(errors, SocketCloseOnExec) != 0)
        {
            _ = Close(sockets[0]);
            _ = Close(sockets[1]);
            return new SpawnFailed($"pipe2 failed (errno {Marshal.GetLastPInvokeError()})");
        }

        var actions = stackalloc byte[ActionsBytes];
        var attributes = stackalloc byte[AttributesBytes];
        var all = stackalloc byte[SignalSetBytes];
        var none = stackalloc byte[SignalSetBytes];
        _ = ActionsInit(actions);
        _ = AttributesInit(attributes);
        var strings = new List<nint>();
        try
        {
            if (ActionsOpen(actions, 0, "/dev/null", OpenReadWrite, 0) != 0
                || ActionsOpen(actions, 1, "/dev/null", OpenReadWrite, 0) != 0
                || ActionsDuplicate(actions, errors[1], 2) != 0
                || ActionsDuplicate(actions, sockets[1], ChildDescriptor) != 0
                || ActionsChangeDirectory(actions, workingDirectory) != 0)
            {
                return Fail(sockets, errors, "the spawn file actions could not be set");
            }

            _ = FillSignals(all);
            _ = EmptySignals(none);
            if (AttributesSignalDefault(attributes, all) != 0 || AttributesSignalMask(attributes, none) != 0 || AttributesFlags(attributes, SetSignalDefault | SetSignalMask) != 0)
            {
                return Fail(sockets, errors, "the spawn signal attributes could not be set");
            }

            var argv = Strings(strings, [path, .. arguments]);
            var envp = Strings(strings, environment);
            var file = (byte*)Marshal.StringToCoTaskMemUTF8(path);
            strings.Add((nint)file);
            int pid;
            var result = Spawn(&pid, file, actions, attributes, argv, envp);
            if (result != 0)
            {
                return Fail(sockets, errors, $"posix_spawn failed (error {result})");
            }

            _ = Close(sockets[1]);
            _ = Close(errors[1]);
            return new SpawnedProcess(pid, sockets[0], errors[0], (int)Syscall(PidfdOpen, pid, 0, 0, 0));
        }
        finally
        {
            _ = ActionsDestroy(actions);
            _ = AttributesDestroy(attributes);
            foreach (var pointer in strings)
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
    }

    public static int? Reap(int pid)
    {
        int status;
        var result = WaitPid(pid, &status, WaitNoHang);
        if (result != pid)
        {
            return null;
        }

        return (status & 0x7f) == 0 ? (status >> 8) & 0xff : 128 + (status & 0x7f);
    }

    public static int Send(int pid, int pidfd, int signal) =>
        Sent(pidfd >= 0 ? (int)Syscall(PidfdSendSignal, pidfd, signal, 0, 0) : Kill(pid, signal));

    public static void Release(int descriptor)
    {
        if (descriptor >= 0)
        {
            _ = Close(descriptor);
        }
    }

    private static int Sent(int result) => result == 0 || Marshal.GetLastPInvokeError() is var error && error == NoSuchProcess ? 0 : Marshal.GetLastPInvokeError();

    private static SpawnFailed Fail(int* sockets, int* errors, string reason)
    {
        _ = Close(sockets[0]);
        _ = Close(sockets[1]);
        _ = Close(errors[0]);
        _ = Close(errors[1]);
        return new SpawnFailed(reason);
    }

    private static byte** Strings(List<nint> owned, IReadOnlyList<string> values)
    {
        var array = (byte**)Marshal.AllocCoTaskMem((values.Count + 1) * sizeof(nint));
        owned.Add((nint)array);
        for (var index = 0; index < values.Count; index++)
        {
            var text = Marshal.StringToCoTaskMemUTF8(values[index]);
            owned.Add(text);
            array[index] = (byte*)text;
        }

        array[values.Count] = null;
        return array;
    }
}
