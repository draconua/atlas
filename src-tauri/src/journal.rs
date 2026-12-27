use crate::portable::PortablePaths;
use crate::types::JournalEntry;
use chrono::Utc;
use std::fs::{self, OpenOptions};
use std::io::{BufRead, BufReader, Write};
use uuid::Uuid;

pub fn append(
    paths: &PortablePaths,
    category: &str,
    action: &str,
    status: &str,
    target: Option<&str>,
    details: &str,
    bytes_affected: u64,
) -> Result<JournalEntry, String> {
    paths.ensure_dirs()?;
    let entry = JournalEntry {
        id: Uuid::new_v4().to_string(),
        timestamp: Utc::now().to_rfc3339(),
        category: category.to_string(),
        action: action.to_string(),
        status: status.to_string(),
        target: target.map(|s| s.to_string()),
        details: details.to_string(),
        bytes_affected,
    };

    let line = serde_json::to_string(&entry)
        .map_err(|e| format!("Ошибка сериализации журнала: {}", e))?;

    let mut file = OpenOptions::new()
        .create(true)
        .append(true)
        .open(&paths.journal_path)
        .map_err(|e| format!("Не удалось открыть журнал: {}", e))?;

    writeln!(file, "{}", line).map_err(|e| format!("Не удалось записать в журнал: {}", e))?;
    Ok(entry)
}

pub fn read_all(paths: &PortablePaths, limit: Option<usize>) -> Vec<JournalEntry> {
    let Ok(file) = fs::File::open(&paths.journal_path) else {
        return Vec::new();
    };
    let reader = BufReader::new(file);
    let mut entries: Vec<JournalEntry> = reader
        .lines()
        .filter_map(|line| line.ok())
        .filter_map(|line| serde_json::from_str::<JournalEntry>(&line).ok())
        .collect();
    entries.reverse();
    if let Some(max) = limit {
        entries.truncate(max);
    }
    entries
}

pub fn count(paths: &PortablePaths) -> usize {
    let Ok(file) = fs::File::open(&paths.journal_path) else {
        return 0;
    };
    BufReader::new(file)
        .lines()
        .filter_map(|l| l.ok())
        .filter(|l| !l.trim().is_empty())
        .count()
}

pub fn clear(paths: &PortablePaths) -> Result<(), String> {
    if paths.journal_path.exists() {
        fs::remove_file(&paths.journal_path)
            .map_err(|e| format!("Не удалось очистить журнал: {}", e))?;
    }
    Ok(())
}
