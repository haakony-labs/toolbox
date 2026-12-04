namespace HaakonyToolbox.Clips;

/// <summary>A row in the clipboard popup.</summary>
internal abstract record PopupRow;

/// <summary>A clipboard history entry; Number is its digit shortcut (1–9, 0 for the tenth), or null.</summary>
internal sealed record EntryRow(ClipEntry Entry, int? Number) : PopupRow;

/// <summary>"Nothing copied yet", "No matches"…</summary>
internal sealed record MessageRow(string Text) : PopupRow;

/// <summary>The bar that opens and closes the snippets section.</summary>
internal sealed record SnippetsHeaderRow(bool Expanded, int Count) : PopupRow;

internal sealed record FolderRow(SnippetFolder Folder, int Depth, bool Expanded) : PopupRow;

/// <summary>A snippet; Path is its folder path, shown while searching.</summary>
internal sealed record SnippetRow(Snippet Snippet, int Depth, string Path) : PopupRow;

/// <summary>Works out the popup's rows: the history, then the snippets bar and, when it's open, the snippet
/// folders. While searching, both lists are filtered and snippets are shown flat with their folder.</summary>
internal static class PopupRows
{
    public const string NothingCopied = "Nothing copied yet";
    public const string NoMatches = "No matches";

    public static List<PopupRow> Build(IReadOnlyList<ClipEntry> entries, SnippetFolder snippets, bool snippetsOpen,
                                       IReadOnlySet<SnippetFolder> openFolders, string filter)
    {
        var rows = new List<PopupRow>();
        bool searching = filter.Length > 0;

        var shown = searching ? entries.Where(e => Matches(e.Preview, filter)).ToList() : entries.ToList();
        for (int i = 0; i < shown.Count; i++)
            rows.Add(new EntryRow(shown[i], searching ? null : i < 9 ? i + 1 : i == 9 ? 0 : null));
        if (shown.Count == 0) rows.Add(new MessageRow(searching ? NoMatches : NothingCopied));

        var all = snippets.All().ToList();
        if (searching)
        {
            var hits = all.Where(s => Matches(s.Snippet.Name, filter) || Matches(s.Snippet.Text, filter)).ToList();
            if (hits.Count == 0) return rows;
            rows.Add(new SnippetsHeaderRow(true, hits.Count));
            rows.AddRange(hits.Select(h => new SnippetRow(h.Snippet, 0, h.Path)));
            return rows;
        }

        rows.Add(new SnippetsHeaderRow(snippetsOpen, all.Count));
        if (snippetsOpen) AddFolder(rows, snippets, 0, openFolders);
        return rows;
    }

    private static void AddFolder(List<PopupRow> rows, SnippetFolder folder, int depth, IReadOnlySet<SnippetFolder> open)
    {
        foreach (var sub in folder.Folders)
        {
            bool expanded = open.Contains(sub);
            rows.Add(new FolderRow(sub, depth, expanded));
            if (expanded) AddFolder(rows, sub, depth + 1, open);
        }
        foreach (var snippet in folder.Snippets) rows.Add(new SnippetRow(snippet, depth, ""));
    }

    private static bool Matches(string text, string filter) => text.Contains(filter, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>Whether a row does something when chosen (messages don't).</summary>
    public static bool IsChoosable(PopupRow row) => row is not MessageRow;
}
