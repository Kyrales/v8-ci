use std::env;
use std::io::Write;

fn main() {
    const SCENARIO: &str = "__SCENARIO__";
    const SENTINEL: &str = __SENTINEL__;
    let args = env::args().skip(1).collect::<Vec<_>>();
    let mut trace = std::fs::OpenOptions::new()
        .create(true)
        .append(true)
        .open(SENTINEL)
        .expect("open trace");
    writeln!(trace, "{}", args.join(" ")).expect("write trace");
    if let Some(position) = args.iter().position(|arg| arg == "--config") {
        let effective = std::fs::read_to_string(
            std::path::Path::new(&args[position + 1]).with_file_name("v8project.local.yaml")
        ).unwrap_or_default();
        writeln!(
            trace,
            "effective-user-admin={};effective-password={}",
            effective.contains("user: Admin"),
            effective.contains("password:")
        )
        .expect("write effective trace");
    }
    if args.iter().any(|arg| arg == "version") {
        if SCENARIO == "hang" {
            std::thread::sleep(std::time::Duration::from_secs(30));
        }
        let version = if SCENARIO == "unsupported-version" { "0.5.5" } else if SCENARIO == "modern-infra-detailed" { "0.19.14" } else { "0.11.2" };
        println!("{{\"ok\":true,\"command\":\"version\",\"duration_ms\":1,\"data\":{{\"name\":\"v8-runner\",\"version\":{version:?}}},\"warnings\":[],\"steps\":[],\"error\":null}}");
        return;
    }
    if SCENARIO == "infra" {
        std::process::exit(3);
    }
    if args.iter().any(|arg| arg == "--contract-markers") {
        println!("V8TR_MAINTENANCE_CODE restore-pending retain-junit");
        return;
    }
    if args == ["exec-probe"] {
        return;
    }
    if args.iter().any(|arg| arg == "CREATEINFOBASE") {
        if SCENARIO == "missing-init-payload" {
            return;
        }
        let directory = args
            .iter()
            .find_map(|arg| arg.strip_prefix("File="))
            .expect("CREATEINFOBASE file connection");
        std::fs::create_dir_all(directory).expect("create infobase directory");
        std::fs::write(std::path::Path::new(directory).join("1Cv8.1CD"), b"initialized")
            .expect("initialize infobase");
        return;
    }
    if args.get(0..3) == Some(&["infobase".into(), "config".into(), "save".into()]) {
        let output = args.last().expect("ibcmd output");
        if let Some(parent) = std::path::Path::new(output).parent() {
            std::fs::create_dir_all(parent).expect("ibcmd output parent");
        }
        std::fs::write(output, b"configuration").expect("ibcmd output");
        return;
    }
    if args.iter().any(|arg| arg == "push") {
        if matches!(SCENARIO, "infra-detailed" | "modern-infra-detailed") {
            println!("{}", r#"{"ok":false,"command":"push","duration_ms":0,"data":{"message":"config validation failed: tools.va.epf_path is required"},"warnings":[],"steps":[],"error":{"code":"invalid_argument","kind":"validation","message":"config validation failed: tools.va.epf_path is required"}}"#);
            std::process::exit(2);
        }
        if SCENARIO == "summary-failure" {
            if let Some(position) = args.iter().position(|arg| arg == "--config") {
                let effective = std::path::Path::new(&args[position + 1]);
                let run_root = effective
                    .parent()
                    .and_then(std::path::Path::parent)
                    .and_then(std::path::Path::parent)
                    .and_then(std::path::Path::parent)
                    .and_then(std::path::Path::parent)
                    .expect("run root");
                std::fs::create_dir_all(run_root).expect("run root");
                std::fs::write(run_root.join("results"), b"not a directory")
                    .expect("summary failure sentinel");
            }
        }
        println!("{{\"ok\":true,\"command\":\"push\",\"duration_ms\":1,\"data\":{{\"ok\":true,\"provider_dispatched\":true,\"provider\":null,\"steps\":[{{\"source_set\":\"main\",\"mode\":\"full\",\"ok\":true,\"message\":null,\"duration_ms\":1}}],\"duration_ms\":1}},\"warnings\":[],\"steps\":[]}}");
        return;
    }
    if args.iter().any(|arg| arg == "syntax") {
        if SCENARIO == "syntax-hang" {
            std::fs::write(format!("{SENTINEL}.syntax-started"), b"started").unwrap();
            std::thread::sleep(std::time::Duration::from_secs(60));
        }
        let first_attempt = format!("{SENTINEL}.syntax-first");
        if SCENARIO == "syntax-retry" && !std::path::Path::new(&first_attempt).exists() {
            std::fs::write(first_attempt, b"failed").unwrap();
            println!("{}", r#"{"ok":false,"command":"check","duration_ms":20,"data":{"provider":{"selected":"designer","origin":{"kind":"default"}},"provider_dispatched":true,"status":"tool_failed","exit_code":1,"check_name":"designer-config","issues":[{"kind":"object","object":"Designer","message":"Designer exited with code 1; no parseable issues found in /Out log","severity":"ERROR"}],"summary":{"errors":1,"warnings":0,"info":0},"duration_ms":20,"platform_log_path":"work/check.log"},"warnings":[],"steps":[],"error":{"code":"runtime_failure","kind":"runtime","message":"syntax check failed"}}"#);
            std::process::exit(3);
        }
        let log = std::env::current_dir().unwrap().parent().unwrap().join("work/check.log");
        std::fs::create_dir_all(log.parent().unwrap()).expect("syntax log directory");
        std::fs::write(log, "Синтаксических ошибок не обнаружено!\n").expect("syntax log");
        println!("{}", r#"{"ok":true,"command":"check","duration_ms":20,"data":{"provider":{"selected":"designer","origin":{"kind":"default"}},"provider_dispatched":true,"status":"clean","exit_code":0,"check_name":"designer-config","issues":[],"summary":{"errors":0,"warnings":0,"info":0},"duration_ms":20,"platform_log_path":"work/check.log"},"warnings":[],"steps":[]}"#);
        return;
    }
    if args.iter().any(|arg| arg == "test") {
        if let Some(position) = args.iter().position(|arg| arg == "--junit-output") {
            std::fs::write(&args[position + 1], "<testsuites/>").expect("write junit");
        }
        let yaxunit = args.iter().any(|arg| arg == "yaxunit");
        if args.iter().any(|arg| arg == "va") {
            let effective = args
                .iter()
                .position(|arg| arg == "--config")
                .map(|position| std::path::Path::new(&args[position + 1]))
                .expect("VA effective config");
            let allure = effective
                .parent()
                .expect("effective config parent")
                .join("build/out/allure/bdd");
            std::fs::create_dir_all(&allure).expect("create VA Allure output");
            std::fs::write(allure.join("va-result.json"), b"{}").expect("write VA Allure result");
            if SCENARIO == "allure-recovery-batches" {
                for index in 0..50 {
                    std::fs::write(allure.join(format!("extra-{index:03}-result.json")), b"{}")
                        .expect("write extra Allure result");
                }
            }
        }
        if SCENARIO == "partial" && yaxunit {
            println!("{{\"ok\":false,\"command\":\"test\",\"duration_ms\":1,\"data\":{{\"ok\":false,\"target\":\"all\",\"mode\":\"compact\",\"error_kind\":\"test_failures\",\"diagnostics\":[\"tests failed\"],\"retained_paths\":null,\"report\":null,\"execution\":{{\"status\":\"failed\",\"errors\":[{{\"code\":\"test_failures\",\"message\":\"tests failed\",\"details\":[],\"artifact\":null,\"retryable\":false}}],\"diagnostics\":[],\"payload\":null}}}},\"warnings\":[],\"steps\":[],\"error\":{{\"code\":\"test_failures\",\"kind\":\"test\",\"message\":\"tests failed\"}}}}");
            std::process::exit(1);
        }
        let summary = if yaxunit {
            "{\"total\":148,\"passed\":144,\"failed\":0,\"skipped\":4,\"errors\":0}"
        } else {
            "{\"total\":111,\"passed\":111,\"failed\":0,\"skipped\":0,\"errors\":0}"
        };
        println!("{{\"ok\":true,\"command\":\"test\",\"duration_ms\":1,\"data\":{{\"ok\":true,\"target\":\"all\",\"mode\":\"compact\",\"error_kind\":null,\"diagnostics\":[],\"retained_paths\":null,\"report\":{{\"summary\":{summary}}},\"execution\":{{\"status\":\"succeeded\",\"errors\":[],\"diagnostics\":[],\"payload\":null}}}},\"warnings\":[],\"steps\":[]}}");
        return;
    }
    if args.iter().any(|arg| arg == "make") {
        let output = args
            .iter()
            .position(|arg| arg == "--output")
            .map(|position| &args[position + 1])
            .expect("make output");
        if let Some(parent) = std::path::Path::new(output).parent() {
            std::fs::create_dir_all(parent).expect("make parent");
        }
        std::fs::write(output, b"configuration").expect("make artifact");
        println!("{{\"ok\":true,\"command\":\"make\",\"duration_ms\":1,\"data\":{{\"ok\":true,\"provider_dispatched\":true,\"provider\":null,\"mode\":\"configuration_cf\",\"source_set\":\"main\",\"output_path\":\"release.cf\",\"duration_ms\":1,\"execution\":{{\"status\":\"succeeded\",\"errors\":[],\"diagnostics\":[],\"payload\":null}}}},\"warnings\":[],\"steps\":[]}}");
        return;
    }
    if args.windows(2).any(|pair| pair == ["launch", "thin"]) {
        return;
    }
    std::process::exit(3);
}
