import { existsSync } from 'node:fs';
import { dirname, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import type { NextConfig } from 'next';

const projectDir = dirname(fileURLToPath(import.meta.url));
const monorepoRoot = resolve(projectDir, '../..');
const hasLocalSdk = existsSync(resolve(monorepoRoot, 'sdk/ts/package.json'));

const nextConfig: NextConfig = {
  poweredByHeader: false,
  ...(hasLocalSdk ? { turbopack: { root: monorepoRoot } } : {}),
};

export default nextConfig;
