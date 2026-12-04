import { AssertionFailure } from "./assert.ts";
import type { ServerProcess } from "./server.ts";

export type Step = (name: string, body: () => Promise<void>) => Promise<void>;

export class StepFailed extends Error {
  override name = "StepFailed";
}

export type Failure = {
  readonly phase: string;
  readonly step: string;
  readonly message: string;
};

const elapsed = (start: bigint): string => `${(Number(process.hrtime.bigint() - start) / 1e6).toFixed(0)}ms`;

export class Runner {
  readonly #server: ServerProcess;
  readonly failures: Failure[] = [];
  passed = 0;

  constructor(server: ServerProcess) {
    this.#server = server;
  }

  async phase(name: string, body: (step: Step) => Promise<void>): Promise<void> {
    console.log(`\n▶ ${name}`);
    const started = process.hrtime.bigint();
    const step: Step = async (stepName, stepBody) => {
      const stepStarted = process.hrtime.bigint();
      try {
        await stepBody();
      } catch (error) {
        const message = error instanceof AssertionFailure || error instanceof Error ? error.message : String(error);
        console.log(`  ✗ ${stepName} (${elapsed(stepStarted)})\n    ${message}`);
        this.failures.push({ phase: name, step: stepName, message });
        throw new StepFailed(message);
      }
      this.passed += 1;
      console.log(`  ✓ ${stepName} (${elapsed(stepStarted)})`);
    };
    try {
      await body(step);
      console.log(`  ${name} passed (${elapsed(started)})`);
    } catch (error) {
      if (!(error instanceof StepFailed)) {
        const message = error instanceof Error ? (error.stack ?? error.message) : String(error);
        console.log(`  ✗ ${name} crashed\n    ${message}`);
        this.failures.push({ phase: name, step: "(phase setup)", message });
      }
      console.log(`  ${name} FAILED, remaining steps skipped\n  --- server log tail ---\n${this.#server.logs.dump()}\n  --- end server log ---`);
    }
  }
}
