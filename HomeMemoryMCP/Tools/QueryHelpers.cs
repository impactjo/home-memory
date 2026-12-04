using HomeMemory.MCP.Db;

namespace HomeMemory.MCP.Tools;

/// <summary>
/// Internal query helpers shared by ElementTools and ConnectionTools.
/// Not part of the public MCP tool API.
/// </summary>
internal static class QueryHelpers
{
    internal static (List<Row> all, Dictionary<string, Row> byOid, ElementPathIndex byFullName)
        LoadEtree(FbConnection conn)
    {
        var all = FirebirdDb.ExecuteQuery(conn,
            $"""
            {SqlQueries.EtreeCte}
            SELECT "Oid", FULLNAME, LONGNAME, "PartOfElement", DEPTH,
                   CHAR_LENGTH(FULLNAME) AS FULLNAME_LEN,
                   CHAR_LENGTH(LONGNAME) AS LONGNAME_LEN,
                   CHAR_LENGTH("Name") AS NAME_LEN,
                   CHAR_LENGTH(NULLIF(TRIM("ShortName"), '')) AS SHORT_LEN
            FROM ETREE
            """);
        var byOid = all.ToDictionary(
            r => FirebirdDb.OidKey(r["Oid"]),
            r => r,
            StringComparer.OrdinalIgnoreCase);
        // Long-name paths are accepted as fallback for when a model passes the full name
        // instead of the short name (e.g. 'House/Ground Floor' instead of 'House/GF').
        return (all, byOid, new ElementPathIndex(all, byOid));
    }

    internal static string NormalizePath(string path)
        => path.Trim().TrimEnd('/');

    /// <summary>
    /// Checks the three path widths of <see cref="SqlQueries.EtreeCteBody"/> after a write that
    /// places an element under <paramref name="parent"/> (null for top level) with a path
    /// segment of <paramref name="segmentLength"/> and a name of <paramref name="nameLength"/>
    /// characters. For a rename or move, pass its OID in <paramref name="changedOid"/>: every
    /// descendant shifts by the same amounts and is checked too. <paramref name="all"/> and
    /// <paramref name="parent"/> come from <see cref="LoadEtree"/>. Stored lengths are taken
    /// from its *_LEN columns, not from the path text, because reading drops trailing spaces
    /// that the tree query keeps. Returns an error message, or null when every path fits.
    /// </summary>
    internal static string? ElementPathLengthError(
        List<Row> all, string? changedOid, Row? parent, int segmentLength, int nameLength)
    {
        var fullLength = (parent == null ? 0 : Convert.ToInt32(parent["FULLNAME_LEN"]) + 1) + segmentLength;
        var longLength = (parent == null ? 0 : Convert.ToInt32(parent["LONGNAME_LEN"]) + 1) + nameLength;
        var depth = parent == null ? 0 : Convert.ToInt32(parent["DEPTH"]) + 1;
        var maxFull = fullLength;
        var maxLong = longLength;
        var maxSort = SortPathLength(fullLength, depth);

        if (changedOid != null)
        {
            var key = FirebirdDb.OidKey(changedOid);
            var self = all.First(r => FirebirdDb.OidKey(r["Oid"]).Equals(key, StringComparison.OrdinalIgnoreCase));
            var fullShift = fullLength - Convert.ToInt32(self["FULLNAME_LEN"]);
            var longShift = longLength - Convert.ToInt32(self["LONGNAME_LEN"]);
            var depthShift = depth - Convert.ToInt32(self["DEPTH"]);

            var childrenByParent = all.ToLookup(
                r => FirebirdDb.OidKey(r["PartOfElement"]),
                StringComparer.OrdinalIgnoreCase);
            var pending = new Stack<string>([key]);
            while (pending.Count > 0)
            {
                foreach (var child in childrenByParent[pending.Pop()])
                {
                    var childFull = Convert.ToInt32(child["FULLNAME_LEN"]) + fullShift;
                    maxFull = Math.Max(maxFull, childFull);
                    maxLong = Math.Max(maxLong, Convert.ToInt32(child["LONGNAME_LEN"]) + longShift);
                    maxSort = Math.Max(maxSort,
                        SortPathLength(childFull, Convert.ToInt32(child["DEPTH"]) + depthShift));
                    pending.Push(FirebirdDb.OidKey(child["Oid"]));
                }
            }
        }

        var subject = changedOid == null ? "the resulting element" : "the resulting element or sub-element";
        if (maxFull > SqlQueries.ElementPathMaxLength)
            return $"Error: {subject} path exceeds maximum length of {SqlQueries.ElementPathMaxLength} characters " +
                   $"(got {maxFull}). Use shorter names or short names, or a less deeply nested parent.";
        if (maxLong > SqlQueries.ElementPathMaxLength)
            return $"Error: {subject} long-name path (built from names, ignoring short names) exceeds maximum length " +
                   $"of {SqlQueries.ElementPathMaxLength} characters (got {maxLong}). Use shorter names or a less deeply nested parent.";
        if (maxSort > SqlQueries.ElementSortPathMaxLength)
            return $"Error: the element tree would become too deep: the internal sort path of {subject} exceeds maximum length " +
                   $"of {SqlQueries.ElementSortPathMaxLength} characters (got {maxSort}). Use fewer nesting levels.";
        return null;
    }

    private static int SortPathLength(int fullLength, int depth) =>
        fullLength + SqlQueries.ElementSortKeyLength * (depth + 1);

    /// <summary>Stored length of the trimmed short name of a <see cref="LoadEtree"/> row, null when it has none.</summary>
    internal static int? StoredShortNameLength(Row row) =>
        row["SHORT_LEN"] is null ? null : Convert.ToInt32(row["SHORT_LEN"]);

