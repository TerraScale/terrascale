import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { ok } from "./assert.ts";

const source = `#define _GNU_SOURCE
#include <fcntl.h>
#include <stdlib.h>
#include <sys/mman.h>
#include <sys/syscall.h>
#include <time.h>
#include <unistd.h>
static volatile long long *ahead;
__attribute__((constructor)) static void start(void) {
  const char *name = getenv("E2E_CLOCK_FILE");
  int file = name ? open(name, O_RDONLY) : -1;
  if (file < 0) return;
  void *map = mmap(0, sizeof(long long), PROT_READ, MAP_SHARED, file, 0);
  if (map != MAP_FAILED) ahead = map;
  close(file);
}
int clock_gettime(clockid_t id, struct timespec *now) {
  int failed = (int)syscall(SYS_clock_gettime, id, now);
  if (!failed && ahead && (id == CLOCK_REALTIME || id == CLOCK_REALTIME_COARSE)) now->tv_sec += *ahead;
  return failed;
}
`;

export class ServerClock {
  readonly env: Readonly<Record<string, string>>;
  readonly #dir: string;
  readonly #file: string;

  private constructor(dir: string, file: string, library: string) {
    this.#dir = dir;
    this.#file = file;
    this.env = { LD_PRELOAD: library, E2E_CLOCK_FILE: file };
  }

  static create(): ServerClock {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), "terrascale-e2e-clock-"));
    const code = path.join(dir, "clock.c");
    const library = path.join(dir, "clock.so");
    const file = path.join(dir, "ahead");
    fs.writeFileSync(code, source);
    fs.writeFileSync(file, Buffer.alloc(8));
    const built = spawnSync("cc", ["-shared", "-fPIC", "-O2", "-o", library, code], { encoding: "utf8" });
    ok(built.status === 0, `cc builds the clock: ${built.stderr}`);
    return new ServerClock(dir, file, library);
  }

  advance(seconds: number): void {
    const handle = fs.openSync(this.#file, "r+");
    const now = Buffer.alloc(8);
    fs.readSync(handle, now, 0, 8, 0);
    now.writeBigInt64LE(now.readBigInt64LE() + BigInt(seconds));
    fs.writeSync(handle, now, 0, 8, 0);
    fs.closeSync(handle);
  }

  remove(): void {
    fs.rmSync(this.#dir, { recursive: true, force: true });
  }
}
