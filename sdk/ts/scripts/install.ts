import { cp, mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

const sdk = resolve(import.meta.dir, '..');
const app = process.cwd();

async function run(cwd: string, ...args: string[]): Promise<void> {
  const child = Bun.spawn([process.execPath, ...args], { cwd, stdout: 'inherit', stderr: 'inherit' });
  if (await child.exited !== 0) {
    throw new Error(`bun ${args.join(' ')} failed in ${cwd}`);
  }
}

async function install(): Promise<void> {
  if (app === sdk || !(await Bun.file(join(app, 'package.json')).exists())) {
    throw new Error('Run this command from the application directory containing package.json.');
  }
  const work = await mkdtemp(join(tmpdir(), 'terrascale-sdk-'));
  try {
    await run(sdk, 'install', '--frozen-lockfile');
    await run(sdk, 'run', 'build');
    await cp(join(sdk, 'dist'), join(work, 'dist'), { recursive: true });
    const manifest = await Bun.file(join(sdk, 'package.json')).json();
    const hash = new Bun.CryptoHasher('sha256');
    hash.update(JSON.stringify(manifest));
    const files = Array.from(new Bun.Glob('dist/**/*').scanSync({ cwd: work, onlyFiles: true })).sort();
    for (const file of files) {
      hash.update(file);
      hash.update(await readFile(join(work, file)));
    }
    const revision = hash.digest('hex').slice(0, 16);
    manifest.version = `${manifest.version.split('-')[0]}-source.r${revision}`;
    delete manifest.scripts;
    delete manifest.devDependencies;
    await Bun.write(join(work, 'package.json'), JSON.stringify(manifest, null, 2) + '\n');
    await run(work, 'pm', 'pack', '--ignore-scripts', '--filename', 'sdk.tgz', '--silent');
    const packed = await readFile(join(work, 'sdk.tgz'));
    const digest = new Bun.CryptoHasher('sha256').update(packed).digest('hex').slice(0, 16);
    const archive = `vendor/terrascale-sdk-${digest}.tgz`;
    await mkdir('vendor', { recursive: true });
    try {
      await writeFile(archive, packed, { flag: 'wx' });
    } catch (error) {
      if (!(error instanceof Error) || !('code' in error) || error.code !== 'EEXIST' || !(await readFile(archive)).equals(packed)) {
        throw error;
      }
    }
    await run(app, 'add', `./${archive}`);
    console.log(`Keep ${archive} with your application manifest and lockfile.`);
  } finally {
    await rm(work, { recursive: true, force: true });
  }
}

await install().catch((error: unknown) => {
  console.error(error instanceof Error ? error.message : String(error));
  process.exitCode = 1;
});