    /// <summary>Stored length of the name of a <see cref="LoadEtree"/> row.</summary>
    internal static int StoredNameLength(Row row) => Convert.ToInt32(row["NAME_LEN"]);

    /// <summary>
    /// Applies a CLEAR-aware text update to a single CEntity column inside an open transaction.
    /// No-op when <paramref name="value"/> is null (field not provided); "CLEAR" sets the column
    /// to NULL; any other value is trimmed and written.
    /// IMPORTANT: <paramref name="column"/> is interpolated into the SQL — pass only fixed,
    /// code-controlled column names (e.g. "Purpose"), never user input.
    /// </summary>
    internal static void SetCEntityField(
        FbConnection conn, FbTransaction txn, string oid, string column, string? value)
    {
        if (value == null) return;
        FirebirdDb.ExecuteNonQuery(conn, txn,
            $"""UPDATE "CEntity" SET "{column}" = ? WHERE "Oid" = ?""",
            value == "CLEAR" ? DBNull.Value : (object)value.Trim(), oid);
    }

    /// <summary>
    /// Formats CreatedOn/CreatedBy/UpdatedOn/UpdatedBy from <paramref name="row"/> into up to two
    /// audit lines ("Created" and "Updated"), padded to <paramref name="labelWidth"/> to match the
    /// surrounding field block. A line is omitted entirely when neither the timestamp nor the user
    /// is present. Treats null and DBNull the same, since some queries reach CreatedOn/CreatedBy via
    /// a LEFT JOIN where the CEntity row itself can be absent.
    /// </summary>
    internal static List<string> FormatAuditLines(Row row, int labelWidth)
    {
        var lines = new List<string>();
        AppendAuditLine(lines, "Created", row.GetValueOrDefault("CreatedOn"), row.Str("CreatedBy"), labelWidth);
        AppendAuditLine(lines, "Updated", row.GetValueOrDefault("UpdatedOn"), row.Str("UpdatedBy"), labelWidth);
        return lines;
    }

    private static void AppendAuditLine(List<string> lines, string verb, object? onValue, string byValue, int labelWidth)
    {
        bool hasOn = onValue is DateTime;
        bool hasBy = !string.IsNullOrEmpty(byValue);
        if (!hasOn && !hasBy) return;

        string text = hasOn && hasBy
            ? $"{(DateTime)onValue!:yyyy-MM-dd HH:mm} UTC by {byValue}"
            : hasOn
                ? $"{(DateTime)onValue!:yyyy-MM-dd HH:mm} UTC"
                : byValue;

        var label = hasOn ? verb : $"{verb} by";
        lines.Add($"  {label.PadRight(labelWidth)}: {text}");
    }

    /// <summary>
    /// Extra SELECT columns that turn a bare category name in a detail output into a reference a
    /// follow-up call can take over unchanged: the full category path, the stable category OID, and
    /// one flag per category text field. The flags are computed in SQL because a detail call must not
    /// transfer the up to 4000 characters of Description and UserManual just to learn whether they
    /// are empty. Requires <see cref="CategoryReferenceJoins"/>, an alias "cat" for the category, and
    /// a query opened with <see cref="SqlQueries.CatCte"/>.
    /// </summary>
    internal const string CategoryReferenceColumns = """
                       ct.CAT_FULLNAME AS CategoryPath,
                       cat."Oid"       AS CategoryOid,
                       CASE WHEN NULLIF(TRIM(catce."Purpose"), '')     IS NULL THEN 0 ELSE 1 END AS CatHasPurpose,
                       CASE WHEN NULLIF(TRIM(catce."Note"), '')        IS NULL THEN 0 ELSE 1 END AS CatHasNote,
                       CASE WHEN NULLIF(TRIM(catce."Description"), '') IS NULL THEN 0 ELSE 1 END AS CatHasDescription,
                       CASE WHEN NULLIF(TRIM(catce."UserManual"), '')  IS NULL THEN 0 ELSE 1 END AS CatHasUserManual
        """;

    /// <summary>Joins required by <see cref="CategoryReferenceColumns"/>.</summary>
    internal const string CategoryReferenceJoins = """
                LEFT JOIN CAT_TREE   ct    ON ct."Oid"    = cat."Oid"
                LEFT JOIN "CEntity"  catce ON catce."Oid" = cat."Oid"
        """;

    /// <summary>
    /// Formats the category of an element or connection as a usable reference: full path, flags for
    /// the category text fields that are filled, and the stable OID. The bare name alone is not a
    /// reference: category names repeat across branches, so a follow-up get_category_details on the
    /// name can resolve ambiguously and fail. Returns an empty list when the row has no category.
    /// </summary>
    internal static List<string> FormatCategoryLines(Row row, int labelWidth)
    {
        var path = row.Str("CategoryPath");
        if (string.IsNullOrEmpty(path)) path = row.Str("CategoryName");
        if (string.IsNullOrEmpty(path)) return [];

        var flags = string.Concat(
            row.Int("CatHasPurpose")     == 1 ? "p" : "",
            row.Int("CatHasNote")        == 1 ? "n" : "",
            row.Int("CatHasDescription") == 1 ? "i" : "",
            row.Int("CatHasUserManual")  == 1 ? "u" : "");

        var oid   = row.Str("CategoryOid");
        var parts = new List<string>();
        if (flags.Length > 0) parts.Add(flags);
        if (!string.IsNullOrEmpty(oid)) parts.Add($"OID: {oid}");
        var reference = parts.Count > 0 ? $"  [{string.Join("; ", parts)}]" : "";

        var lines = new List<string> { $"  {"Category".PadRight(labelWidth)}: {path}{reference}" };
        if (flags.Length > 0)
            lines.Add($"  {new string(' ', labelWidth)}  "
                + "[p] = purpose, [n] = note, [i] = description, [u] = user manual; "
                + "call get_category_details for content");
        return lines;
    }

