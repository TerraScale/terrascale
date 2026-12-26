import { equal, str } from "./assert.ts";

declare const Bun: { file(path: URL): { text(): Promise<string> } };

const path = new URL("../../src/TerraScale.Dashboard/Pages/Projects/ViewModels/ProjectsViewModel.cs", import.meta.url);
const source = await Bun.file(path).text();
const deletion = str(source.match(/\bDeleteAsync\(.*?^    \}/ms)?.[0], "ProjectsViewModel.DeleteAsync");
const lookup = str(deletion.match(/GetProjectAsync\([^)]*\)\s*switch\s*\{(.*?)\};/s)?.[1], "GetProjectAsync switch");

equal(
  lookup.split(/\r?\n/).map((line) => line.trim()).filter((line) => line.startsWith("ApiFailure ")),
  [
    "ApiFailure failure when failure is NotFound => AlreadyDeleted(activeProjectId, input.Target),",
    "ApiFailure failure => new ProjectFailed(null, DeleteRefusal(failure)),",
  ],
  "Deletion lookup handles NotFound before other refusals",
);
