use std::io::Write;
fn main() {
    let mut args = std::env::args().skip(1).collect::<Vec<_>>();
    let root = std::env::current_exe().unwrap().parent().unwrap().to_owned();
    writeln!(std::fs::OpenOptions::new().create(true).append(true).open(root.join("docker-calls.log")).unwrap(), "{}", args.join(" ")).unwrap();
    if args.first().is_some_and(|arg| arg == "--context") { args.drain(..2); }
    if args.first().is_some_and(|arg| arg == "--config") { args.drain(..2); }
    if args == ["context", "show"] { println!("test-context"); }
    else if args.starts_with(&["context".into(), "inspect".into()]) {
        let endpoint = std::fs::read_to_string(root.join("endpoint.txt")).unwrap_or_else(|_| "npipe:////./pipe/test".into());
        if args.iter().any(|arg| arg == "{{json .}}") {
            println!("{{\"Name\":\"test-context\",\"Endpoints\":{{\"docker\":{{\"Host\":\"{}\",\"SkipTLSVerify\":false}}}},\"TLSMaterial\":{{}}}}", endpoint.trim());
        } else { println!("{}", endpoint); }
    } else if args.starts_with(&["image".into(), "inspect".into()]) {
        if args.last().is_some_and(|arg| arg == "sha256:original") { println!("sha256:original"); }
        else { println!("{}", std::fs::read_to_string(root.join("image-id.txt")).unwrap_or_else(|_| "sha256:original".into())); }
    } else if args.first().is_some_and(|arg| arg == "ps") {
        let id = "a".repeat(64);
        let filter = args.windows(2).find(|pair| pair[0] == "--filter").map(|pair| pair[1].as_str()).unwrap_or("");
        for entry in std::fs::read_dir(&root).unwrap().filter_map(Result::ok) {
            let path = entry.path();
            if path.extension().is_some_and(|extension| extension == "ownership") {
                let name = path.file_stem().unwrap().to_string_lossy();
                if filter == format!("id={id}") || filter == format!("name=^/{name}$") { println!("{id}"); }
            }
        }
    } else if args.first().is_some_and(|arg| arg == "rm") {
        for entry in std::fs::read_dir(&root).unwrap().filter_map(Result::ok) {
            if entry.path().extension().is_some_and(|extension| extension == "ownership") {
                std::fs::remove_file(entry.path()).unwrap();
            }
        }
    } else if args.first().is_some_and(|arg| arg == "inspect") && args.last().is_some_and(|arg| arg == &"a".repeat(64)) {
        for entry in std::fs::read_dir(&root).unwrap().filter_map(Result::ok) {
            if entry.path().extension().is_some_and(|extension| extension == "ownership") {
                println!("{}|{}", "a".repeat(64), std::fs::read_to_string(entry.path()).unwrap());
            }
        }
    } else if args.first().is_some_and(|arg| arg == "inspect") {
        let path = root.join(args.last().unwrap()).with_extension("ownership");
        if args.iter().any(|arg| arg == "--format") {
            match std::fs::read_to_string(path) {
                Ok(labels) => println!("{}", labels),
                Err(_) => std::process::exit(1),
            }
        } else if !path.exists() { std::process::exit(1); }
    } else if args.first().is_some_and(|arg| arg == "stop" || arg == "kill") {
        let _ = std::fs::remove_file(root.join(args.last().unwrap()).with_extension("ownership"));
    } else if args.first().is_some_and(|arg| arg == "run") && args.iter().any(|arg| arg == "version") {
        if root.join("hang-version").exists() {
            let label = |key: &str| args.windows(2).find(|pair| pair[0] == "--label" && pair[1].starts_with(key)).unwrap()[1].strip_prefix(key).unwrap().to_owned();
            let name = &args.windows(2).find(|pair| pair[0] == "--name").unwrap()[1];
            std::fs::write(root.join(name).with_extension("ownership"), format!("{}|{}", label("v8-ci.run="), label("v8-ci.step="))).unwrap();
            std::fs::write(root.join("version-ready"), "ready").unwrap();
            std::thread::sleep(std::time::Duration::from_secs(60));
        }
        println!("{{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{{\"name\":\"v8-runner\",\"version\":\"0.11.2\"}},\"warnings\":[],\"steps\":[],\"error\":null}}");
    } else if args.first().is_some_and(|arg| arg == "run") {
        let image = args.iter().position(|arg| arg == "sha256:original").unwrap();
        let command = &args[image + 1..];
        if command.first().is_some_and(|arg| arg == "rac") {
            if command.get(1..3) == Some(&["cluster".into(), "list".into()]) {
                println!("cluster : 11111111-1111-1111-1111-111111111111\nhost : cluster.example\nport : 1541");
            }
            if command.get(1..4) == Some(&["infobase".into(), "summary".into(), "list".into()]) {
                println!("infobase : aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\nname : ci_prepare\n\ninfobase : bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb\nname : ci_yaxunit\n\ninfobase : cccccccc-cccc-cccc-cccc-cccccccccccc\nname : ci_va");
            }
        } else if command.first().is_some_and(|arg| arg == "1cv8") {
            if let Some(position) = command.iter().position(|arg| arg == "/DumpIB") {
                let volume = args.windows(2).find(|pair| pair[0] == "--volume" && pair[1].contains(":/v8-ci-run:")).unwrap();
                let marker = volume[1].find(":/v8-ci-run:").unwrap();
                let target = std::path::PathBuf::from(&volume[1][..marker]).join(command[position + 1].strip_prefix("/v8-ci-run/").unwrap());
                std::fs::create_dir_all(target.parent().unwrap()).unwrap();
                std::fs::write(target, b"server-snapshot").unwrap();
            }
        } else if command.first().is_some_and(|arg| arg == "cp") {
            let volume = args.windows(2).find(|pair| pair[0] == "--volume" && pair[1].contains(":/v8-ci-run:")).unwrap();
            let marker = volume[1].find(":/v8-ci-run:").unwrap();
            let relative = command[2].strip_prefix("/v8-ci-run/").unwrap();
            let target = std::path::PathBuf::from(&volume[1][..marker]).join(relative);
            std::fs::create_dir_all(target.parent().unwrap()).unwrap();
            std::fs::write(target, b"staged-seed").unwrap();
        } else if command.iter().any(|arg| arg == "push") {
            println!("{{\"ok\":true,\"command\":\"push\",\"duration_ms\":1,\"data\":{{\"ok\":true,\"provider_dispatched\":true,\"provider\":null,\"steps\":[{{\"source_set\":\"main\",\"mode\":\"full\",\"ok\":true,\"message\":null,\"duration_ms\":1}}],\"duration_ms\":1}},\"warnings\":[],\"steps\":[]}}");
        } else if command.iter().any(|arg| arg == "test") {
            if let Some(position) = command.iter().position(|arg| arg == "--junit-output") {
                let volume = args.windows(2).find(|pair| pair[0] == "--volume" && pair[1].contains(":/v8-ci-run:")).unwrap();
                let marker = volume[1].find(":/v8-ci-run:").unwrap();
                let target = std::path::PathBuf::from(&volume[1][..marker]).join(command[position + 1].strip_prefix("/v8-ci-run/").unwrap());
                std::fs::create_dir_all(target.parent().unwrap()).unwrap();
                std::fs::write(target, b"<testsuites/>").unwrap();
            }
            println!("{{\"ok\":true,\"command\":\"test\",\"duration_ms\":1,\"data\":{{\"ok\":true,\"target\":\"all\",\"mode\":\"compact\",\"error_kind\":null,\"diagnostics\":[],\"retained_paths\":null,\"report\":null,\"execution\":{{\"status\":\"succeeded\",\"errors\":[],\"diagnostics\":[],\"payload\":null}}}},\"warnings\":[],\"steps\":[]}}");
        }
    }
}
