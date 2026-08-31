fn main() {
    if std::env::var_os("CARGO_CFG_WINDOWS").is_none() {
        return;
    }

    println!("cargo:rerun-if-changed=assets/v8_ci.ico");

    let mut resource = winres::WindowsResource::new();
    resource.set_icon("assets/v8_ci.ico");
    resource
        .compile()
        .expect("failed to embed assets/v8_ci.ico into Windows executable");
}
