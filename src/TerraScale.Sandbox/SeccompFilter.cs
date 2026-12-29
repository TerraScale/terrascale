using System.Runtime.InteropServices;

namespace TerraScale.Sandbox;

public static class SeccompFilter
{
    private const ushort LoadWordAbsolute = 0x20;
    private const ushort JumpEqual = 0x15;
    private const ushort JumpGreaterEqual = 0x35;
    private const ushort JumpSet = 0x45;
    private const ushort Return = 0x06;
    private const uint KillProcess = 0x80000000;
    private const uint Allow = 0x7fff0000;
    private const uint DenyPermission = 0x00050000 | 1;
    private const uint DenyNoSystemCall = 0x00050000 | 38;
    private const uint CloneThread = 0x00010000;
    private const uint CloneNamespaces = 0x7E020080;
    private const uint ArchX64 = 0xC000003E;
    private const uint ArchArm64 = 0xC00000B7;
    private const int SetModeFilter = 1;
    private const int FlagThreadSync = 1;
    private const uint SetName = 15;
    private const uint OpenForWriting = 0x243;
    private const uint SetPipeSize = 1031;

    [StructLayout(LayoutKind.Sequential)]
    private struct Instruction
    {
        public ushort Code;
        public byte JumpTrue;
        public byte JumpFalse;
        public uint Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Program
    {
        public ushort Length;
        public nint Filter;
    }

    private sealed record Table(uint Arch, long Seccomp, int CloneCall, int Kill, int ThreadGroupKill, int QueueSignal, int ThreadGroupQueueSignal, int OpenAt, int Fcntl, int[] Killed, int[] ProcessCreation, int[] Denied, int[] NoSystemCall, bool X32Check);

    private static readonly int[] SteadyX64 =
    [
        0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 17, 19, 20, 21, 24, 25, 28, 32, 35, 39, 60, 62, 72, 73, 77, 89, 96, 97, 98, 99,
        102, 104, 107, 108, 110, 131, 143, 144, 145, 146, 147, 186, 201, 202, 203, 204, 217, 219, 228, 229, 230, 231, 232, 233, 234, 257,
        262, 267, 269, 271, 273, 281, 290, 292, 293, 318, 324, 332, 334, 439, 441,
    ];

    private static readonly int[] SteadyArm64 =
    [
        19, 21, 22, 23, 24, 25, 32, 46, 48, 56, 57, 59, 61, 62, 63, 64, 65, 66, 67, 73, 78, 79, 80, 93, 94, 98, 99, 101, 113, 114, 115, 119,
        120, 121, 122, 123, 124, 125, 126, 128, 129, 131, 132, 134, 135, 139, 163, 165, 169, 172, 173, 174, 175, 176, 177, 178, 179, 214,
        215, 216, 222, 226, 233, 278, 283, 291, 293, 439, 441,
    ];

    private static readonly Table X64 = new(ArchX64, 317, 56, 62, 234, 129, 297, 257, 72,
        [59, 322],
        [57, 58],
        [41, 42, 43, 44, 45, 46, 47, 49, 50, 53, 288, 299, 307, 200, 101, 310, 311, 312, 434, 438, 424, 165, 166, 155, 161, 272, 308,
            428, 429, 430, 431, 432, 433, 442, 321, 298, 323, 250, 248, 249, 246, 320, 175, 313, 176, 169, 167, 168, 103, 163, 179, 135,
            425, 426, 427, 303, 304, 172, 173, 440, 76, 105, 106, 113, 114, 116, 117, 119, 122, 123, 126],
        [435], true);

    private static readonly Table Arm64 = new(ArchArm64, 277, 220, 129, 131, 138, 240, 56, 25,
        [221, 281],
        [],
        [198, 203, 202, 207, 206, 211, 212, 200, 201, 199, 242, 243, 269, 130, 117, 270, 271, 272, 434, 438, 424, 40, 39, 41, 51, 97, 268,
            428, 429, 430, 431, 432, 433, 442, 280, 241, 282, 219, 217, 218, 104, 294, 105, 273, 106, 142, 224, 225, 116, 89, 60, 92,
            425, 426, 427, 264, 265, 440, 45, 143, 144, 145, 146, 147, 149, 151, 152, 159, 91],
        [435], false);

    public static string? Install() =>
        Current() is { } table ? Load(table, Build(table, (uint)Native.GetPid())) : Unsupported();

    public static string? InstallSteady() =>
        Current() is { } table ? Load(table, BuildSteady(table, table == X64 ? SteadyX64 : SteadyArm64, table == X64 ? 157 : 167)) : Unsupported();

    private static Table? Current() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => X64,
        Architecture.Arm64 => Arm64,
        _ => null,
    };

