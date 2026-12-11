mod app;
mod mock;
mod model;

use model::LiveTest;
use tear_host::serve_tests;

fn main() {
    let tests: Vec<Box<dyn tear_host::ErasedTest>> = vec![Box::new(LiveTest)];
    if let Err(err) = serve_tests(tests) {
        eprintln!("terrascale-rust-live host error: {err}");
        std::process::exit(1);
    }
}
