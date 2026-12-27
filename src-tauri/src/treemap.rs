use crate::types::{DriveInfo, TreemapNode, TreemapScanResult};
use std::fs;
use std::path::Path;
use std::process::Command;
use std::time::Instant;

#[cfg(windows)]
use std::os::windows::ffi::OsStrExt;
#[cfg(windows)]
use std::ffi::OsStr;

const MAX_CHILDREN_PER_NODE: usize = 36;
const MAX_TREE_DEPTH: usize = 4;

pub fn list_drives() -> Vec<DriveInfo> {
    let mut drives = Vec::new();
    #[cfg(windows)]
    unsafe {
        use windows_sys::Win32::Storage::FileSystem::{
            GetDiskFreeSpaceExW, GetLogicalDrives, GetVolumeInformationW,
        };
        let mask = GetLogicalDrives();
        for i in 0..26u32 {
            if (mask & (1 << i)) == 0 {
                continue;
            }
            let letter = (b'A' + i as u8) as char;
            let root = format!("{}:\\", letter);
            let wide: Vec<u16> = OsStr::new(&root).encode_wide().chain(Some(0)).collect();

            let mut free_avail = 0u64;
            let mut total = 0u64;
            let mut free_total = 0u64;
            if GetDiskFreeSpaceExW(wide.as_ptr(), &mut free_avail, &mut total, &mut free_total) == 0
            {
                continue;
            }
            if total == 0 {
                continue;
            }

            let mut vol_name = [0u16; 261];
            let ok = GetVolumeInformationW(
                wide.as_ptr(),
                vol_name.as_mut_ptr(),
                vol_name.len() as u32,
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                std::ptr::null_mut(),
                0,
            );
            let label = if ok != 0 {
                let len = vol_name.iter().position(|&c| c == 0).unwrap_or(0);
                let s = String::from_utf16_lossy(&vol_name[..len]).trim().to_string();
                if s.is_empty() {
                    "Локальный диск".to_string()
                } else {
                    s
                }
            } else {
                "Локальный диск".to_string()
            };

            drives.push(DriveInfo {
                root,
                label,
                total_bytes: total,
                free_bytes: free_avail,
                used_bytes: total.saturating_sub(free_avail),
            });
        }
    }
    drives
}

pub fn scan_directory(root_path: &str, max_depth: Option<usize>) -> Result<TreemapScanResult, String> {
    let start = Instant::now();
    let path = Path::new(root_path);
    if !path.exists() {
        return Err(format!("Путь не найден: {}", root_path));
    }
    if !path.is_dir() {
        return Err("Выберите папку или диск для карты пространства".to_string());
    }

    let depth_limit = max_depth.unwrap_or(MAX_TREE_DEPTH).clamp(1, 6);
    let mut file_count = 0u64;
    let mut skipped_count = 0u64;

    let root = build_node(path, 0, depth_limit, &mut file_count, &mut skipped_count);
    let total_bytes = root.size_bytes;

    Ok(TreemapScanResult {
        root_path: root_path.to_string(),
        root,
        total_bytes,
        file_count,
        skipped_count,
        duration_ms: start.elapsed().as_millis() as u64,
    })
}