    private static string Unsupported() => $"seccomp: unsupported architecture {RuntimeInformation.ProcessArchitecture}";

    private static string? Load(Table table, Instruction[] code)
    {
        var handle = GCHandle.Alloc(code, GCHandleType.Pinned);
        try
        {
            var program = new Program { Length = (ushort)code.Length, Filter = handle.AddrOfPinnedObject() };
            var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<Program>());
            try
            {
                Marshal.StructureToPtr(program, pointer, false);
                var result = Native.Syscall(table.Seccomp, SetModeFilter, FlagThreadSync, pointer, 0);
                return result == 0 ? null : $"seccomp: install failed ({result}, errno {Marshal.GetLastPInvokeError()})";
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
        }
        finally
        {
            handle.Free();
        }
    }

    private static Instruction[] Build(Table table, uint pid)
    {
        var code = new List<Instruction>
        {
            Load(4),
            Jump(JumpEqual, table.Arch, 1, 0),
            Ret(KillProcess),
            Load(0),
        };
        if (table.X32Check)
        {
            code.Add(Jump(JumpGreaterEqual, 0x40000000, 0, 1));
            code.Add(Ret(KillProcess));
        }

        code.Add(Jump(JumpEqual, (uint)table.CloneCall, 0, 5));
        code.Add(Load(16));
        code.Add(Jump(JumpSet, CloneNamespaces, 2, 0));
        code.Add(Jump(JumpSet, CloneThread, 0, 1));
        code.Add(Ret(Allow));
        code.Add(Ret(DenyPermission));
        foreach (var call in new[] { table.Kill, table.ThreadGroupKill, table.QueueSignal, table.ThreadGroupQueueSignal })
        {
            code.Add(Jump(JumpEqual, (uint)call, 0, 4));
            code.Add(Load(16));
            code.Add(Jump(JumpEqual, pid, 0, 1));
            code.Add(Ret(Allow));
            code.Add(Ret(DenyPermission));
        }

        Add(code, table.Killed, KillProcess);
        Add(code, table.ProcessCreation, DenyPermission);

        Add(code, table.Denied, DenyPermission);
        Add(code, table.NoSystemCall, DenyNoSystemCall);
        code.Add(Ret(Allow));
        return [.. code];
    }

    private static Instruction[] BuildSteady(Table table, int[] allowed, int prctl)
    {
        var code = new List<Instruction>
        {
            Load(4),
            Jump(JumpEqual, table.Arch, 1, 0),
            Ret(KillProcess),
            Load(0),
        };
        if (table.X32Check)
        {
            code.Add(Jump(JumpGreaterEqual, 0x40000000, 0, 1));
            code.Add(Ret(KillProcess));
        }

        code.Add(Jump(JumpEqual, (uint)table.CloneCall, 0, 5));
        code.Add(Load(16));
        code.Add(Jump(JumpSet, CloneNamespaces, 2, 0));
        code.Add(Jump(JumpSet, CloneThread, 0, 1));
        code.Add(Ret(Allow));
        code.Add(Ret(DenyPermission));
        code.Add(Jump(JumpEqual, (uint)prctl, 0, 4));
        code.Add(Load(16));
        code.Add(Jump(JumpEqual, SetName, 0, 1));
        code.Add(Ret(Allow));
        code.Add(Ret(DenyPermission));
        code.Add(Jump(JumpEqual, (uint)table.OpenAt, 0, 4));
        code.Add(Load(32));
        code.Add(Jump(JumpSet, OpenForWriting, 0, 1));
        code.Add(Ret(DenyPermission));
        code.Add(Ret(Allow));
        code.Add(Jump(JumpEqual, (uint)table.Fcntl, 0, 4));
        code.Add(Load(24));
        code.Add(Jump(JumpEqual, SetPipeSize, 0, 1));
        code.Add(Ret(DenyPermission));
        code.Add(Ret(Allow));
        Add(code, table.NoSystemCall, DenyNoSystemCall);
        Add(code, allowed, Allow);
        code.Add(Ret(DenyPermission));
        return [.. code];
    }

    private static void Add(List<Instruction> code, int[] calls, uint action)
    {
        foreach (var call in calls)
        {
            code.Add(Jump(JumpEqual, (uint)call, 0, 1));
            code.Add(Ret(action));
        }
    }

    private static Instruction Load(uint offset) => new() { Code = LoadWordAbsolute, Value = offset };

    private static Instruction Jump(ushort code, uint value, byte jumpTrue, byte jumpFalse) =>
        new() { Code = code, Value = value, JumpTrue = jumpTrue, JumpFalse = jumpFalse };

    private static Instruction Ret(uint action) => new() { Code = Return, Value = action };
}
