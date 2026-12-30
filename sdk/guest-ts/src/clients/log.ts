import { callHost, compactObject } from "../host.ts";
import type { HostError, Result } from "../result.ts";
import type { JsonObject } from "../types.ts";

export type LogLevel = "debug" | "info" | "warn" | "error";

export interface LogWriteResult {
  readonly accepted: boolean;
  readonly truncated: boolean;
}

export interface LogClient {
  write(level: LogLevel, message: string, fields?: JsonObject): Result<LogWriteResult, HostError>;
  debug(message: string, fields?: JsonObject): Result<LogWriteResult, HostError>;
  info(message: string, fields?: JsonObject): Result<LogWriteResult, HostError>;
  warn(message: string, fields?: JsonObject): Result<LogWriteResult, HostError>;
  error(message: string, fields?: JsonObject): Result<LogWriteResult, HostError>;
}

export function createLogClient(): LogClient {
  const write = (level: LogLevel, message: string, fields?: JsonObject) =>
    callHost<LogWriteResult>("ts_log", compactObject({ op: "write", level, message, fields }));

  return {
    write,
    debug: (message, fields) => write("debug", message, fields),
    info: (message, fields) => write("info", message, fields),
    warn: (message, fields) => write("warn", message, fields),
    error: (message, fields) => write("error", message, fields),
  };
}
