use std::path::PathBuf;

fn main() {
    println!("cargo:rerun-if-changed=src/lib.rs");

    let manifest_dir = PathBuf::from(
        std::env::var("CARGO_MANIFEST_DIR").expect("CARGO_MANIFEST_DIR not set"),
    );
    let out_dir = manifest_dir
        .join("..")
        .join("..")
        .join("csharp")
        .join("BetterTogether.Native");
    std::fs::create_dir_all(&out_dir).expect("failed to create C# Native binding directory");

    csbindgen::Builder::default()
        .input_extern_file("src/lib.rs")
        .csharp_dll_name("better_together_core")
        .csharp_namespace("BetterTogether.Native")
        .csharp_class_name("NativeMethods")
        .csharp_class_accessibility("internal")
        .csharp_use_nint_types(false)
        .generate_csharp_file(out_dir.join("NativeMethods.g.cs"))
        .expect("csbindgen failed to generate C# bindings");
}