    /// <summary>
    /// Splits a full element path into (parent, name).
    /// The parent segment includes the trailing slash, e.g. "House/GF/" and "Kitchen".
    /// Returns ("", fullname) for top-level elements.
    /// </summary>
    internal static (string parent, string name) SplitParentAndName(string fullname)
    {
        int i = fullname.LastIndexOf('/');
        return i >= 0 ? (fullname[..(i + 1)], fullname[(i + 1)..]) : ("", fullname);
    }

    /// <summary>
    /// True when the element <paramref name="ancestorOid"/> is <paramref name="row"/> itself or
    /// on its parent chain. Walks <c>PartOfElement</c> over the rows of <see cref="LoadEtree"/>.
    /// </summary>
    internal static bool IsSelfOrAncestor(Dictionary<string, Row> byOid, string ancestorOid, Row row)
    {
        var ancestorKey = FirebirdDb.OidKey(ancestorOid);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (Row? current = row; current != null;
             current = byOid.GetValueOrDefault(FirebirdDb.OidKey(current["PartOfElement"])))
        {
            var currentKey = FirebirdDb.OidKey(current["Oid"]);
            if (currentKey.Equals(ancestorKey, StringComparison.OrdinalIgnoreCase)) return true;
            if (!seen.Add(currentKey)) return false;
        }
        return false;
    }

    /// <summary>
    /// Resolves an element path: canonical paths first, long-name paths only when no canonical
    /// path matches. Returns (null, null) when nothing matches, and an error naming the
    /// candidates when the path matches several elements. <paramref name="resolveHint"/> says
    /// how to proceed when the candidates share the same canonical path.
    /// </summary>
    internal static (Row? Row, string? Error) ResolveElementPath(
        ElementPathIndex paths, string path, string role, string resolveHint)
    {
        path = NormalizePath(path);
        var matches = paths.Matches(path);
        return matches.Count switch
        {
            0 => (null, null),
            1 => (matches[0], null),
            _ => (null, AmbiguousElementPath(role, path, matches, resolveHint)),
        };
    }

