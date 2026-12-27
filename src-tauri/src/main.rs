#![cfg_attr(not(debug_assertions), windows_subsystem = "windows")]

fn main() {
    // Keep WebView2 cache and profile strictly inside Atlas's portable data/ folder.
    let paths = atlas_lib::portable::PortablePaths::resolve();
    let _ = paths.ensure_dirs();
    std::env::set_var("WEBVIEW2_USER_DATA_FOLDER", &paths.webview_dir);

    atlas_lib::run(paths);
}
