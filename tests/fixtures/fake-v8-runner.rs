use std::env;

fn main() {
    const SCENARIO: &str = "__SCENARIO__";
    const SENTINEL: &str = __SENTINEL__;
    let args = env::args().skip(1).collect::<Vec<_>>();
    let _ = std::fs::write(SENTINEL, args.join(" "));
    if args.iter().any(|arg| arg == "version") {
        if SCENARIO == "hang" {
            std::thread::sleep(std::time::Duration::from_secs(30));
        }
        println!(
            "{{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{{\"name\":\"v8-runner\",\"version\":\"0.5.5\"}},\"warnings\":[],\"steps\":[],\"error\":null}}"
        );
        return;
    }
    let step = args.last().map(String::as_str).unwrap_or_default();
    let code = match (SCENARIO, step) {
        ("partial", "v8.test.yaxunit") => 1,
        ("infra", _) => 3,
        _ => 0,
    };
    std::process::exit(code);
}