    private static string AmbiguousElementPath(string role, string path, IReadOnlyList<Row> matches, string resolveHint)
    {
        var candidates = string.Join(", ", matches.Select(r => $"'{r.Str("FULLNAME")}' (OID: {FirebirdDb.Str(r["Oid"])})"));
        var distinctPaths = matches
            .Select(r => r.Str("FULLNAME"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() == matches.Count;
        var hint = distinctPaths ? "Use one of these full paths instead." : resolveHint;
        return $"Error: {role} path '{path}' is ambiguous ({matches.Count} matches): {candidates}. {hint}";
    }

    /// <summary>
    /// Resolves an element by OID or path. The OID is resolved first; a path given with it
    /// must be one of that element's own paths. Without an OID, the path must select exactly
    /// one element.
    /// </summary>
    internal static (Row? row, string canonicalFullName, string? error) ResolveElementSelector(
        Dictionary<string, Row> byOid,
        ElementPathIndex byFullName,
        string? fullname,
        string? oid,
        string pathParameter = "fullname",
        string oidParameter = "oid")
    {
        fullname = string.IsNullOrWhiteSpace(fullname) ? null : NormalizePath(fullname);
        oid = string.IsNullOrWhiteSpace(oid) ? null : oid.Trim();
        if (fullname == null && oid == null)
            return (null, "", $"Error: provide '{pathParameter}' or '{oidParameter}'.");

        if (oid != null)
        {
            if (!Guid.TryParse(oid, out var parsedOid))
                return (null, "", $"Error: '{oidParameter}' must be a valid GUID.");
            if (!byOid.TryGetValue(FirebirdDb.OidKey(parsedOid), out var oidRow))
                return (null, "", $"Error: element OID '{parsedOid:D}' not found.");
            if (fullname != null && !byFullName.IsPathOf(oidRow["Oid"], fullname))
                return (null, "", byFullName.ContainsKey(fullname)
                    ? $"Error: '{pathParameter}' and '{oidParameter}' identify different elements."
                    : $"Error: element '{fullname}' not found.");
            return (oidRow, oidRow.Str("FULLNAME"), null);
        }

        var (pathRow, pathError) = ResolveElementPath(
            byFullName, fullname!, "element", $"Pass '{oidParameter}' to select one.");
        if (pathError != null) return (null, "", pathError);
        if (pathRow == null) return (null, "", $"Error: element '{fullname}' not found.");
        return (pathRow, pathRow.Str("FULLNAME"), null);
    }

    internal static (Row? row, string? error) ResolveConnectionSelector(
        FbConnection conn,
        ElementPathIndex elementsByFullName,
        string? name,
        string? source,
        string? destination,
        string? oid)
    {
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        source = string.IsNullOrWhiteSpace(source) ? null : NormalizePath(source);
        destination = string.IsNullOrWhiteSpace(destination) ? null : NormalizePath(destination);
        oid = string.IsNullOrWhiteSpace(oid) ? null : oid.Trim();

        if (name == null && oid == null)
            return (null, "Error: provide 'name' or 'oid'.");

        if (oid != null)
        {
            if (!Guid.TryParse(oid, out var parsedOid))
                return (null, "Error: 'oid' must be a valid GUID.");

            var oidMatches = FirebirdDb.ExecuteQuery(conn, """
                SELECT "Oid", "Name", "Source", "Destination"
                FROM "Connection"
                WHERE "Oid" = ?
                """, parsedOid.ToString("D"));
            if (oidMatches.Count == 0)
                return (null, $"Error: line OID '{parsedOid:D}' not found.");

            var oidRow = oidMatches[0];
            if (name != null && !oidRow.Str("Name").Equals(name, StringComparison.OrdinalIgnoreCase))
                return (null, "Error: 'name' and 'oid' identify different lines.");
            // The OID decides; source and destination only confirm it and may be any of the
            // endpoint's own paths, even one that other elements share.
            if (source != null && !elementsByFullName.IsPathOf(oidRow["Source"], source))
                return (null, elementsByFullName.ContainsKey(source)
                    ? "Error: 'source' does not match the line identified by 'oid'."
                    : $"Error: source element '{source}' not found.");
            if (destination != null && !elementsByFullName.IsPathOf(oidRow["Destination"], destination))
                return (null, elementsByFullName.ContainsKey(destination)
                    ? "Error: 'destination' does not match the line identified by 'oid'."
                    : $"Error: destination element '{destination}' not found.");

            return (oidRow, null);
        }

        string? sourceOid = null;
        if (source != null)
        {
            var (sourceRow, sourceError) = ResolveElementPath(
                elementsByFullName, source, "source element", "Pass the line's 'oid' to select it.");
            if (sourceError != null) return (null, sourceError);
            if (sourceRow == null) return (null, $"Error: source element '{source}' not found.");
            sourceOid = sourceRow.Str("Oid");
        }

        string? destinationOid = null;
        if (destination != null)
        {
            var (destinationRow, destinationError) = ResolveElementPath(
                elementsByFullName, destination, "destination element", "Pass the line's 'oid' to select it.");
            if (destinationError != null) return (null, destinationError);
            if (destinationRow == null) return (null, $"Error: destination element '{destination}' not found.");
            destinationOid = destinationRow.Str("Oid");
        }

        var sql = """SELECT "Oid", "Name", "Source", "Destination" FROM "Connection" WHERE UPPER("Name") = UPPER(?)""";
        var args = new List<object?> { name };
        if (sourceOid != null)
        {
            sql += """ AND "Source" = ?""";
            args.Add(sourceOid);
        }
        if (destinationOid != null)
        {
            sql += """ AND "Destination" = ?""";
            args.Add(destinationOid);
        }

        var matches = FirebirdDb.ExecuteQuery(conn, sql, args.ToArray());
        if (matches.Count == 0)
            return (null, $"Error: line '{name}' not found. " +
                "Tip: provide source, destination, or oid to narrow the search.");
        if (matches.Count > 1)
            return (null, $"Error: {matches.Count} lines named '{name}' found. " +
                "Provide source, destination, or oid to narrow the search.");

        return (matches[0], null);
    }

    internal static string? ValidateExpectedVersion(int? expectedVersion)
        => expectedVersion < 0 ? "Error: 'expected_version' must be zero or greater." : null;

    internal static bool TouchCEntity(
        FbConnection conn,
        FbTransaction txn,
        string oid,
        DateTime updatedOn,
        string updatedBy,
        int? expectedVersion)
    {
        if (expectedVersion.HasValue)
        {
            return FirebirdDb.ExecuteNonQuery(conn, txn, """
                UPDATE "CEntity" SET
                    "OptimisticLockField" = COALESCE("OptimisticLockField", 0) + 1,
                    "UpdatedOn" = ?,
                    "UpdatedBy" = ?
                WHERE "Oid" = ?
                  AND COALESCE("OptimisticLockField", 0) = ?
                """, updatedOn, updatedBy, oid, expectedVersion.Value) == 1;
        }

        return FirebirdDb.ExecuteNonQuery(conn, txn, """
            UPDATE "CEntity" SET
                "OptimisticLockField" = COALESCE("OptimisticLockField", 0) + 1,
                "UpdatedOn" = ?,
                "UpdatedBy" = ?
            WHERE "Oid" = ?
            """, updatedOn, updatedBy, oid) == 1;
    }

    internal static string VersionConflict(string entityKind, int expectedVersion, string detailsTool)
        => $"Error: {entityKind} was modified since it was read (expected version {expectedVersion}). " +
           $"Call {detailsTool} again before retrying.";

    internal static bool HasExpectedVersion(
        FbConnection conn, string oid, int expectedVersion)
    {
        var rows = FirebirdDb.ExecuteQuery(conn, """
            SELECT COUNT(*) AS CNT
            FROM "CEntity"
            WHERE "Oid" = ? AND COALESCE("OptimisticLockField", 0) = ?
            """, oid, expectedVersion);
        return FirebirdDb.CountResult(rows) == 1;
    }

    /// <summary>
    /// Resolves an element path to its canonical short-name FULLNAME,
    /// accepting both short-name paths (e.g. 'House/GF') and long-name paths (e.g. 'House/Ground Floor').
    /// Returns the canonical FULLNAME on success, or null if the element is not found.
    /// </summary>
    internal static string? ResolveElementFullName(FbConnection conn, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var normalized = NormalizePath(path);
        var rows = FirebirdDb.ExecuteQuery(conn, $"""
            {SqlQueries.EtreeCte}
            SELECT FIRST 1 FULLNAME FROM ETREE
            WHERE UPPER(FULLNAME) = UPPER(?) OR UPPER(LONGNAME) = UPPER(?)
            """, normalized, normalized);
        return rows.Count > 0 ? rows[0].Str("FULLNAME") : null;
    }

    /// <summary>
    /// Resolves a category name or path to its OID.
    /// Returns (Oid, null) on success, (null, null) when not found,
    /// or (null, errorMessage) when the text matches several categories.
    /// Input with '/' is treated as a full category path (e.g. 'Electrical/Cable').
    /// Input without '/' is matched by Name or ShortName. The ambiguity error lists every
    /// candidate with its full path and OID; <paramref name="oidParameter"/> names the
    /// parameter that selects one when the full paths cannot tell them apart.
    /// </summary>
    internal static (string? Oid, string? Error) ResolveCategoryOid(
        FbConnection conn, string? category, string? oidParameter = null)
    {
        if (string.IsNullOrWhiteSpace(category)) return (null, null);
        var normalized = NormalizePath(category);
        // No stored path or name is longer; a longer parameter would fail as truncation.
        if (normalized.Length > SqlQueries.CategoryPathMaxLength) return (null, null);

        // With a slash the text is a full path; without, it is matched by Name or ShortName.
        // The explicit parameter type matters: Firebird would otherwise type the second
        // parameter like ShortName (50 characters) and reject any longer valid name.
        var rows = normalized.Contains('/')
            ? FirebirdDb.ExecuteQuery(conn, $"""
                {SqlQueries.CatCte}
                SELECT "Oid", CAT_FULLNAME FROM CAT_TREE WHERE UPPER(CAT_FULLNAME) = UPPER(?)
                """, normalized)
            : FirebirdDb.ExecuteQuery(conn, $"""
                {SqlQueries.CatCte}
                SELECT "Oid", CAT_FULLNAME FROM CAT_TREE
                WHERE UPPER("Name") = UPPER(CAST(? AS VARCHAR({SqlQueries.CategoryPathMaxLength})))
                   OR UPPER("ShortName") = UPPER(CAST(? AS VARCHAR({SqlQueries.CategoryPathMaxLength})))
                """, normalized, normalized);

        return rows.Count switch
        {
            0 => (null, null),
            1 => (rows[0].Str("Oid"), null),
            _ => (null, AmbiguousCategory(category.Trim(), rows, oidParameter)),
        };
    }

    private static string AmbiguousCategory(string text, List<Row> rows, string? oidParameter)
    {
        var candidates = string.Join(", ", rows.Select(r => $"'{r.Str("CAT_FULLNAME")}' (OID: {r.Str("Oid")})"));
        var distinctPaths = rows
            .Select(r => r.Str("CAT_FULLNAME"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count() == rows.Count;
        var hint = distinctPaths ? "Use the full path instead."
            : oidParameter != null ? $"Pass '{oidParameter}' to select one."
            : "These categories share the same full path; give one a distinct name with update_category and its oid, then retry.";
        return $"Error: category '{text}' is ambiguous ({rows.Count} matches): {candidates}. {hint}";
    }

    /// <summary>
    /// Resolves a category by OID or by name or path. The OID is resolved first; a name or
    /// path given with it must be one of that category's own lookup values (full path, name,
    /// or short name). Without an OID, the text must select exactly one category.
    /// </summary>
    internal static (string? Oid, string CanonicalFullName, string? Error) ResolveCategorySelector(
        FbConnection conn,
        string? category,
        string? oid,
        string categoryParameter = "category",
        string oidParameter = "oid")
    {
        category = string.IsNullOrWhiteSpace(category) ? null : NormalizePath(category);
        oid = string.IsNullOrWhiteSpace(oid) ? null : oid.Trim();
        if (category == null && oid == null)
            return (null, "", $"Error: provide '{categoryParameter}' or '{oidParameter}'.");

        string selectedOid;
        if (oid != null)
        {
            if (!Guid.TryParse(oid, out var parsedOid))
                return (null, "", $"Error: '{oidParameter}' must be a valid GUID.");
            selectedOid = parsedOid.ToString("D");
            var oidRows = FirebirdDb.ExecuteQuery(conn, $"""
                {SqlQueries.CatCte}
                SELECT "Oid", CAT_FULLNAME, "Name", "ShortName" FROM CAT_TREE WHERE "Oid" = ?
                """, selectedOid);
            if (oidRows.Count == 0)
                return (null, "", $"Error: category OID '{selectedOid}' not found.");
            var oidRow = oidRows[0];
            if (category != null
                && !string.Equals(oidRow.Str("CAT_FULLNAME"), category, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(oidRow.Str("Name"), category, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(oidRow.Str("ShortName"), category, StringComparison.OrdinalIgnoreCase))
            {
                var (matchOid, matchError) = ResolveCategoryOid(conn, category);
                return (null, "", matchOid == null && matchError == null
                    ? $"Error: category '{category}' not found. Call list_categories to see available categories."
                    : $"Error: '{categoryParameter}' and '{oidParameter}' identify different categories.");
            }
            return (oidRow.Str("Oid"), oidRow.Str("CAT_FULLNAME"), null);
        }

        var (resolvedOid, error) = ResolveCategoryOid(conn, category, oidParameter);
        if (error != null) return (null, "", error);
        if (resolvedOid == null)
            return (null, "", $"Error: category '{category}' not found. Call list_categories to see available categories.");
        selectedOid = resolvedOid;

        var canonicalRows = FirebirdDb.ExecuteQuery(conn, $"""
            {SqlQueries.CatCte}
            SELECT CAT_FULLNAME FROM CAT_TREE WHERE "Oid" = ?
            """, selectedOid);
        if (canonicalRows.Count == 0)
            return (null, "", $"Error: category OID '{selectedOid}' not found.");

        return (selectedOid, canonicalRows[0].Str("CAT_FULLNAME"), null);
    }

    internal sealed record CategoryResolution(HashSet<string> Oids, string? SingleMatchName);

    /// <summary>
    /// Resolves a category search term to OIDs of matching categories plus all their descendants.
    /// Priority: exact Name/ShortName match first; partial text match only as fallback.
    /// Path notation (with '/') = exact path match.
    /// Returns (null, null) if not found, (null, error) if ambiguous, (resolution, null) on success.
    /// </summary>
    internal static (CategoryResolution? Resolution, string? Error) ResolveCategoryOidsWithDescendants(FbConnection conn, string category)
    {
        category = NormalizePath(category);

        var cats = FirebirdDb.ExecuteQuery(conn, $"""
            {SqlQueries.CatCte}
            SELECT "Oid", CAT_FULLNAME, "Name", "ShortName" FROM CAT_TREE ORDER BY CAT_FULLNAME
            """);

        List<Row> matched;
        if (category.Contains('/'))
        {
            matched = cats.Where(c =>
                string.Equals(c.Str("CAT_FULLNAME"), category, StringComparison.OrdinalIgnoreCase)
            ).ToList();
        }
        else
        {
            var upper = category.ToUpperInvariant();
            matched = cats.Where(c =>
                string.Equals(c.Str("Name").ToUpperInvariant(), upper, StringComparison.Ordinal) ||
                string.Equals(c.Str("ShortName").ToUpperInvariant(), upper, StringComparison.Ordinal)
            ).ToList();

            if (matched.Count == 0)
            {
                matched = cats.Where(c =>
                    c.Str("Name").ToUpperInvariant().Contains(upper) ||
                    c.Str("ShortName").ToUpperInvariant().Contains(upper)
                ).ToList();
            }
        }

        if (matched.Count == 0) return (null, null);

        if (matched.Count > 1)
        {
            var paths = string.Join(", ", matched.Select(m => $"'{m.Str("CAT_FULLNAME")}'"));
            return (null, $"Error: category '{category.Trim()}' is ambiguous ({matched.Count} matches). " +
                          $"Use the full path instead: {paths}.");
        }

        var oids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mFn    = matched[0].Str("CAT_FULLNAME");
        var prefix = mFn + "/";
        foreach (var c in cats)
        {
            var cFn = c.Str("CAT_FULLNAME");
            if (string.Equals(cFn, mFn, StringComparison.OrdinalIgnoreCase) ||
                cFn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                oids.Add(FirebirdDb.OidKey(c["Oid"]));
        }

        return (new CategoryResolution(oids, matched[0].Str("Name")), null);
    }

    /// <summary>
    /// Resolves a status reference given by name, by <c>status_oid</c>, or by both. The OID is
    /// resolved first; a name given with it must be that status's name. A name alone must match
    /// exactly one status, otherwise the error names the candidates with their OIDs.
    /// Returns (null, null) when neither is given.
    /// </summary>
    internal static (string? Oid, string? Error) ResolveStatusReference(
        FbConnection conn, string? status, string? statusOid)
    {
        status = status?.Trim();
        statusOid = string.IsNullOrWhiteSpace(statusOid) ? null : statusOid.Trim();

        if (statusOid != null)
        {
            if (status == "CLEAR")
                return (null, "Error: status='CLEAR' cannot be combined with 'status_oid'. Pass only one of them.");
            if (!Guid.TryParse(statusOid, out var parsedOid))
                return (null, "Error: 'status_oid' must be a valid GUID.");
            var oidRows = FirebirdDb.ExecuteQuery(conn,
                """SELECT "Oid", "Name" FROM "Status" WHERE "Oid" = ?""", parsedOid.ToString("D"));
            if (oidRows.Count == 0)
                return (null, $"Error: status OID '{parsedOid:D}' not found. Call list_statuses for available statuses.");
            if (status != null && !string.Equals(oidRows[0].Str("Name"), status, StringComparison.OrdinalIgnoreCase))
                return (null, "Error: 'status' and 'status_oid' identify different statuses.");
            return (oidRows[0].Str("Oid"), null);
        }

        if (status == null) return (null, null);
        var rows = FirebirdDb.ExecuteQuery(conn,
            """SELECT "Oid" FROM "Status" WHERE UPPER("Name") = UPPER(?)""", status);
        if (rows.Count == 0)
            return (null, $"Error: status '{status}' not found. Call list_statuses for available statuses.");
        if (rows.Count > 1)
            return (null, $"Error: status '{status}' is ambiguous ({rows.Count} matches, OIDs: " +
                          $"{string.Join(", ", rows.Select(r => r.Str("Oid")))}). Pass 'status_oid' to select one.");
        return (rows[0].Str("Oid"), null);
    }

    /// <summary>
    /// Returns a non-blocking warning when an explicitly statused element is in an earlier
    /// lifecycle phase than its explicitly statused parent. A missing status on either side
    /// means "not specified" for validation and is intentionally skipped.
    /// </summary>
    internal static string? ElementParentStatusAdvisory(
        FbConnection conn, string? elementStatusOid, string? parentOid)
    {
        if (string.IsNullOrEmpty(elementStatusOid) || string.IsNullOrEmpty(parentOid))
            return null;

        var rows = FirebirdDb.ExecuteQuery(conn, """
            SELECT childStatus."Name" AS CHILD_NAME,
                   childStatus."StatusType" AS CHILD_TYPE,
                   parentStatus."Name" AS PARENT_NAME,
                   parentStatus."StatusType" AS PARENT_TYPE
            FROM "Status" childStatus
            JOIN "CEntity" parentEntity ON parentEntity."Oid" = ?
            JOIN "Status" parentStatus ON parentStatus."Oid" = parentEntity."Status"
            WHERE childStatus."Oid" = ?
              AND childStatus."StatusType" < parentStatus."StatusType"
            """, parentOid, elementStatusOid);

        if (rows.Count == 0) return null;
        var row = rows[0];
        return $"element status '{row.Str("CHILD_NAME")}' conflicts with parent status '{row.Str("PARENT_NAME")}'";
    }

    internal static int NextSortIndex(FbConnection conn, string? parentOid)
    {
        var sql = parentOid != null
            ? """SELECT COALESCE(MAX("SortIndex"), 0) AS MAXSI FROM "Element" WHERE "PartOfElement" = ?"""
            : """SELECT COALESCE(MAX("SortIndex"), 0) AS MAXSI FROM "Element" WHERE "PartOfElement" IS NULL""";

        var rows = parentOid != null
            ? FirebirdDb.ExecuteQuery(conn, sql, parentOid)
            : FirebirdDb.ExecuteQuery(conn, sql);

        return rows.Count > 0 && rows[0]["MAXSI"] is int maxSi ? maxSi + 1 : 1;
    }

    /// <summary>
    /// Ensures name and short name are unique within the same parent (siblings).
    /// Returns an error message or null if OK.
    /// excludeOid = OID of the element being edited (to exclude self from the uniqueness check).
    /// </summary>
    internal static string? CheckSiblingUniqueness(
        FbConnection conn, string name, string? shortName, string? parentOid, string? excludeOid = null)
    {
        var excludeClause = excludeOid != null ? """ AND "Oid" != ?""" : "";

        // Name must be unique within the same parent, including for top-level elements.
        string nameSql;
        List<object?> nameArgs;
        if (parentOid != null)
        {
            nameSql  = $"""SELECT COUNT(*) AS CNT FROM "Element" WHERE UPPER("Name") = UPPER(?) AND "PartOfElement" = ?{excludeClause}""";
            nameArgs = excludeOid != null
                ? new List<object?> { name, parentOid, excludeOid }
                : new List<object?> { name, parentOid };
        }
        else
        {
            nameSql  = $"""SELECT COUNT(*) AS CNT FROM "Element" WHERE UPPER("Name") = UPPER(?) AND "PartOfElement" IS NULL{excludeClause}""";
            nameArgs = excludeOid != null
                ? new List<object?> { name, excludeOid }
                : new List<object?> { name };
        }
        var nameRows  = FirebirdDb.ExecuteQuery(conn, nameSql, nameArgs.ToArray());
        if (FirebirdDb.CountResult(nameRows) > 0)
            return $"Error: a sibling element with name '{name}' already exists under the same parent.";

        // A non-empty short name must be unique within the same parent.
        if (!string.IsNullOrEmpty(shortName))
        {
            string snSql;
            List<object?> snArgs;
            if (parentOid != null)
            {
                snSql  = $"""SELECT COUNT(*) AS CNT FROM "Element" WHERE UPPER("ShortName") = UPPER(?) AND "PartOfElement" = ?{excludeClause}""";
                snArgs = excludeOid != null
                    ? new List<object?> { shortName, parentOid, excludeOid }
                    : new List<object?> { shortName, parentOid };
            }
            else
            {
                snSql  = $"""SELECT COUNT(*) AS CNT FROM "Element" WHERE UPPER("ShortName") = UPPER(?) AND "PartOfElement" IS NULL{excludeClause}""";
                snArgs = excludeOid != null
                    ? new List<object?> { shortName, excludeOid }
                    : new List<object?> { shortName };
            }
            var snRows = FirebirdDb.ExecuteQuery(conn, snSql, snArgs.ToArray());
            if (FirebirdDb.CountResult(snRows) > 0)
                return $"Error: a sibling element with short name '{shortName}' already exists under the same parent.";
        }
        return null;
    }

    /// <summary>
    /// Checks whether a document is attached to an entity (blocks deletion).
    /// Returns error message or null if OK.
    /// </summary>
    internal static string? CheckDocumentsAttached(FbConnection conn, string oid, string entityKind)
    {
        try
        {
            var rows = FirebirdDb.ExecuteQuery(conn,
                """SELECT COUNT(*) AS CNT FROM "Document" WHERE "Entity" = ?""", oid);
            var count = FirebirdDb.CountResult(rows);
            return count > 0
                ? $"Error: {entityKind} has {count} attached document(s). Remove them first."
                : null;
        }
        catch (FbException ex) when (ex.ErrorCode is 335544580 or 335544569)
        {
            // Table or column may not exist in all DB versions – skip silently
            return null;
        }
    }

    /// <summary>
    /// Collects advisory warnings for delete (non-blocking, shown as info after deletion).
    /// Returns list of advisory strings (empty = no warnings).
    /// </summary>
    internal static List<string> CollectDeleteAdvisories(
        FbConnection conn, string oid, string entityKind)
    {
        var advisories = new List<string>();

        // Warn when a description or user manual will be lost.
        try
        {
            var rows = FirebirdDb.ExecuteQuery(conn,
                """SELECT "Description", "UserManual" FROM "CEntity" WHERE "Oid" = ?""", oid);
            if (rows.Count > 0)
            {
                var desc = rows[0].Str("Description");
                var um   = rows[0].Str("UserManual");
                if (!string.IsNullOrEmpty(desc) || !string.IsNullOrEmpty(um))
                    advisories.Add($"{entityKind} had a description and/or user manual (data is lost)");
            }
        }
        catch { /* ignore */ }

        // Warn when image associations will be removed.
        // intermediate table: ImagesToCItems (FK: CItem → CItem.Oid, no CASCADE)
        try
        {
            var rows = FirebirdDb.ExecuteQuery(conn,
                """SELECT COUNT(*) AS CNT FROM "ImagesToCItems" WHERE "CItem" = ?""", oid);
            var count = FirebirdDb.CountResult(rows);
            if (count > 0)
                advisories.Add($"{count} image association(s) removed");
        }
        catch { /* skip if table does not exist in this DB version */ }

        return advisories;
    }

    /// <summary>
    /// Checks whether any text fields (description, note, purpose, user_manual) are about to be
    /// overwritten with different content. Returns advisory strings with a preview of the old content.
    /// Only reports fields where: old value was non-empty, new value is provided, new value != CLEAR,
    /// and new value differs from old value.
    /// </summary>
    internal static List<string> CollectOverwriteAdvisories(
        FbConnection conn, string oid,
        string? description = null, string? note = null,
        string? purpose = null, string? userManual = null)
    {
        var advisories = new List<string>();

        bool anyUpdate = IsTextUpdate(description) || IsTextUpdate(note)
                      || IsTextUpdate(purpose)     || IsTextUpdate(userManual);
        if (!anyUpdate) return advisories;

        var rows = FirebirdDb.ExecuteQuery(conn,
            """SELECT "Description", "Note", "Purpose", "UserManual" FROM "CEntity" WHERE "Oid" = ?""", oid);
        if (rows.Count == 0) return advisories;

        var old = rows[0];
        CheckOverwrite(advisories, "description",  old.Str("Description"), description);
        CheckOverwrite(advisories, "note",          old.Str("Note"),        note);
        CheckOverwrite(advisories, "purpose",       old.Str("Purpose"),     purpose);
        CheckOverwrite(advisories, "user_manual",   old.Str("UserManual"),  userManual);

        return advisories;
    }

    private static bool IsTextUpdate(string? value) => value != null && value != "CLEAR";

    private static void CheckOverwrite(List<string> advisories, string fieldName, string oldValue, string? newValue)
    {
        if (newValue == null || newValue == "CLEAR") return;
        if (string.IsNullOrEmpty(oldValue)) return;
        if (string.Equals(oldValue, newValue.Trim(), StringComparison.Ordinal)) return;

        var preview = oldValue.Replace("\r", "").Replace("\n", " \\n ");
        if (preview.Length > 80) preview = preview[..80] + "...";
        advisories.Add($"'{fieldName}' was overwritten (previous: {oldValue.Length} chars, started with: \"{preview}\")");
    }

    /// <summary>
    /// Ensures the combination of name, category, source, and destination is unique.
    /// Returns error message or null if OK.
    /// excludeOid = OID of the connection being updated (to exclude self).
    /// </summary>
    internal static string? CheckConnectionCombinationUniqueness(
        FbConnection conn, string name, string categoryOid, string srcOid, string dstOid,
        string? excludeOid = null)
    {
        var excludeClause = excludeOid != null ? """ AND c."Oid" != ?""" : "";
        var args = new List<object?> { name, categoryOid, srcOid, dstOid };
        if (excludeOid != null) args.Add(excludeOid);

        var rows = FirebirdDb.ExecuteQuery(conn, $"""
            SELECT COUNT(*) AS CNT
            FROM "Connection" c
            JOIN "CItem" ci ON ci."Oid" = c."Oid"
            WHERE UPPER(c."Name") = UPPER(?)
              AND ci."Category" = ?
              AND c."Source"      = ?
              AND c."Destination" = ?{excludeClause}
            """, args.ToArray());

        return FirebirdDb.CountResult(rows) > 0
            ? "Error: a line with the same name, category, source, and destination already exists."
            : null;
    }

    /// <summary>
    /// Returns an info note if another connection with the same source, destination, and category already exists.
    /// Returns empty string if none.
    /// </summary>
    internal static string ConnectionSameSrcDstCategoryHint(
        FbConnection conn, string srcOid, string dstOid, string categoryOid, string? excludeOid = null)
    {
        var excludeClause = excludeOid != null ? """ AND c."Oid" != ?""" : "";
        var args = new List<object?> { srcOid, dstOid, categoryOid };
        if (excludeOid != null) args.Add(excludeOid);

        try
        {
            var rows = FirebirdDb.ExecuteQuery(conn, $"""
                SELECT COUNT(*) AS CNT
                FROM "Connection" c
                JOIN "CItem" ci ON ci."Oid" = c."Oid"
                WHERE c."Source"      = ?
                  AND c."Destination" = ?
                  AND ci."Category"   = ?{excludeClause}
                """, args.ToArray());
            var count = FirebirdDb.CountResult(rows);
            return count > 0
                ? $"\n  Note: {count} other line(s) with the same source, destination, and category already exist."
                : "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// Returns a warning when another connection uses the same name. The desktop model treats
    /// this as a warning independently of the blocking name/category/source/destination rule.
    /// </summary>
    internal static string ConnectionSameNameAdvisory(
        FbConnection conn, string name, string? excludeOid = null)
    {
        var excludeClause = excludeOid != null ? """ AND "Oid" != ?""" : "";
        var args = excludeOid != null
            ? new object?[] { name, excludeOid }
            : new object?[] { name };
        var rows = FirebirdDb.ExecuteQuery(conn,
            $"""SELECT COUNT(*) AS CNT FROM "Connection" WHERE UPPER("Name") = UPPER(?){excludeClause}""",
            args);
        var count = FirebirdDb.CountResult(rows);
        return count > 0
            ? $"\n  Advisory: {count} other line(s) with the same name already exist."
            : "";
    }
}