fn build_node(
    path: &Path,
    depth: usize,
    max_depth: usize,
    file_count: &mut u64,
    skipped_count: &mut u64,
) -> TreemapNode {
    let name = node_name(path);
    let path_str = path.to_string_lossy().to_string();

    let entries = match fs::read_dir(path) {
        Ok(rd) => rd,
        Err(_) => {
            *skipped_count += 1;
            return TreemapNode {
                name,
                path: path_str,
                size_bytes: 0,
                is_dir: true,
                item_count: 0,
                children: Vec::new(),
            };
        }
    };

    let mut total_size = 0u64;
    let mut item_count = 0u64;
    let mut children: Vec<TreemapNode> = Vec::new();

    for entry in entries {
        let Ok(entry) = entry else {
            *skipped_count += 1;
            continue;
        };
        let entry_path = entry.path();
        let Ok(meta) = fs::symlink_metadata(&entry_path) else {
            *skipped_count += 1;
            continue;
        };
        // Avoid infinite loops / double counting from junctions or symlinks
        if meta.file_type().is_symlink() {
            continue;
        }
        #[cfg(windows)]
        {
            use std::os::windows::fs::MetadataExt;
            const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0400;
            if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                continue;
            }
        }

        if meta.is_file() {
            let sz = meta.len();
            total_size += sz;
            item_count += 1;
            *file_count += 1;
            if depth < max_depth {
                children.push(TreemapNode {
                    name: node_name(&entry_path),
                    path: entry_path.to_string_lossy().to_string(),
                    size_bytes: sz,
                    is_dir: false,
                    item_count: 1,
                    children: Vec::new(),
                });
            }
        } else if meta.is_dir() {
            if depth + 1 >= max_depth {
                let (sz, cnt, skipped) = measure_dir_fast(&entry_path);
                total_size += sz;
                item_count += cnt;
                *file_count += cnt;
                *skipped_count += skipped;
                if sz > 0 {
                    children.push(TreemapNode {
                        name: node_name(&entry_path),
                        path: entry_path.to_string_lossy().to_string(),
                        size_bytes: sz,
                        is_dir: true,
                        item_count: cnt,
                        children: Vec::new(),
                    });
                }
            } else {
                let child = build_node(&entry_path, depth + 1, max_depth, file_count, skipped_count);
                total_size += child.size_bytes;
                item_count += child.item_count;
                if child.size_bytes > 0 {
                    children.push(child);
                }
            }
        }
    }

    if depth < max_depth && !children.is_empty() {
        children.sort_by(|a, b| b.size_bytes.cmp(&a.size_bytes));
        if children.len() > MAX_CHILDREN_PER_NODE {
            let rest = children.split_off(MAX_CHILDREN_PER_NODE);
            let other_size: u64 = rest.iter().map(|c| c.size_bytes).sum();
            let other_count: u64 = rest.iter().map(|c| c.item_count).sum();
            if other_size > 0 {
                children.push(TreemapNode {
                    name: format!("Прочее ({})", rest.len()),
                    path: format!("__other__:{}", path_str),
                    size_bytes: other_size,
                    is_dir: true,
                    item_count: other_count,
                    children: rest,
                });
            }
        }
    }

    TreemapNode {
        name,
        path: path_str,
        size_bytes: total_size,
        is_dir: true,
        item_count,
        children,
    }
}

fn measure_dir_fast(root: &Path) -> (u64, u64, u64) {
    let mut size = 0u64;
    let mut files = 0u64;
    let mut skipped = 0u64;
    let mut stack = vec![root.to_path_buf()];

    while let Some(dir) = stack.pop() {
        let Ok(rd) = fs::read_dir(&dir) else {
            skipped += 1;
            continue;
        };
        for entry in rd {
            let Ok(entry) = entry else {
                skipped += 1;
                continue;
            };
            let Ok(meta) = fs::symlink_metadata(entry.path()) else {
                skipped += 1;
                continue;
            };
            if meta.file_type().is_symlink() {
                continue;
            }
            #[cfg(windows)]
            {
                use std::os::windows::fs::MetadataExt;
                const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0400;
                if meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT != 0 {
                    continue;
                }
            }
            if meta.is_file() {
                size += meta.len();
                files += 1;
            } else if meta.is_dir() {
                stack.push(entry.path());
            }
        }
    }
    (size, files, skipped)
}

fn node_name(path: &Path) -> String {
    path.file_name()
        .map(|n| n.to_string_lossy().to_string())
        .filter(|s| !s.is_empty())
        .unwrap_or_else(|| path.to_string_lossy().to_string())
}

pub fn reveal_in_explorer(path: &str) -> Result<(), String> {
    let p = Path::new(path);
    if !p.exists() {
        if let Some(parent) = p.parent() {
            if parent.exists() {
                Command::new("explorer.exe")
                    .arg(parent)
                    .spawn()
                    .map_err(|e| format!("Не удалось открыть Проводник: {}", e))?;
                return Ok(());
            }
        }
        return Err(format!("Путь не существует: {}", path));
    }

    if p.is_file() {
        // Explorer expects /select,<path> as one argument; using raw_arg avoids broken quoting.
        #[cfg(windows)]
        {
            use std::os::windows::process::CommandExt;
            let cleaned = path.replace('/', "\\");
            Command::new("explorer.exe")
                .raw_arg(format!("/select,\"{}\"", cleaned))
                .spawn()
                .map_err(|e| format!("Не удалось открыть Проводник: {}", e))?;
        }
        #[cfg(not(windows))]
        {
            Command::new("explorer.exe")
                .arg(p.parent().unwrap_or(p))
                .spawn()
                .map_err(|e| e.to_string())?;
        }
    } else {
        Command::new("explorer.exe")
            .arg(p)
            .spawn()
            .map_err(|e| format!("Не удалось открыть Проводник: {}", e))?;
    }
    Ok(())
}
