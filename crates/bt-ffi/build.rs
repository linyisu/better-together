use std::path::Path;

fn main() {
    println!("cargo:rerun-if-changed=src/lib.rs");

    let out_dir = Path::new("../../csharp/BetterTogether.Native");
    std::fs::create_dir_all(out_dir).expect("failed to create C# Native binding directory");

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
