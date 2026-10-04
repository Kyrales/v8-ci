fn main() {
    let args = std::env::args().skip(1).collect::<Vec<_>>();
    if args.iter().any(|arg| arg == "version") {
        let executable = std::env::current_exe().unwrap();
        std::fs::write(executable.with_extension("ready"), b"ready").unwrap();
        for _ in 0..300 {
            if executable.with_extension("release").exists() { break; }
            std::thread::sleep(std::time::Duration::from_millis(100));
        }
        println!("{{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{{\"name\":\"v8-runner\",\"version\":\"0.11.2\"}},\"warnings\":[],\"steps\":[],\"error\":null}}");
        return;
    }
    std::process::exit(3);
}
