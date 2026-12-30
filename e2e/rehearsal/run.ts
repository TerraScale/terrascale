import path from "node:path";
import { compareServers, summary } from "./compare.ts";
import { preflight, snapshotDir } from "./fleet.ts";
import { buildScene, readScene } from "./scene.ts";
import { help, runTest, testNames } from "./tests.ts";

const [what = "help", folder, names] = process.argv.slice(2);
if (what === "help") help();
else if (what === "build") {
  preflight();
  await buildScene();
} else if (what === "compare") {
  const root = path.resolve(folder ?? snapshotDir);
  const scene = readScene(root);
  const expected = (database: string, region: string): boolean => scene.databases[database]?.regions.includes(region) ?? true;
  console.log(summary(compareServers(root, names?.split(",") ?? ["gru-1", "gru-2", "fra-1", "sjc-1"], expected)));
} else {
  preflight();
  let good = true;
  for (const name of what === "all" ? testNames() : what.split(",")) good = (await runTest(name)) && good;
  process.exitCode = good ? 0 : 1;
}
