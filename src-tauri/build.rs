fn main() {
    // Tauri 的默认 build script 只监听配置文件；图标更新时也必须重新生成
    // Windows resource.lib，否则增量构建会把旧图标继续链接进 EXE。
    println!("cargo:rerun-if-changed=icons/icon.ico");
    println!("cargo:rerun-if-changed=windows/app.manifest");
    #[cfg(windows)]
    {
        // Keep debug/test binaries runnable by Cargo. The distributed release
        // executable gets the elevated manifest required for SendInput into
        // an administrator-level League process.
        if std::env::var("PROFILE").as_deref() == Ok("release") {
            let windows = tauri_build::WindowsAttributes::new()
                .app_manifest(include_str!("windows/app.manifest"));
            tauri_build::try_build(tauri_build::Attributes::new().windows_attributes(windows))
                .expect("failed to run tauri build script");
        } else {
            tauri_build::build();
        }
    }
    #[cfg(not(windows))]
    tauri_build::build();
}
