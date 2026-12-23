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

    private sealed record Table(uint Arch, long Seccomp, int CloneCall, int Kill, int ThreadGroupKill, int[] Killed, int[] ProcessCreation, int[] Denied, int[] NoSystemCall, bool X32Check);

    private static readonly Table X64 = new(ArchX64, 317, 56, 62, 234,
        [59, 322],
        [57, 58],
        [41, 42, 43, 44, 45, 46, 47, 49, 50, 53, 288, 299, 307, 200, 101, 310, 311, 312, 434, 438, 424, 165, 166, 155, 161, 272, 308,
            428, 429, 430, 431, 432, 433, 442, 321, 298, 323, 250, 248, 249, 246, 320, 175, 313, 176, 169, 167, 168, 103, 163, 179, 135,
            425, 426, 427, 303, 304, 172, 173, 440, 76, 105, 106, 113, 114, 116, 117, 119, 122, 123, 126],
        [435], true);

    private static readonly Table Arm64 = new(ArchArm64, 277, 220, 129, 131,
        [221, 281],
        [],
        [198, 203, 202, 207, 206, 211, 212, 200, 201, 199, 242, 243, 269, 130, 117, 270, 271, 272, 434, 438, 424, 40, 39, 41, 51, 97, 268,
            428, 429, 430, 431, 432, 433, 442, 280, 241, 282, 219, 217, 218, 104, 294, 105, 273, 106, 142, 224, 225, 116, 89, 60, 92,
            425, 426, 427, 264, 265, 440, 45, 143, 144, 145, 146, 147, 149, 151, 152, 159, 91],
        [435], false);

    public static string? Install(SandboxProfile profile)
    {
        var table = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 => X64,
            Architecture.Arm64 => Arm64,
            _ => null,
        };
        if (table is null)
        {
            return $"seccomp: unsupported architecture {RuntimeInformation.ProcessArchitecture}";
        }

        var code = Build(table, (uint)Native.GetPid(), profile);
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

    private static Instruction[] Build(Table table, uint pid, SandboxProfile profile)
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

        var compiler = profile == SandboxProfile.Compiler;
        code.Add(Jump(JumpEqual, (uint)table.CloneCall, 0, 5));
        code.Add(Load(16));
        code.Add(Jump(JumpSet, CloneNamespaces, 2, 0));
        code.Add(compiler ? Ret(Allow) : Jump(JumpSet, CloneThread, 0, 1));
        code.Add(Ret(Allow));
        code.Add(Ret(DenyPermission));
        if (!compiler)
        {
            foreach (var call in new[] { table.Kill, table.ThreadGroupKill })
            {
                code.Add(Jump(JumpEqual, (uint)call, 0, 4));
                code.Add(Load(16));
                code.Add(Jump(JumpEqual, pid, 0, 1));
                code.Add(Ret(Allow));
                code.Add(Ret(DenyPermission));
            }

            Add(code, table.Killed, KillProcess);
            Add(code, table.ProcessCreation, DenyPermission);
        }

        Add(code, table.Denied, DenyPermission);
        Add(code, table.NoSystemCall, DenyNoSystemCall);
        code.Add(Ret(Allow));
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
