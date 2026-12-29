import { readFileSync } from "node:fs";

type Numbers = readonly [x64: number, arm64: number | undefined];

const calls: Readonly<Record<string, Numbers>> = {
  access: [21, undefined], brk: [12, 214], clock_getres: [229, 114], clock_gettime: [228, 113], clock_nanosleep: [230, 115], close: [3, 57],
  dup: [32, 23], dup3: [292, 24], epoll_ctl: [233, 21], epoll_pwait: [281, 22], epoll_pwait2: [441, 441], epoll_wait: [232, undefined],
  eventfd2: [290, 19], exit: [60, 93], exit_group: [231, 94], faccessat: [269, 48], faccessat2: [439, 439], fcntl: [72, 25], flock: [73, 32],
  fstat: [5, 80], ftruncate: [77, 46], futex: [202, 98], getdents64: [217, 61], getegid: [108, 177], geteuid: [107, 175], getgid: [104, 176],
  getpid: [39, 172], getppid: [110, 173], getrandom: [318, 278], getrlimit: [97, 163], getrusage: [98, 165], gettid: [186, 178],
  gettimeofday: [96, 169], getuid: [102, 174], kill: [62, 129], lseek: [8, 62], lstat: [6, undefined], madvise: [28, 233], membarrier: [324, 283],
  mmap: [9, 222], mprotect: [10, 226], mremap: [25, 216], munmap: [11, 215], nanosleep: [35, 101], newfstatat: [262, 79], openat: [257, 56],
  pipe2: [293, 59], poll: [7, undefined], ppoll: [271, 73], pread64: [17, 67], read: [0, 63], readlink: [89, undefined], readlinkat: [267, 78],
  readv: [19, 65], restart_syscall: [219, 128], rseq: [334, 293], rt_sigaction: [13, 134], rt_sigprocmask: [14, 135], rt_sigreturn: [15, 139],
  sched_get_priority_max: [146, 125], sched_get_priority_min: [147, 126], sched_getaffinity: [204, 123], sched_getparam: [143, 121],
  sched_getscheduler: [145, 120], sched_setaffinity: [203, 122], sched_setscheduler: [144, 119], sched_yield: [24, 124], set_robust_list: [273, 99],
  sigaltstack: [131, 132], stat: [4, undefined], statx: [332, 291], sysinfo: [99, 179], tgkill: [234, 131], time: [201, undefined], write: [1, 64],
  writev: [20, 66],
};

const absentOnArm64 = ["access", "epoll_wait", "lstat", "poll", "readlink", "stat", "time"];

const file = "src/TerraScale.Sandbox/SeccompFilter.cs";
const source = readFileSync(new URL(`../${file}`, import.meta.url), "utf8");
const problems: string[] = [];

function allowed(list: string, processor: 0 | 1): Set<string> {
  const body = new RegExp(`int\\[\\] ${list} =\\s*\\[([^\\]]*)\\];`).exec(source)?.[1];
  const numbers = (body?.match(/\d+/g) ?? []).map(Number);
  if (numbers.length === 0) problems.push(`${list} was not found or is empty`);
  const names = new Map(Object.entries(calls).map(([name, both]) => [both[processor], name]));
  return new Set(numbers.map((number) => {
    const name = names.get(number);
    if (name === undefined) problems.push(`${list} allows ${number}, which has no name in scripts/system-calls.ts`);
    return name ?? String(number);
  }));
}

const x64 = allowed("SteadyX64", 0);
const arm64 = allowed("SteadyArm64", 1);
for (const name of x64) if (!arm64.has(name) && !absentOnArm64.includes(name)) problems.push(`${name} is allowed on x64 but not on arm64`);
for (const name of arm64) if (!x64.has(name)) problems.push(`${name} is allowed on arm64 but not on x64`);
for (const name of absentOnArm64) if (calls[name]?.[1] !== undefined) problems.push(`${name} exists on arm64 and cannot be an exception`);

if (problems.length > 0) {
  console.error(problems.join("\n"));
  console.error(`system-calls: both processors must allow a function runner the same system calls in ${file}`);
  process.exit(1);
}

console.log(`ok (${arm64.size} calls on both, ${absentOnArm64.length} that arm64 does not have)`);
