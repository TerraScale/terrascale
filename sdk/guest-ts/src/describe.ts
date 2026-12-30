import { stringifyJson } from "./numbers.ts";
import { err, hostError, ok, type HostError, type Result } from "./result.ts";
import type { JsonObject } from "./types.ts";

export const MAX_DESCRIBE_MANIFEST_BYTES = 256 * 1024;
const EXPORT_NAME_RE = /^[a-z][a-z0-9_]{0,63}$/;
const textEncoder = new TextEncoder();

export interface LocalizedText {
  readonly "pt-BR": string;
  readonly en: string;
}

export interface ManifestMenuItem {
  readonly id: string;
  readonly path: string;
  readonly icon?: string;
  readonly order?: number;
  readonly label: LocalizedText;
  readonly permission?: string;
}

export interface ManifestPermission {
  readonly id: string;
  readonly label: LocalizedText;
}

export interface ManifestTool {
  readonly name: string;
  readonly export: string;
  readonly description: LocalizedText;
  readonly input: JsonObject;
  readonly permission?: string;
}

export interface ManifestDescription {
  readonly menu: readonly ManifestMenuItem[];
  readonly permissions: readonly ManifestPermission[];
  readonly tools: readonly ManifestTool[];
}

export function isExposableExport(name: string): boolean {
  if (!EXPORT_NAME_RE.test(name)) {
    return false;
  }
  if (name === "handle" || name === "render" || name === "describe_manifest") {
    return false;
  }
  if (name.startsWith("on_") || name.startsWith("payment_")) {
    return false;
  }
  return true;
}

function validLocalized(text: LocalizedText): boolean {
  return text["pt-BR"].trim().length > 0 && text.en.trim().length > 0;
}

export function validateManifestDescription(
  description: ManifestDescription,
): Result<ManifestDescription, HostError> {
  for (const item of description.menu) {
    if (item.id.trim().length === 0 || !item.path.startsWith("/") || !validLocalized(item.label)) {
      return err(hostError("invalid_request", `Invalid menu item '${item.id}'.`));
    }
  }
  for (const perm of description.permissions) {
    if (perm.id.trim().length === 0 || !validLocalized(perm.label)) {
      return err(hostError("invalid_request", `Invalid permission '${perm.id}'.`));
    }
  }
  for (const tool of description.tools) {
    if (tool.name.trim().length === 0 || !validLocalized(tool.description)) {
      return err(hostError("invalid_request", `Invalid tool '${tool.name}'.`));
    }
    if (!isExposableExport(tool.export)) {
      return err(
        hostError(
          "invalid_request",
          `Tool '${tool.name}' references non-exposable export '${tool.export}'.`,
        ),
      );
    }
  }
  const encoded = textEncoder.encode(stringifyJson(description));
  if (encoded.length > MAX_DESCRIBE_MANIFEST_BYTES) {
    return err(
      hostError(
        "limit_exceeded",
        `describe_manifest exceeds ${MAX_DESCRIBE_MANIFEST_BYTES} bytes.`,
      ),
    );
  }
  return ok(description);
}

export class DescribeBuilder {
  private readonly menuItems: ManifestMenuItem[] = [];
  private readonly permissionItems: ManifestPermission[] = [];
  private readonly toolItems: ManifestTool[] = [];

  menu(item: ManifestMenuItem): this {
    this.menuItems.push(item);
    return this;
  }

  permission(item: ManifestPermission): this {
    this.permissionItems.push(item);
    return this;
  }

  tool(item: ManifestTool): this {
    this.toolItems.push(item);
    return this;
  }

  build(): Result<ManifestDescription, HostError> {
    return validateManifestDescription({
      menu: [...this.menuItems],
      permissions: [...this.permissionItems],
      tools: [...this.toolItems],
    });
  }
}

export function describeBuilder(): DescribeBuilder {
  return new DescribeBuilder();
}

export function sharedAsset(
  sharedAssets: Readonly<Record<string, string>> | undefined,
  bundle: string,
  file: string,
): string | undefined {
  const base = sharedAssets?.[bundle];
  if (!base) {
    return undefined;
  }
  const cleanFile = file.replace(/^\/+/, "");
  if (cleanFile.length === 0 || cleanFile.includes("..")) {
    return undefined;
  }
  const cleanBase = base.endsWith("/") ? base.slice(0, -1) : base;
  return `${cleanBase}/${cleanFile}`;
}
