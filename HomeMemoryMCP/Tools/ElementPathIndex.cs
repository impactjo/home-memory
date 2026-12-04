using HomeMemory.MCP.Db;

namespace HomeMemory.MCP.Tools;

/// <summary>
/// Element lookup by path over the rows of <see cref="QueryHelpers.LoadEtree"/>. A path
/// selects through the canonical short-name path first and through the long-name path only
/// when no canonical path matches. A path that several elements share stays ambiguous for
/// that path alone instead of failing the lookup of the whole tree.
/// </summary>
internal sealed class ElementPathIndex
{
    private readonly Dictionary<string, List<Row>> _canonical = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Row>> _longName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Row> _byOid;

    internal ElementPathIndex(List<Row> rows, Dictionary<string, Row> byOid)
    {
        _byOid = byOid;
        foreach (var row in rows)
        {
            Add(_canonical, row.Str("FULLNAME"), row);
            Add(_longName, row.Str("LONGNAME"), row);
        }
    }

    /// <summary>Elements the path selects: its canonical matches, else its long-name matches.</summary>
    internal IReadOnlyList<Row> Matches(string path) =>
        _canonical.TryGetValue(path, out var canonical) ? canonical
        : _longName.TryGetValue(path, out var longName) ? longName
        : [];

    /// <summary>True when any element has this canonical or long-name path.</summary>
    internal bool ContainsKey(string path) => _canonical.ContainsKey(path) || _longName.ContainsKey(path);

    /// <summary>True when the path is the canonical or long-name path of the element with this OID.</summary>
    internal bool IsPathOf(object? oid, string path) =>
        _byOid.TryGetValue(FirebirdDb.OidKey(oid), out var row)
        && (string.Equals(row.Str("FULLNAME"), path, StringComparison.OrdinalIgnoreCase)
            || string.Equals(row.Str("LONGNAME"), path, StringComparison.OrdinalIgnoreCase));

    private static void Add(Dictionary<string, List<Row>> index, string path, Row row)
    {
        if (!index.TryGetValue(path, out var rows))
            index[path] = rows = [];
        rows.Add(row);
    }
}
