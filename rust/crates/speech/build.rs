//! Links the OpenVINO build of the worker. whisper-rs-sys builds whisper.cpp's OpenVINO encoder
//! into libwhisper (WHISPER_OPENVINO=ON, with CMAKE_PREFIX_PATH at the runtime) but does not link
//! the runtime, so this links it from TOOLBOX_OPENVINO: an OpenVINO folder with libs/ inside, as
//! the pip wheel unpacks.

fn main() {
    println!("cargo:rerun-if-env-changed=TOOLBOX_OPENVINO");
    if std::env::var_os("CARGO_FEATURE_OPENVINO").is_none() {
        return;
    }
    let root = std::env::var("TOOLBOX_OPENVINO").expect("TOOLBOX_OPENVINO must name the OpenVINO runtime folder");
    let libs = std::path::Path::new(&root).join("libs");
    println!("cargo:rustc-link-search=native={}", libs.display());
    if std::env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        println!("cargo:rustc-link-lib=dylib=openvino");
        println!("cargo:rustc-link-lib=dylib=openvino_c");
        return;
    }
    // The wheel ships only versioned names.
    let versioned = |prefix: &str| {
        std::fs::read_dir(&libs)
            .expect("OpenVINO libs folder")
            .filter_map(|e| e.ok()?.file_name().into_string().ok())
            .find(|name| name.starts_with(prefix) && name[prefix.len()..].chars().all(|c| c.is_ascii_digit() || c == '.'))
            .unwrap_or_else(|| panic!("{prefix}* missing from {}", libs.display()))
    };
    // Given as link arguments, which come after libwhisper, so --as-needed keeps them.
    for prefix in ["libopenvino.so.", "libopenvino_c.so."] {
        println!("cargo:rustc-link-arg-bins={}", libs.join(versioned(prefix)).display());
    }
    // Packages put the runtime in /usr/lib/<product>; tests keep it beside the worker. DT_RPATH
    // (not RUNPATH) also covers libopenvino's own libtbb.
    println!("cargo:rustc-link-arg-bins=-Wl,--disable-new-dtags");
    println!("cargo:rustc-link-arg-bins=-Wl,-rpath,$ORIGIN:$ORIGIN/../lib/Haakony Toolbox");
}
