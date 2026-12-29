mod alloc_counter;
mod e2e;
mod e2e_live;
mod fake;
mod items;
mod micro;
mod queue_bench;
mod queue_bench_consume;
mod queue_bench_plain;
mod real;
mod report;

use terrascale_sdk::{ClientOptions, TerraScaleClient};

use crate::report::{emit, log, now_iso, runtime, BenchEnv, E2eSummary, RunnerReport};

async fn run(mode: &str, env: BenchEnv) -> i32 {
    let started_at = now_iso();
    let client = match TerraScaleClient::new(ClientOptions::new(&env.url).api_key(&env.api_key)) {
        Ok(client) => client,
        Err(error) => {
            log(&format!(
                "client construction failed: {} {}",
                error.code, error.message
            ));
            return 2;
        }
    };
    let db = client.db_for_project(&env.project_id, &env.database);
    let rt = runtime();
    if mode == "e2e" {
        log(&format!(
            "[{}] rust {} SDK consumer E2E -> {}",
            env.sdk, rt.version, env.url
        ));
        let suite = e2e::Suite {
            env: env.clone(),
            db,
            steps: Vec::new(),
        };
        let steps = suite.run().await;
        let passed = steps.iter().filter(|s| s.ok).count();
        let failed = steps.len() - passed;
        emit(&RunnerReport {
            sdk: env.sdk.clone(),
            suite: "e2e",
            runtime: rt,
            started_at,
            finished_at: now_iso(),
            benchmarks: Vec::new(),
            e2e: Some(E2eSummary {
                passed,
                failed,
                steps,
            }),
        });
        return i32::from(failed > 0);
    }
    log(&format!(
        "[{}] rust {} -> {} collection {}",
        env.sdk, rt.version, env.url, env.collection
    ));
    log(&format!("[{}] real-server benchmarks", env.sdk));
    let mut results = real::run_real(&env, db).await;
    log(&format!("[{}] micro benchmarks", env.sdk));
    results.extend(micro::run_micro(&env).await);
    let failed = results.iter().any(|r| r.status == "failed");
    emit(&RunnerReport {
        sdk: env.sdk.clone(),
        suite: "bench",
        runtime: rt,
        started_at,
        finished_at: now_iso(),
        benchmarks: results,
        e2e: None,
    });
    i32::from(failed)
}

fn main() {
    let mode = std::env::args()
        .nth(1)
        .unwrap_or_else(|| "bench".to_string());
    let runtime = match tokio::runtime::Builder::new_multi_thread()
        .enable_all()
        .build()
    {
        Ok(runtime) => runtime,
        Err(error) => {
            log(&format!("tokio runtime: {error}"));
            std::process::exit(2);
        }
    };
    if mode == "queue" {
        let code = runtime.block_on(queue_bench::run_queue_main());
        runtime.shutdown_timeout(std::time::Duration::from_secs(1));
        std::process::exit(code);
    }
    let env = match BenchEnv::read() {
        Ok(env) => env,
        Err(error) => {
            log(&error);
            std::process::exit(2);
        }
    };
    let code = runtime.block_on(run(&mode, env));
    runtime.shutdown_timeout(std::time::Duration::from_secs(1));
    std::process::exit(code);
}
