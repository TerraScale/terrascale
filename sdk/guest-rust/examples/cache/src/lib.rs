use std::cell::OnceCell;
use terrascale_app::{
    export_handle, export_on_start, export_on_stop, Request, Response, Result, StartEvent,
    StopEvent,
};

thread_local! {
    static PAGE: OnceCell<String> = const { OnceCell::new() };
}

fn start(_: StartEvent) -> Result<()> {
    println!(
        "Instance memory is a disposable per-server cache. Store durable data in the database."
    );
    Ok(())
}

fn page(_: Request) -> Result<Response> {
    PAGE.with(|cache| {
        let html = cache.get_or_init(|| {
            println!("Rendering page");
            (1..=12)
                .map(|n| format!("<p>{n} squared is {}</p>", n * n))
                .collect()
        });
        Ok(Response::html(200, html.clone()))
    })
}

fn stop(event: StopEvent) -> Result<()> {
    println!("Stopping instance: {}", event.reason.as_str());
    Ok(())
}

export_on_start!(start);
export_handle!(page);
export_on_stop!(stop);
