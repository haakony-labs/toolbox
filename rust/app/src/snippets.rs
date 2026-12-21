//! The snippet tree, ported from core.cjs. The file format is the Windows app's snippets.json, so
//! all three apps can share one; fields this app does not know are kept as they are.

use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Folder {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub folders: Vec<Folder>,
    #[serde(default)]
    pub snippets: Vec<Snippet>,
    #[serde(flatten)]
    pub extra: Map<String, Value>,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
pub struct Snippet {
    #[serde(default)]
    pub name: String,
    #[serde(default)]
    pub text: String,
    #[serde(flatten)]
    pub extra: Map<String, Value>,
}

fn folder(name: &str) -> Folder {
    Folder { name: name.into(), ..Folder::default() }
}

pub fn examples() -> Folder {
    let mut group = folder("Examples");
    for (name, text) in [
        ("Today's date", "{date}"),
        ("Timestamp", "{date:yyyy-MM-dd} {time:HH:mm}"),
        ("Quote the clipboard", "> {clipboard}\n\n{cursor}"),
    ] {
        group.snippets.push(Snippet { name: name.into(), text: text.into(), extra: Map::new() });
    }
    Folder { folders: vec![group], ..Folder::default() }
}

/// Every snippet with where it lives, as the renderer lists them.
pub fn list_snippets(root: &Folder) -> Vec<Value> {
    fn walk(node: &Folder, trail: &[usize], names: &[&str], out: &mut Vec<Value>) {
        for (index, item) in node.snippets.iter().enumerate() {
            let mut value = serde_json::to_value(item).unwrap_or_default();
            if let Value::Object(map) = &mut value {
                map.insert("trail".into(), json!(trail));
                map.insert("index".into(), json!(index));
                map.insert("group".into(), json!(names.join(" / ")));
            }
            out.push(value);
        }
        for (i, child) in node.folders.iter().enumerate() {
            let trail = [trail, &[i]].concat();
            let names = [names, &[child.name.as_str()]].concat();
            walk(child, &trail, &names, out);
        }
    }
    let mut out = Vec::new();
    walk(root, &[], &[], &mut out);
    out
}

pub fn list_folders(root: &Folder) -> Vec<Value> {
    fn walk(node: &Folder, trail: &[usize], names: &[&str], out: &mut Vec<Value>) {
        for (i, child) in node.folders.iter().enumerate() {
            let trail = [trail, &[i]].concat();
            let names = [names, &[child.name.as_str()]].concat();
            out.push(json!({ "group": names.join(" / "), "trail": trail }));
            walk(child, &trail, &names, out);
        }
    }
    let mut out = Vec::new();
    walk(root, &[], &[], &mut out);
    out
}

fn parts(name: &str) -> Vec<String> {
    name.split('/').map(str::trim).filter(|s| !s.is_empty()).map(String::from).collect()
}

fn descendants<'a>(root: &'a mut Folder, names: &[String]) -> &'a mut Folder {
    let mut node = root;
    for name in names {
        let index = match node.folders.iter().position(|f| &f.name == name) {
            Some(index) => index,
            None => {
                node.folders.push(folder(name));
                node.folders.len() - 1
            }
        };
        node = &mut node.folders[index];
    }
    node
}

fn walk_mut<'a>(root: &'a mut Folder, trail: &[usize]) -> Option<&'a mut Folder> {
    let mut node = root;
    for &i in trail {
        node = node.folders.get_mut(i)?;
    }
    Some(node)
}

/// Where an item lives, as the renderer sends it back.
#[derive(Debug, Clone, Deserialize)]
pub struct Place {
    pub trail: Vec<usize>,
    #[serde(default)]
    pub index: usize,
    #[serde(default)]
    pub group: String,
}

