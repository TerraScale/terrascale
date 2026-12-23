import { spawn } from 'node:child_process';
import { mkdir, readFile, readdir, rm, writeFile } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

type BunTranspiler = { transformSync(code: string): string };
type BunRuntime = { Transpiler: new (options: { loader: 'ts'; target: 'browser' }) => BunTranspiler };

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const src = path.join(root, 'src');
const dist = path.join(root, 'dist');
const tsc = path.join(root, 'node_modules', 'typescript', 'bin', 'tsc');
const directive = "'use client';";
const withTypes = !process.argv.includes('--without-types');

async function sources(dir: string, prefix = ''): Promise<string[]> {
  const found: string[] = [];
  for (const entry of await readdir(dir, { withFileTypes: true })) {
    const relative = prefix === '' ? entry.name : `${prefix}/${entry.name}`;
    if (entry.isDirectory()) {
      found.push(...(await sources(path.join(dir, entry.name), relative)));
    } else if (entry.name.endsWith('.ts') && !entry.name.endsWith('.d.ts')) {
      found.push(relative);
    }
  }
  return found;
}

function run(command: string, args: readonly string[]): Promise<void> {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, { cwd: root, stdio: 'inherit' });
    child.on('error', reject);
    child.on('exit', (code) => (code === 0 ? resolve() : reject(new Error(`${path.basename(args[0] ?? command)} exited with code ${code ?? 'null'}`))));
  });
}

function isClientModule(file: string): boolean {
  const name = path.basename(file);
  return name === 'react.ts' || name.startsWith('react-');
}

async function transpile(bun: BunRuntime, files: readonly string[]): Promise<void> {
  const transpiler = new bun.Transpiler({ loader: 'ts', target: 'browser' });
  await Promise.all(
    files.map(async (file) => {
      const code = transpiler.transformSync(await readFile(path.join(src, file), 'utf8'));
      const body = code.startsWith('"use client";') ? `${directive}${code.slice('"use client";'.length)}` : code;
      const target = path.join(dist, file.replace(/\.ts$/, '.js'));
      await mkdir(path.dirname(target), { recursive: true });
      await writeFile(target, body);
    }),
  );
}

async function verify(files: readonly string[]): Promise<void> {
  const problems: string[] = [];
  for (const file of files) {
    const output = file.replace(/\.ts$/, '.js');
    const code = await readFile(path.join(dist, output), 'utf8');
    const client = code.startsWith(directive);
    if (isClientModule(file) !== client) {
      problems.push(`${output} ${client ? 'must not start' : 'must start'} with ${directive}`);
    }
    if (!isClientModule(file) && code.includes('use client')) {
      problems.push(`${output} must not contain a use client directive`);
    }
    if (withTypes && !(await readFile(path.join(dist, output.replace(/\.js$/, '.d.ts')), 'utf8').catch(() => null))) {
      problems.push(`${output.replace(/\.js$/, '.d.ts')} is missing`);
    }
  }
  if (problems.length > 0) {
    throw new Error(problems.join('\n'));
  }
}

async function main(): Promise<void> {
  const started = performance.now();
  const bun = (globalThis as { Bun?: BunRuntime }).Bun;
  await rm(dist, { recursive: true, force: true });
  const files = await sources(src);
  if (bun === undefined) {
    await run(process.execPath, [tsc, '-p', 'tsconfig.json']);
  } else {
    await Promise.all([withTypes ? run(process.execPath, [tsc, '-p', 'tsconfig.json', '--emitDeclarationOnly']) : undefined, transpile(bun, files)]);
  }
  await verify(files);
  const mode = bun === undefined ? 'tsc' : `bun transpile${withTypes ? ' + tsc declarations' : ''}`;
  console.log(`built ${files.length} modules into dist/ with ${mode} in ${Math.round(performance.now() - started)}ms`);
}

await main().catch((error: unknown) => {
  console.error(error instanceof Error ? error.message : String(error));
  process.exitCode = 1;
});