/// Adds, renames, moves or (with `name` None) deletes a folder.
pub fn edit_folder(root: &Folder, old: Option<Place>, name: Option<&str>) -> Result<Folder, String> {
    let mut tree = root.clone();
    let mut moved = None;
    if let Some(old) = &old {
        let Some((&last, parent_trail)) = old.trail.split_last() else {
            return Err("Cannot move the root folder.".into());
        };
        let parent = walk_mut(&mut tree, parent_trail).ok_or("Folder changed. Try again.")?;
        let expected = parts(&old.group).pop().unwrap_or_default();
        if last >= parent.folders.len() || parent.folders[last].name != expected {
            return Err("Folder changed. Try again.".into());
        }
        let taken = parent.folders.remove(last);
        if name.is_none() {
            if !taken.folders.is_empty() || !taken.snippets.is_empty() {
                return Err("Move the contents out of the folder before deleting it.".into());
            }
            return Ok(tree);
        }
        moved = Some(taken);
    }
    let mut names = parts(name.unwrap_or_default());
    if names.is_empty() {
        return Err("Enter a folder name.".into());
    }
    if let Some(old) = &old
        && names.join(" / ").starts_with(&format!("{} / ", old.group))
    {
        return Err("Cannot move a folder inside itself.".into());
    }
    let leaf = names.pop().unwrap_or_default();
    let target = descendants(&mut tree, &names);
    if target.folders.iter().any(|child| child.name == leaf) {
        return Err("That folder already exists.".into());
    }
    let mut node = moved.unwrap_or_default();
    node.name = leaf;
    target.folders.push(node);
    Ok(tree)
}

#[derive(Debug, Clone, Deserialize)]
pub struct SnippetValue {
    pub name: String,
    #[serde(default)]
    pub group: String,
    #[serde(default)]
    pub text: String,
}

/// Replaces `old` with `value`; either may be missing to add or delete.
pub fn edit_snippet(root: &Folder, old: Option<Place>, value: Option<SnippetValue>) -> Result<Folder, String> {
    let mut tree = root.clone();
    if let Some(old) = old {
        let node = walk_mut(&mut tree, &old.trail).ok_or("Snippet changed. Try again.")?;
        if old.index >= node.snippets.len() {
            return Err("Snippet changed. Try again.".into());
        }
        node.snippets.remove(old.index);
    }
    if let Some(value) = value {
        let node = descendants(&mut tree, &parts(&value.group));
        node.snippets.push(Snippet { name: value.name.trim().into(), text: value.text, extra: Map::new() });
    }
    Ok(tree)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn place(group: &str, trail: &[usize]) -> Option<Place> {
        Some(Place { trail: trail.to_vec(), index: 0, group: group.into() })
    }

    #[test]
    fn examples_list_like_core_cjs() {
        let tree = examples();
        let snippets = list_snippets(&tree);
        assert_eq!(snippets.len(), 3);
        assert_eq!(snippets[1]["group"], "Examples");
        assert_eq!(snippets[1]["trail"], json!([0]));
        assert_eq!(snippets[1]["index"], 1);
    }

    #[test]
    fn nested_folders_are_made_moved_and_deleted() {
        let tree = edit_folder(&examples(), None, Some("Work / Staff")).unwrap();
        let folders: Vec<String> = list_folders(&tree).iter().map(|f| f["group"].as_str().unwrap().to_string()).collect();
        assert_eq!(folders, ["Examples", "Work", "Work / Staff"]);
        assert_eq!(edit_folder(&tree, None, Some("Work/Staff")).unwrap_err(), "That folder already exists.");
        assert_eq!(edit_folder(&tree, place("Work", &[1]), Some("Work / Staff / Deep")).unwrap_err(), "Cannot move a folder inside itself.");
        let moved = edit_folder(&tree, place("Work / Staff", &[1, 0]), Some("Team")).unwrap();
        assert_eq!(list_folders(&moved).len(), 3);
        assert_eq!(edit_folder(&tree, place("Examples", &[0]), None).unwrap_err(), "Move the contents out of the folder before deleting it.");
        let gone = edit_folder(&tree, place("Work / Staff", &[1, 0]), None).unwrap();
        assert_eq!(list_folders(&gone).len(), 2);
        assert_eq!(edit_folder(&tree, place("Wrong", &[1]), None).unwrap_err(), "Folder changed. Try again.");
    }

    #[test]
    fn snippets_are_edited_and_unknown_fields_kept() {
        let mut tree: Folder = serde_json::from_value(json!({
            "name": "", "folders": [], "snippets": [{ "name": "A", "text": "a", "hotkey": "F9" }], "version": 2
        }))
        .unwrap();
        tree = edit_snippet(&tree, None, Some(SnippetValue { name: " B ".into(), group: "New".into(), text: "b".into() })).unwrap();
        let saved = serde_json::to_value(&tree).unwrap();
        assert_eq!(saved["version"], 2);
        assert_eq!(saved["snippets"][0]["hotkey"], "F9");
        assert_eq!(saved["folders"][0]["snippets"][0]["name"], "B");
        let tree = edit_snippet(&tree, Some(Place { trail: vec![], index: 0, group: String::new() }), None).unwrap();
        assert!(tree.snippets.is_empty());
    }
}
