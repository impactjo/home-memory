using System.ComponentModel;
using ModelContextProtocol.Server;
using HomeMemory.MCP.Db;

namespace HomeMemory.MCP.Tools;

[McpServerToolType]
public static class CategoryTools
{

    // ── Shared Helper ─────────────────────────────────────────────────────────

    private static List<Row> LoadCatTree(FbConnection conn)
    {
        var sql = $"""
            {SqlQueries.CatCte}
            SELECT ct."Oid", ct.CAT_FULLNAME, ct."Name", ct."ShortName",
                   ct.CAT_DEPTH, ct."IsAreaCategory", ct."ParentCategory",
                   CHAR_LENGTH(ct.CAT_FULLNAME) AS PATH_LEN,
                   CHAR_LENGTH(ct."Name") AS NAME_LEN,
                   CHAR_LENGTH(NULLIF(TRIM(ct."ShortName"), '')) AS SHORT_LEN,
                   COUNT(e."Oid")    AS ELEM_COUNT,
                   COUNT(conn."Oid") AS CONN_COUNT,
                   COUNT(pt."Oid")   AS PT_COUNT,
                   COUNT(ci."Oid")   AS CI_COUNT,
                   ce."Purpose", ce."Note", ce."Description", ce."UserManual"
            FROM CAT_TREE ct
            LEFT JOIN "CItem"      ci   ON ci."Category" = ct."Oid"
            LEFT JOIN "Element"    e    ON e."Oid"    = ci."Oid"
            LEFT JOIN "Connection" conn ON conn."Oid" = ci."Oid"
            LEFT JOIN "PartType"   pt   ON pt."Oid"  = ci."Oid"
            LEFT JOIN "CEntity"    ce   ON ce."Oid"  = ct."Oid"
            GROUP BY ct."Oid", ct.CAT_FULLNAME, ct."Name", ct."ShortName",
                     ct.CAT_DEPTH, ct."IsAreaCategory", ct."ParentCategory",
                     ce."Purpose", ce."Note", ce."Description", ce."UserManual"
            ORDER BY ct.CAT_FULLNAME
            """;
        return FirebirdDb.ExecuteQuery(conn, sql);
    }

    /// <summary>
    /// Length of the longest category path after renaming or moving <paramref name="oid"/>:
    /// its own new path plus the unchanged suffix of its deepest descendant.
    /// <paramref name="segmentLength"/> is the length of its new path segment, which follows
    /// the rule of <see cref="SqlQueries.CatCteBody"/> (trimmed short name, else name).
    /// Stored paths are measured by their PATH_LEN column, not by the path text, because
    /// reading drops trailing spaces that the tree query keeps.
    /// </summary>
    private static int LongestPathAfterChange(
        List<Row> allCats,
        string oid,
        string? newParentOid,
        int segmentLength)
    {
        var newPathLength = segmentLength;
        if (newParentOid != null)
            newPathLength += StoredPathLength(allCats, newParentOid) + 1;
        var currentPathLength = StoredPathLength(allCats, oid);

        var childrenByParent = allCats.ToLookup(
            r => FirebirdDb.OidKey(r["ParentCategory"]),
            StringComparer.OrdinalIgnoreCase);
        var deepestSuffix = 0;
        var pending = new Stack<string>([FirebirdDb.OidKey(oid)]);
        while (pending.Count > 0)
        {
            foreach (var child in childrenByParent[pending.Pop()])
            {
                deepestSuffix = Math.Max(deepestSuffix, Convert.ToInt32(child["PATH_LEN"]) - currentPathLength);
                pending.Push(FirebirdDb.OidKey(child["Oid"]));
            }
        }
        return newPathLength + deepestSuffix;
    }

    /// <summary>True when <paramref name="ancestorOid"/> is on the parent chain of <paramref name="category"/>.</summary>
    private static bool IsAncestor(List<Row> allCats, string ancestorOid, Row category)
    {
        var byOid = allCats.ToDictionary(r => FirebirdDb.OidKey(r["Oid"]), StringComparer.OrdinalIgnoreCase);
        var ancestorKey = FirebirdDb.OidKey(ancestorOid);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var parentKey = FirebirdDb.OidKey(category["ParentCategory"]);
             parentKey.Length > 0 && seen.Add(parentKey) && byOid.TryGetValue(parentKey, out var parent);
             parentKey = FirebirdDb.OidKey(parent["ParentCategory"]))
        {
            if (parentKey.Equals(ancestorKey, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static int StoredPathLength(List<Row> allCats, string oid)
    {
        var key = FirebirdDb.OidKey(oid);
        return Convert.ToInt32(allCats
            .First(r => FirebirdDb.OidKey(r["Oid"]).Equals(key, StringComparison.OrdinalIgnoreCase))
            ["PATH_LEN"]);
    }

    private static string CategoryPathLengthError(string subject, int length) =>
        $"Error: {subject} exceeds maximum length of {SqlQueries.CategoryPathMaxLength} characters (got {length}). " +
        "Use a shorter name or short_name, or a less deeply nested parent.";

    /// <summary>
    /// Rolls up the direct per-category counts from <see cref="LoadCatTree"/> over each category's
    /// subtree (self + descendant categories), keyed by <see cref="FirebirdDb.OidKey"/>. Because every
    /// item has exactly one category, a subtree sum involves no double counting. These totals match
    /// what get_by_category (elements) and get_lines (lines) return for the category, since
    /// both resolve descendant categories too.
    /// </summary>
    private static Dictionary<string, (long elem, long conn, long pt, long other)> ComputeCategoryRollups(List<Row> rows)
    {
        var direct   = new Dictionary<string, (long elem, long conn, long pt, long other)>(StringComparer.OrdinalIgnoreCase);
        var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var allKeys  = new List<string>(rows.Count);
        foreach (var r in rows)
        {
            var oid = FirebirdDb.OidKey(r["Oid"]);
            allKeys.Add(oid);
            long e  = r.Long("ELEM_COUNT");
            long c  = r.Long("CONN_COUNT");
            long pt = r.Long("PT_COUNT");
            long ci = r.Long("CI_COUNT");
            direct[oid] = (e, c, pt, ci - e - c - pt);
            var parent = r.GetValueOrDefault("ParentCategory");
            if (parent is not null and not DBNull)
            {
                var pk = FirebirdDb.OidKey(parent);
                if (!children.TryGetValue(pk, out var list)) children[pk] = list = new();
                list.Add(oid);
            }
        }

        var totals = new Dictionary<string, (long elem, long conn, long pt, long other)>(StringComparer.OrdinalIgnoreCase);
        (long elem, long conn, long pt, long other) Build(string node)
        {
            if (totals.TryGetValue(node, out var cached)) return cached;
            var sum = direct.GetValueOrDefault(node);
            totals[node] = sum; // store before recursion so malformed cyclic data terminates
            if (children.TryGetValue(node, out var kids))
                foreach (var k in kids)
                {
                    var ck = Build(k);
                    sum = (sum.elem + ck.elem, sum.conn + ck.conn, sum.pt + ck.pt, sum.other + ck.other);
                }
            totals[node] = sum;
            return sum;
        }
        foreach (var k in allKeys) Build(k);
        return totals;
    }

    // ── Tools ─────────────────────────────────────────────────────────────────

    [McpServerTool(Name = "list_categories", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Lists all object categories with item counts (elements, lines, part types, and other items, shown when non-zero). " +
        "Counts cover the category and its subcategories, matching what get_by_category and get_lines return; " +
        "when a count includes both direct and subcategory items, the directly-classified share is also shown as '; N direct'. " +
        "Categories classify both elements (physical items: equipment, furniture, fixtures) " +
        "and lines such as pipes, cables, and ducts. " +
        "IMPORTANT: Call this before create_element or create_line to pick the right category. " +
        "If no suitable category exists, use create_category first. " +
        "Primary area categories (Building, Floor, Room, ...) are marked with [primary area]. " +
        "When a category has a short name, its path segment uses that short name " +
        "(e.g. short name 'PV' → path 'PV', not 'Photovoltaics'). " +
        "The exact path to use in update_category and delete_category is shown as [path: ...] " +
        "next to each category that has a short name.")]
    public static string ListCategories()
    {
        try
        {
            using var conn = FirebirdDb.OpenConnection();
            var rows = LoadCatTree(conn);
            var rollups = ComputeCategoryRollups(rows);

            var lines = new List<string> { "Object categories:\n" };
            foreach (var r in rows)
            {
                int depth  = r.Int("CAT_DEPTH");
                var indent = new string(' ', depth * 2);
                var icon   = depth > 0 ? "+-" : "-";
                var name   = r.Str("Name");
                var sn     = r.Str("ShortName");
                var label  = !string.IsNullOrEmpty(sn) && sn != name ? $"{name} ({sn})" : name;
                bool isPrimaryArea = FirebirdDb.IsTrue(r.GetValueOrDefault("IsAreaCategory"));
                // Counts cover the whole subtree (category + subcategories), matching what
                // get_by_category / get_lines return. When a parent also has items of its own,
                // the directly-classified share is appended so the headline never understates a parent.
                long de  = r.Long("ELEM_COUNT");
                long dc  = r.Long("CONN_COUNT");
                long dpt = r.Long("PT_COUNT");
                long dci = r.Long("CI_COUNT");
                long dot = dci - de - dc - dpt;
                var t = rollups[FirebirdDb.OidKey(r["Oid"])];
                var parts = new List<string>();
                if (t.elem  > 0) parts.Add($"{t.elem} elem.");
                if (t.conn  > 0) parts.Add($"{t.conn} conn.");
                if (t.pt    > 0) parts.Add($"{t.pt} part type{(t.pt == 1 ? "" : "s")}");
                if (t.other > 0) parts.Add($"{t.other} other");
                // "direct" qualifier only for buckets genuinely split (some here, more below).
                var directParts = new List<string>();
                if (de  > 0 && de  < t.elem)  directParts.Add($"{de} elem.");
                if (dc  > 0 && dc  < t.conn)  directParts.Add($"{dc} conn.");
                if (dpt > 0 && dpt < t.pt)    directParts.Add($"{dpt} part type{(dpt == 1 ? "" : "s")}");
                if (dot > 0 && dot < t.other) directParts.Add($"{dot} other");
                var directStr = directParts.Count > 0 ? $"; {string.Join(", ", directParts)} direct" : "";
                var countStr = parts.Count > 0 ? $"  ({string.Join(", ", parts)}{directStr})" : "";
                var flagParts = new List<string>();
                if (!string.IsNullOrEmpty(r.Str("Purpose")))     flagParts.Add("p");
                if (!string.IsNullOrEmpty(r.Str("Note")))        flagParts.Add("n");
                if (!string.IsNullOrEmpty(r.Str("Description"))) flagParts.Add("i");
                if (!string.IsNullOrEmpty(r.Str("UserManual")))  flagParts.Add("u");
                var flags = flagParts.Count > 0 ? $"  [{string.Join("", flagParts)}]" : "";
                var areaFlag = isPrimaryArea ? "  [primary area]" : "";
                // Show explicit path when ShortName changes the path segment (prevents copy-paste errors)
                var catFullname = r.Str("CAT_FULLNAME");
                var pathHint = !string.IsNullOrEmpty(sn) && sn != name
                    ? $"  [path: {catFullname}]"
                    : "";
                lines.Add($"  {indent}{icon} {label}{areaFlag}{pathHint}{countStr}{flags}");
            }
            lines.Add("\n  [p] = purpose, [n] = note, [i] = description, [u] = user manual — call get_category_details for content");
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    [McpServerTool(Name = "get_by_category", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "All elements of an object category/trade, grouped by location. " +
        "Examples: get_by_category('Socket') → all sockets in the building; " +
        "get_by_category('Lighting', under='House/GF') → all lights on the ground floor. " +
        "Category name: exact Name/ShortName match wins; partial text only as fallback when no exact match exists. " +
        "If the search term matches multiple categories, an error lists all full paths — use a full path (with '/') to disambiguate. " +
        "With '/' the full category path must match exactly (e.g. 'Electrical/Cable'). " +
        "Available categories: list_categories. " +
        "Elements with status Planned or Removed are marked with their status name.")]
    public static string GetByCategory(
        [Description("Category name or partial text, e.g. 'Socket', 'Pipe', 'Network'.")] string category,
        [Description("Spatial filter: only elements below this path, e.g. 'House/GF'.")] string under = "")
    {
        category = category.Trim().TrimEnd('/');
        under    = under.Trim().TrimEnd('/');

        if (string.IsNullOrEmpty(category))
            return "Error: 'category' is required (e.g. 'Socket'). Call list_categories for available categories.";

        try
        {
            using var conn = FirebirdDb.OpenConnection();

            var (resolution, resolveError) = QueryHelpers.ResolveCategoryOidsWithDescendants(conn, category);
            if (resolveError is not null) return resolveError;
            if (resolution is null)
                return $"Error: category '{category}' not found. Call list_categories for available categories.";

            var includedOids = resolution.Oids;

            var paramList = new List<object?>();
            var underClause = "";
            if (!string.IsNullOrEmpty(under))
            {
                var resolvedUnder = QueryHelpers.ResolveElementFullName(conn, under);
                if (resolvedUnder is null)
                    return $"Error: element '{under}' not found. Call get_structure_overview or find_element to find the correct path.";

                underClause = "AND UPPER(et.FULLNAME) LIKE UPPER(?) ESCAPE '\\'";
                paramList.Add(FirebirdDb.EscapeLike(resolvedUnder) + "/%");
            }

            var allRows = FirebirdDb.ExecuteQuery(conn, $"""
                {SqlQueries.EtreeCte}
                SELECT et.FULLNAME, et."Name", et."Position",
                       cat."Name" AS CATNAME, ci."Category" AS CAT_OID,
                       s."Name" AS STATUSNAME, s."StatusType" AS STATUSTYPE
                FROM ETREE et
                JOIN "CItem"    ci  ON ci."Oid"  = et."Oid"
                JOIN "Category" cat ON cat."Oid" = ci."Category"
                LEFT JOIN "CEntity" ce ON ce."Oid" = et."Oid"
                LEFT JOIN "Status"  s  ON s."Oid"  = ce."Status"
                WHERE 1=1 {underClause}
                ORDER BY et.FULLNAME
                """, paramList.ToArray());

            var rows = allRows
                .Where(r => includedOids.Contains(FirebirdDb.OidKey(r.GetValueOrDefault("CAT_OID"))))
                .ToList();

            var scope = !string.IsNullOrEmpty(under) ? $" under '{under}'" : "";
            if (rows.Count == 0)
                return $"No elements of category '{category}'{scope} found.\nTip: call list_categories for available categories.";

            var catLabel = resolution.SingleMatchName ?? $"'{category}'";
            bool multiCat = includedOids.Count > 1;
            var lines = new List<string> { $"{catLabel} elements{scope} ({rows.Count}):\n" };

            string? currentParent = null;
            foreach (var row in rows)
            {
                var fullname          = row.Str("FULLNAME");
                var (parent, name)    = QueryHelpers.SplitParentAndName(fullname);

                if (parent != currentParent)
                {
                    lines.Add(!string.IsNullOrEmpty(parent) ? $"  {parent}" : "");
                    currentParent = parent;
                }

                var indent  = !string.IsNullOrEmpty(parent) ? "    " : "  ";
                var pos     = row.Str("Position");
                var catHint = multiCat ? $" [{row.Str("CATNAME")}]" : "";
                var posHint = !string.IsNullOrEmpty(pos) ? $"  [{pos}]" : "";
                var st      = row.GetValueOrDefault("STATUSTYPE");
                var stHint  = st is not null and not DBNull && Convert.ToInt32(st) is 1 or 2
                    ? $"  {{{row.Str("STATUSNAME")}}}"
                    : "";
                lines.Add($"{indent}{name}{catHint}{posHint}{stHint}");
            }
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    // ── Tool: get_category_details ────────────────────────────────────────────

    [McpServerTool(Name = "get_category_details", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Full details of a single object category: path, parent, primary area flag, " +
        "direct and subtree item counts (elements, lines, part types, other; subtree spans subcategories at any depth), " +
        "purpose, note, description, and user manual. " +
        "Identify by full path (e.g. 'Electrical/Cable'), unambiguous name/short name, or stable OID. " +
        "update_category requires calling this first before modifying purpose, note, description, or user_manual. " +
        "Returns OID, version, creation metadata and, when available, last-update metadata; records imported from external tools may lack audit data.")]
    public static string GetCategoryDetails(
        [Description("Full category path (e.g. 'Electrical/Cable'), name, or short name. Optional when oid is provided.")] string category = "",
        [Description("Stable category OID returned by create_category or this tool. Optional when category is provided.")] string? oid = null)
    {
        category = category?.Trim() ?? "";

        try
        {
            using var conn = FirebirdDb.OpenConnection();

            var selection = QueryHelpers.ResolveCategorySelector(conn, category, oid);
            if (selection.Error != null) return selection.Error;
            var catOid = selection.Oid!;

            var rows = FirebirdDb.ExecuteQuery(conn, $"""
                {SqlQueries.CatCte}
                SELECT c."Oid", ct.CAT_FULLNAME, c."Name", c."ShortName",
                       c."IsAreaCategory", c."ParentCategory",
                       ce."Purpose", ce."Note", ce."Description", ce."UserManual",
                       ce."OptimisticLockField", ce."CreatedOn", ce."CreatedBy", ce."UpdatedOn", ce."UpdatedBy"
                FROM "Category" c
                JOIN CAT_TREE ct ON ct."Oid" = c."Oid"
                LEFT JOIN "CEntity" ce ON ce."Oid" = c."Oid"
                WHERE c."Oid" = ?
                """, catOid);

            if (rows.Count == 0)
                return $"Error: category '{category}' not found.";

            var r = rows[0];
            var fullPath = r.Str("CAT_FULLNAME");
            var name     = r.Str("Name");
            var sn       = r.Str("ShortName");
            var isArea   = FirebirdDb.IsTrue(r.GetValueOrDefault("IsAreaCategory"));

            string? parentPath = null;
            var parentOidObj = r.GetValueOrDefault("ParentCategory");
            if (parentOidObj is not null and not DBNull)
            {
                var parentRows = FirebirdDb.ExecuteQuery(conn, $"""
                    {SqlQueries.CatCte}
                    SELECT CAT_FULLNAME FROM CAT_TREE WHERE "Oid" = ?
                    """, parentOidObj);
                if (parentRows.Count > 0) parentPath = parentRows[0].Str("CAT_FULLNAME");
            }

            var usageRows = FirebirdDb.ExecuteQuery(conn, """
                SELECT
                    COUNT(e."Oid")  AS ELEM_COUNT,
                    COUNT(cn."Oid") AS CONN_COUNT,
                    COUNT(pt."Oid") AS PT_COUNT,
                    COUNT(ci."Oid") AS CI_COUNT
                FROM "CItem" ci
                LEFT JOIN "Element"    e  ON e."Oid"  = ci."Oid"
                LEFT JOIN "Connection" cn ON cn."Oid" = ci."Oid"
                LEFT JOIN "PartType"   pt ON pt."Oid" = ci."Oid"
                WHERE ci."Category" = ?
                """, catOid);
            var elemCount  = usageRows[0].Long("ELEM_COUNT");
            var connCount  = usageRows[0].Long("CONN_COUNT");
            var ptCount    = usageRows[0].Long("PT_COUNT");
            var ciCount    = usageRows[0].Long("CI_COUNT");
            var otherCount = ciCount - elemCount - connCount - ptCount;

            // Descendant categories (whole subtree, excluding self). The subtree usage below spans all
            // of them, not just direct children, so the suffix must count descendants — otherwise a
            // Parent -> Child -> Grandchild tree would total the grandchild yet say "1 child category".
            var descRows = FirebirdDb.ExecuteQuery(conn, """
                WITH RECURSIVE SUBCAT AS (
                    SELECT "Oid" FROM "Category" WHERE "Oid" = ?
                    UNION ALL
                    SELECT c."Oid" FROM "Category" c JOIN SUBCAT s ON c."ParentCategory" = s."Oid"
                )
                SELECT COUNT(*) - 1 AS CNT FROM SUBCAT
                """, catOid);
            var descendantCount = FirebirdDb.CountResult(descRows);

            // Subtree usage: this category plus all descendant categories — matches what
            // get_by_category / get_lines return (both resolve descendants).
            var subtreeRows = FirebirdDb.ExecuteQuery(conn, """
                WITH RECURSIVE SUBCAT AS (
                    SELECT "Oid" FROM "Category" WHERE "Oid" = ?
                    UNION ALL
                    SELECT c."Oid" FROM "Category" c JOIN SUBCAT s ON c."ParentCategory" = s."Oid"
                )
                SELECT
                    COUNT(e."Oid")  AS ELEM_COUNT,
                    COUNT(cn."Oid") AS CONN_COUNT,
                    COUNT(pt."Oid") AS PT_COUNT,
                    COUNT(ci."Oid") AS CI_COUNT
                FROM SUBCAT
                JOIN "CItem" ci ON ci."Category" = SUBCAT."Oid"
                LEFT JOIN "Element"    e  ON e."Oid"  = ci."Oid"
                LEFT JOIN "Connection" cn ON cn."Oid" = ci."Oid"
                LEFT JOIN "PartType"   pt ON pt."Oid" = ci."Oid"
                """, catOid);
            var subElem  = subtreeRows[0].Long("ELEM_COUNT");
            var subConn  = subtreeRows[0].Long("CONN_COUNT");
            var subPt    = subtreeRows[0].Long("PT_COUNT");
            var subCi    = subtreeRows[0].Long("CI_COUNT");
            var subOther = subCi - subElem - subConn - subPt;

            var lines = new List<string> { $"Category: {fullPath}\n" };
            lines.Add($"  OID              : {r.Str("Oid")}");
            lines.Add($"  Version          : {r.Int("OptimisticLockField")}");
            lines.Add($"  Name             : {name}");
            if (!string.IsNullOrEmpty(sn) && sn != name)
                lines.Add($"  Short name       : {sn}");
            lines.Add($"  Parent           : {parentPath ?? "(top-level)"}");
            lines.Add($"  Primary area     : {(isArea ? "yes" : "no")}");

            static string UsageParts(long el, long cn, long p, long ot)
            {
                var parts = new List<string>();
                if (el > 0) parts.Add($"{el} element{(el == 1 ? "" : "s")}");
                if (cn > 0) parts.Add($"{cn} line{(cn == 1 ? "" : "s")}");
                if (p  > 0) parts.Add($"{p} part type{(p == 1 ? "" : "s")}");
                if (ot > 0) parts.Add($"{ot} other");
                return parts.Count > 0 ? string.Join(", ", parts) : "none";
            }
            lines.Add($"  Direct usage     : {UsageParts(elemCount, connCount, ptCount, otherCount)}");
            var subtreeSuffix = descendantCount > 0
                ? $"  (across {descendantCount} subcategor{(descendantCount == 1 ? "y" : "ies")})"
                : "";
            lines.Add($"  Subtree usage    : {UsageParts(subElem, subConn, subPt, subOther)}{subtreeSuffix}");

            if (!string.IsNullOrEmpty(r.Str("Purpose")))
                lines.Add($"  Purpose          : {r.Str("Purpose")}");
            if (!string.IsNullOrEmpty(r.Str("Note")))
                lines.Add($"  Note             : {r.Str("Note")}");
            if (!string.IsNullOrEmpty(r.Str("Description")))
                lines.Add($"  Description      : {r.Str("Description")}");
            if (!string.IsNullOrEmpty(r.Str("UserManual")))
                lines.Add($"  User manual      : {r.Str("UserManual")}");

            lines.AddRange(QueryHelpers.FormatAuditLines(r, 17));

            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    // ── Tool: update_category ─────────────────────────────────────────────────

    [McpServerTool(Name = "update_category", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Updates an existing object category: rename, change short name, description, primary area flag, or move to a different parent. " +
        "Identify the category by current path/name or stable OID. " +
        "Optional: new_name, new_short_name (CLEAR to remove), purpose (CLEAR to remove), note (CLEAR to remove), " +
        "description (CLEAR to remove), user_manual (CLEAR to remove), " +
        "is_primary_area ('true' or 'false'), new_parent or new_parent_oid; use CLEAR for new_parent to move to top-level. " +
        "At least one optional field must be provided. " +
        "Pass expected_version from get_category_details to prevent overwriting concurrent changes. " +
        "IMPORTANT: ALWAYS call get_category_details before updating purpose, note, description, or user_manual. " +
        "If the field already has content, inform the user and ask whether to replace or extend. " +
        "Field choice: short temporary to-do -> note (single line, 200 chars); permanent technical info -> description (multiline, 4000 chars); end-user/documentation guide -> user_manual (multiline, 4000 chars). " +
        "Forbidden characters in name/short_name: $*[{}]|\\<>?\"/;: and tab. " +
        "Note: renaming/moving a category automatically updates the full path of all subcategories " +
        "(FullName is computed dynamically – no stored paths need to be migrated).")]
    public static string UpdateCategory(
        [Description("Current full path, name, or short name of the category. Optional when oid is provided.")] string category = "",
        [Description("New name (optional).")] string? new_name = null,
        [Description("New short name (optional). Use 'CLEAR' to remove.")] string? new_short_name = null,
        [Description("Intended use / explanation of what this category is for ('CLEAR' to remove). Only fill with information the user explicitly provided.")] string? purpose = null,
        [Description("Short temporary planning note ('CLEAR' to remove). For permanent technical info use description instead.")] string? note = null,
        [Description("Permanent technical info about this category itself, e.g. trade scope, conventions, references (optional, multiline, 4000 chars). Category-level only – not for individual items in this category. Use 'CLEAR' to remove. Write distinct topics as separate paragraphs rather than one dense block of text.")] string? description = null,
        [Description("Documentation guide for this category, e.g. 'how to document items of this trade' ('CLEAR' to remove). Write distinct topics as separate paragraphs rather than one dense block of text.")] string? user_manual = null,
        [Description("Set to true to mark as a primary area, false to unmark. Primary areas are the main location containers shown in the default structure overview (e.g. Building, Floor, Room, Garage, Outdoor Area); surface/detail zones like Wall Area or Ceiling Area are not primary areas.")] bool? is_primary_area = null,
        [Description("New parent category path or unambiguous name. Use CLEAR to move to top-level. Optional when new_parent_oid is provided.")] string? new_parent = null,
        [Description("Stable OID of the category to update. Optional when category is provided. When both are supplied, they must identify the same category.")] string? oid = null,
        [Description("Stable OID of the new parent category. Optional when new_parent is provided. When both are supplied, they must identify the same category.")] string? new_parent_oid = null,
        [Description("Version returned by get_category_details. When supplied, the update fails if the category changed meanwhile.")] int? expected_version = null)
    {
        category = category?.Trim() ?? "";
        var versionError = QueryHelpers.ValidateExpectedVersion(expected_version);
        if (versionError != null) return versionError;

        if (new_name == null && new_short_name == null && purpose == null && note == null
            && description == null && user_manual == null
            && is_primary_area == null && new_parent == null && new_parent_oid == null)
            return "Error: provide at least one of new_name, new_short_name, purpose, note, description, user_manual, is_primary_area, new_parent, new_parent_oid.";

        // Validate new_name
        if (new_name != null)
        {
            new_name = Validate.NormalizeSingleline(new_name)?.Trim();
            if (string.IsNullOrEmpty(new_name))
                return "Error: 'new_name' cannot be empty.";
            if (Validate.InvalidChars.IsMatch(new_name))
                return "Error: new_name contains invalid characters ($*[{}]|\\<>?\"/;: or tab).";
        }

        // Validate new_short_name
        new_short_name = Validate.NormalizeClear(new_short_name);
        if (new_short_name != null && new_short_name != "CLEAR")
        {
            new_short_name = Validate.NormalizeSingleline(new_short_name)!.Trim();
            if (string.IsNullOrEmpty(new_short_name))
                return "Error: 'new_short_name' cannot be empty – use 'CLEAR' to remove it.";
            if (Validate.InvalidChars.IsMatch(new_short_name))
                return "Error: new_short_name contains invalid characters ($*[{}]|\\<>?\"/;: or tab).";
        }

        purpose     = Validate.NormalizeClear(purpose);
        note        = Validate.NormalizeClear(note);
        description = Validate.NormalizeClear(description);
        user_manual = Validate.NormalizeClear(user_manual);
        new_parent  = Validate.NormalizeClear(new_parent);
        bool clearParent = new_parent == "CLEAR";
        if (clearParent && !string.IsNullOrWhiteSpace(new_parent_oid))
            return "Error: 'new_parent' cannot be CLEAR when 'new_parent_oid' is provided.";

        purpose     = Validate.NormalizeSingleline(purpose);
        note        = Validate.NormalizeSingleline(note);
        description = Validate.NormalizeMultiline(description);
        user_manual = Validate.NormalizeMultiline(user_manual);

        // Field length validation
        var lenErr = Validate.Length(new_name, "new_name", 100)
                  ?? Validate.Length(new_short_name != "CLEAR" ? new_short_name : null, "new_short_name", 50)
                  ?? Validate.Length(purpose     is not null and not "CLEAR" ? purpose.Trim()     : null, "purpose", 200)
                  ?? Validate.Length(note        is not null and not "CLEAR" ? note.Trim()        : null, "note", 200, "For permanent or longer information, use description instead.")
                  ?? Validate.Length(description is not null and not "CLEAR" ? description.Trim() : null, "description", 4000)
                  ?? Validate.Length(user_manual is not null and not "CLEAR" ? user_manual.Trim() : null, "user_manual", 4000);
        if (lenErr != null) return lenErr;

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn  = FirebirdDb.OpenConnection();
            var allCats     = LoadCatTree(conn);

            var selection = QueryHelpers.ResolveCategorySelector(conn, category, oid);
            if (selection.Error != null) return selection.Error;
            var selectedOid = selection.Oid!;
            var catRow = allCats.Single(r => FirebirdDb.OidKey(r["Oid"]).Equals(
                FirebirdDb.OidKey(selectedOid), StringComparison.OrdinalIgnoreCase));

            oid             = catRow.Str("Oid");
            var canonicalCategory = catRow.Str("CAT_FULLNAME");
            category        = canonicalCategory;
            var currentName = catRow.Str("Name");
            var currentSN   = catRow.Str("ShortName");

            // Load current ParentCategory OID from DB
            var parentRows      = FirebirdDb.ExecuteQuery(conn,
                """SELECT "ParentCategory" FROM "Category" WHERE "Oid" = ?""", oid);
            var currentParentStr = parentRows.Count > 0
                ? parentRows[0].Str("ParentCategory")
                : null;
            var currentParentOid = string.IsNullOrEmpty(currentParentStr) ? null : currentParentStr;

            // Determine effective values
            var effectiveName = new_name ?? currentName;

            string? effectiveSN;
            if (new_short_name == "CLEAR")
                effectiveSN = null;
            else if (new_short_name != null)
                effectiveSN = new_short_name;
            else
                effectiveSN = string.IsNullOrEmpty(currentSN) ? null : currentSN;

            // Determine effective parent OID
            string? effectiveParentOid;
            if (clearParent)
            {
                effectiveParentOid = null;
            }
            else if (new_parent != null || !string.IsNullOrWhiteSpace(new_parent_oid))
            {
                var parentSelection = QueryHelpers.ResolveCategorySelector(
                    conn, new_parent, new_parent_oid, "new_parent", "new_parent_oid");
                if (parentSelection.Error != null)
                    return parentSelection.Error;
                var newParentRow = allCats.Single(r => FirebirdDb.OidKey(r["Oid"]).Equals(
                    FirebirdDb.OidKey(parentSelection.Oid), StringComparison.OrdinalIgnoreCase));
                new_parent = parentSelection.CanonicalFullName;

                // Circular reference check by ancestry, so a second category with the same
                // path cannot be mistaken for this one.
                if (FirebirdDb.OidKey(newParentRow["Oid"]).Equals(FirebirdDb.OidKey(oid), StringComparison.OrdinalIgnoreCase))
                    return "Error: a category cannot be its own parent.";
                if (IsAncestor(allCats, oid, newParentRow))
                    return "Error: circular reference – the new parent is a descendant of this category.";

                effectiveParentOid = newParentRow.Str("Oid");
            }
            else
            {
                effectiveParentOid = currentParentOid;
            }

            // Uniqueness is checked only for values this update changes, so an existing
            // duplicate does not block unrelated edits. A move changes the siblings, so every
            // check applies in the target branch.
            var nameChanges    = new_name != null;
            var shortChanges   = new_short_name != null;
            var parentChanges  = !FirebirdDb.OidKey(effectiveParentOid).Equals(
                FirebirdDb.OidKey(currentParentOid), StringComparison.OrdinalIgnoreCase);
            var segmentChanges = parentChanges || shortChanges || (nameChanges && string.IsNullOrEmpty(effectiveSN));

            // Check Name + effectiveParent uniqueness (excluding self)
            if (nameChanges || parentChanges)
            {
                var nameCheckSql = effectiveParentOid != null
                    ? """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("Name") = UPPER(?) AND "ParentCategory" = ? AND "Oid" <> ?"""
                    : """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("Name") = UPPER(?) AND "ParentCategory" IS NULL AND "Oid" <> ?""";
                var nameArgs = effectiveParentOid != null
                    ? new object?[] { effectiveName, effectiveParentOid, oid }
                    : new object?[] { effectiveName, oid };
                var nameRows = FirebirdDb.ExecuteQuery(conn, nameCheckSql, nameArgs);
                if (FirebirdDb.CountResult(nameRows) > 0)
                    return $"Error: a category named '{effectiveName}' already exists under the same parent.";
            }

            // Check ShortName + effectiveParent uniqueness (if non-null, excluding self)
            if ((shortChanges || parentChanges) && !string.IsNullOrEmpty(effectiveSN))
            {
                var snCheckSql = effectiveParentOid != null
                    ? """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("ShortName") = UPPER(?) AND "ParentCategory" = ? AND "Oid" <> ?"""
                    : """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("ShortName") = UPPER(?) AND "ParentCategory" IS NULL AND "Oid" <> ?""";
                var snArgs = effectiveParentOid != null
                    ? new object?[] { effectiveSN, effectiveParentOid, oid }
                    : new object?[] { effectiveSN, oid };
                var snRows = FirebirdDb.ExecuteQuery(conn, snCheckSql, snArgs);
                if (FirebirdDb.CountResult(snRows) > 0)
                    return $"Error: a category with short name '{effectiveSN}' already exists under the same parent.";
            }

            // Check effective path segment uniqueness (cross-collision: Name vs sibling ShortName and vice versa).
            // CAT_FULLNAME uses COALESCE(NULLIF(TRIM(ShortName),''), Name) as the path segment.
            // The Name and ShortName checks above are field-isolated; this catches the cross-field case.
            var effectiveSegment = string.IsNullOrEmpty(effectiveSN) ? effectiveName : effectiveSN;
            if (segmentChanges)
            {
                var segCheckSql = effectiveParentOid != null
                    ? """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER(COALESCE(NULLIF(TRIM("ShortName"),''), "Name")) = UPPER(?) AND "ParentCategory" = ? AND "Oid" <> ?"""
                    : """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER(COALESCE(NULLIF(TRIM("ShortName"),''), "Name")) = UPPER(?) AND "ParentCategory" IS NULL AND "Oid" <> ?""";
                var segArgs = effectiveParentOid != null
                    ? new object?[] { effectiveSegment, effectiveParentOid, oid }
                    : new object?[] { effectiveSegment, oid };
                var segRows = FirebirdDb.ExecuteQuery(conn, segCheckSql, segArgs);
                if (FirebirdDb.CountResult(segRows) > 0)
                    return $"Error: another category with path segment '{effectiveSegment}' already exists under the same parent (would create a duplicate category path).";
            }

            // A rename, short-name change, or move changes the path of every descendant too.
            // Values this update leaves alone keep their stored length, trailing spaces included.
            if (nameChanges || shortChanges || parentChanges)
            {
                var nameLength = new_name?.Length ?? Convert.ToInt32(catRow["NAME_LEN"]);
                int? shortLength = new_short_name == "CLEAR" ? null
                    : new_short_name != null ? new_short_name.Length
                    : catRow["SHORT_LEN"] is null ? null : Convert.ToInt32(catRow["SHORT_LEN"]);
                var longestPath = LongestPathAfterChange(
                    allCats, oid, effectiveParentOid, shortLength ?? nameLength);
                if (longestPath > SqlQueries.CategoryPathMaxLength)
                    return CategoryPathLengthError(
                        "the longest resulting category path (this category or a subcategory)", longestPath);
            }

            var overwriteAdvisories = QueryHelpers.CollectOverwriteAdvisories(
                conn, oid, description, note, purpose, user_manual);

            var now = DateTime.UtcNow;
            var newIsArea = is_primary_area;
            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                if (!QueryHelpers.TouchCEntity(conn, txn, oid, now, "HomeMemory", expected_version))
                    return expected_version.HasValue
                        ? QueryHelpers.VersionConflict("category", expected_version.Value, "get_category_details")
                        : "Error: category no longer exists.";

                // Only changed columns are written, so a stored name or short name stays
                // verbatim, trailing spaces included, unless this update replaces it.
                var sets = new List<string>();
                var args = new List<object?>();
                if (nameChanges)   { sets.Add("\"Name\" = ?");           args.Add(new_name); }
                if (shortChanges)  { sets.Add("\"ShortName\" = ?");      args.Add((object?)effectiveSN ?? DBNull.Value); }
                if (parentChanges) { sets.Add("\"ParentCategory\" = ?"); args.Add((object?)effectiveParentOid ?? DBNull.Value); }
                if (sets.Count > 0)
                {
                    args.Add(oid);
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        $"UPDATE \"Category\" SET {string.Join(", ", sets)} WHERE \"Oid\" = ?", args.ToArray());
                }

                QueryHelpers.SetCEntityField(conn, txn, oid, "Purpose",     purpose);
                QueryHelpers.SetCEntityField(conn, txn, oid, "Note",        note);
                QueryHelpers.SetCEntityField(conn, txn, oid, "Description", description);
                QueryHelpers.SetCEntityField(conn, txn, oid, "UserManual",  user_manual);

                if (newIsArea.HasValue)
                {
                    FirebirdDb.ExecuteNonQuery(conn, txn, """
                        UPDATE "Category"
                        SET "IsAreaCategory" = ?
                        WHERE "Oid" = ?
                        """,
                        newIsArea.Value,
                        oid);
                }

                var changes = new List<string>();
                if (new_name != null)       changes.Add($"name → '{effectiveName}'");
                if (new_short_name != null) changes.Add(new_short_name == "CLEAR" ? "short_name → (removed)" : $"short_name → '{effectiveSN}'");
                if (purpose != null)        changes.Add(purpose == "CLEAR" ? "purpose → (removed)" : "purpose updated");
                if (note != null)           changes.Add(note == "CLEAR" ? "note → (removed)" : "note updated");
                if (description != null)    changes.Add(description == "CLEAR" ? "description → (removed)" : "description updated");
                if (user_manual != null)    changes.Add(user_manual == "CLEAR" ? "user_manual → (removed)" : "user_manual updated");
                if (newIsArea.HasValue)     changes.Add($"is_primary_area → {newIsArea.Value.ToString().ToLower()}");
                if (clearParent || new_parent != null || new_parent_oid != null)
                    changes.Add(effectiveParentOid == null ? "parent → (top-level)" : $"parent → '{new_parent}'");

                var result = $"✓ Category '{canonicalCategory}' updated: {string.Join(", ", changes)}.";
                foreach (var adv in overwriteAdvisories)
                    result += $"\n  Advisory: {adv}.";
                return result;
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to update category: {ex.Message}";
        }
    }

    // ── Tool: create_category ──────────────────────────────────────────────────

    [McpServerTool(Name = "create_category", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Creates a new object category. Use this when no suitable category exists for a new element or line. " +
        "Required: name. Optional: parent (full category path, e.g. 'Electrical'), " +
        "short_name, purpose, note, description, user_manual, " +
        "is_primary_area (default false – primary areas are the main location containers " +
        "shown in the default structure overview, like Building/Floor/Room, not trades or surface zones). " +
        "Field choice: short temporary to-do -> note (single line, 200 chars); permanent technical info -> description (multiline, 4000 chars); documentation guide for this category -> user_manual (multiline, 4000 chars). " +
        "Forbidden characters in name/short_name: $*[{}]|\\<>?\"/;: and tab. " +
        "After creating, use the returned category path in create_element or create_line.")]
    public static string CreateCategory(
        [Description("Category name, e.g. 'Pool Technology' or 'Solar'")] string name,
        [Description("Full path of the parent category, e.g. 'Heating' or 'Electrical/Low-Voltage'. Empty = top-level.")] string? parent = null,
        [Description("Short name (optional), used as path segment, e.g. 'Pool'")] string? short_name = null,
        [Description("Intended use / explanation of what this category is for (optional). Only fill with information the user explicitly provided.")] string? purpose = null,
        [Description("Short temporary planning note (optional). For permanent technical info use description instead. Only fill with information the user explicitly provided.")] string? note = null,
        [Description("Permanent technical info about this category itself, e.g. trade scope, conventions, references (optional, multiline, 4000 chars). Category-level only – not for individual items in this category. Only fill with information the user explicitly provided. Write distinct topics as separate paragraphs rather than one dense block of text.")] string? description = null,
        [Description("Documentation guide for this category, e.g. 'how to document items of this trade' (optional). Only fill with information the user explicitly provided. Write distinct topics as separate paragraphs rather than one dense block of text.")] string? user_manual = null,
        [Description("Set to true for primary area categories (Building, Floor, Room, Garage, Outdoor Area) shown in the default structure overview. Omit or set to false (default) for trade/device categories or surface/detail zones (Wall Area, Ceiling Area).")] bool? is_primary_area = null)
    {
        name = Validate.NormalizeSingleline(name)?.Trim() ?? "";
        if (string.IsNullOrEmpty(name))
            return "Error: 'name' is required.";
        if (Validate.InvalidChars.IsMatch(name))
            return "Error: name contains invalid characters ($*[{}]|\\<>?\"/;: or tab).";

        short_name = string.IsNullOrWhiteSpace(short_name) ? null : Validate.NormalizeSingleline(short_name)?.Trim();
        if (short_name != null && Validate.InvalidChars.IsMatch(short_name))
            return "Error: short_name contains invalid characters ($*[{}]|\\<>?\"/;: or tab).";

        purpose     = Validate.NormalizeSingleline(purpose);
        note        = Validate.NormalizeSingleline(note);
        description = Validate.NormalizeMultiline(description);
        user_manual = Validate.NormalizeMultiline(user_manual);

        // Field length validation
        var lenErr = Validate.Length(name, "name", 100)
                  ?? Validate.Length(short_name, "short_name", 50)
                  ?? Validate.Length(purpose?.Trim(), "purpose", 200)
                  ?? Validate.Length(note?.Trim(), "note", 200, "For permanent or longer information, use description instead.")
                  ?? Validate.Length(description?.Trim(), "description", 4000)
                  ?? Validate.Length(user_manual?.Trim(), "user_manual", 4000);
        if (lenErr != null) return lenErr;

        var isArea = is_primary_area ?? false;

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn = FirebirdDb.OpenConnection();

            // Load all categories to resolve parent and check uniqueness
            var allCats = LoadCatTree(conn);
            var byFullName = allCats.ToLookup(r => r.Str("CAT_FULLNAME"), StringComparer.OrdinalIgnoreCase);

            // Resolve parent category
            string? parentOid      = null;
            string? parentFullName = null;
            if (!string.IsNullOrWhiteSpace(parent))
            {
                parent = QueryHelpers.NormalizePath(parent);
                var parentRows = byFullName[parent].ToList();
                if (parentRows.Count == 0)
                    return $"Error: parent category '{parent}' not found. Call list_categories to see available categories.";
                if (parentRows.Count > 1)
                    return $"Error: parent category path '{parent}' is ambiguous ({parentRows.Count} matches, OIDs: " +
                           $"{string.Join(", ", parentRows.Select(r => r.Str("Oid")))}). Create the category without " +
                           "a parent and move it there with update_category and new_parent_oid.";
                var parentRow  = parentRows[0];
                parentOid      = parentRow.Str("Oid");
                parentFullName = parent;
            }

            // Compute new full name and check uniqueness
            var segment     = string.IsNullOrEmpty(short_name) ? name : short_name;
            var newFullName = parentFullName != null ? $"{parentFullName}/{segment}" : segment;
            if (byFullName.Contains(newFullName))
                return $"Error: a category with full name '{newFullName}' already exists.";
            var newPathLength = (parentOid == null ? 0 : StoredPathLength(allCats, parentOid) + 1) + segment.Length;
            if (newPathLength > SqlQueries.CategoryPathMaxLength)
                return CategoryPathLengthError("the resulting category path", newPathLength);

            // Check name uniqueness within the parent category.
            var nameCheckSql = parentOid != null
                ? """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("Name") = UPPER(?) AND "ParentCategory" = ?"""
                : """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("Name") = UPPER(?) AND "ParentCategory" IS NULL""";
            var nameArgs = parentOid != null
                ? new object?[] { name, parentOid }
                : new object?[] { name };
            var nameRows = FirebirdDb.ExecuteQuery(conn, nameCheckSql, nameArgs);
            if (FirebirdDb.CountResult(nameRows) > 0)
                return $"Error: a category named '{name}' already exists under the same parent.";

            // Check ShortName + ParentCategory uniqueness (skip if empty)
            if (!string.IsNullOrEmpty(short_name))
            {
                var snCheckSql = parentOid != null
                    ? """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("ShortName") = UPPER(?) AND "ParentCategory" = ?"""
                    : """SELECT COUNT(*) AS CNT FROM "Category" WHERE UPPER("ShortName") = UPPER(?) AND "ParentCategory" IS NULL""";
                var snArgs = parentOid != null
                    ? new object?[] { short_name, parentOid }
                    : new object?[] { short_name };
                var snRows = FirebirdDb.ExecuteQuery(conn, snCheckSql, snArgs);
                if (FirebirdDb.CountResult(snRows) > 0)
                    return $"Error: a category with short name '{short_name}' already exists under the same parent.";
            }

            var oid = Guid.NewGuid().ToString("D");
            var now = DateTime.UtcNow;

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                // CEntity: base row (no CItem/Part for categories)
                FirebirdDb.ExecuteNonQuery(conn, txn, """
                    INSERT INTO "CEntity" ("Oid", "OptimisticLockField", "ObjectType", "CreatedOn", "CreatedBy",
                                          "Purpose", "Note", "Description", "UserManual")
                    VALUES (?, 0, ?, ?, ?, ?, ?, ?, ?)
                    """,
                    oid, XPObjectTypes.Category, now, "HomeMemory",
                    (object?)purpose?.Trim()     ?? DBNull.Value,
                    (object?)note?.Trim()        ?? DBNull.Value,
                    (object?)description?.Trim() ?? DBNull.Value,
                    (object?)user_manual?.Trim() ?? DBNull.Value);

                // Category: the actual category row
                FirebirdDb.ExecuteNonQuery(conn, txn, """
                    INSERT INTO "Category" ("Oid", "Name", "ShortName", "IsAreaCategory", "ParentCategory")
                    VALUES (?, ?, ?, ?, ?)
                    """,
                    oid, name,
                    (object?)short_name ?? DBNull.Value,
                    isArea,
                    (object?)parentOid  ?? DBNull.Value);

                return $"✓ Category '{newFullName}' created (OID: {oid}).";
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to create category: {ex.Message}";
        }
    }

    // ── Tool: delete_category ──────────────────────────────────────────────────

    [McpServerTool(Name = "delete_category", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Permanently deletes an empty, unused category. " +
        "Identify by full path, unambiguous name/short name, or stable OID. Pass expected_version from get_category_details to prevent deleting a concurrently changed category. " +
        "Blocked if: (1) documents are attached to the category, remove them first; " +
        "(2) the category has child categories, ask the user how to handle them first; " +
        "(3) any element, line, or part type references this category, ask the user how to handle them first " +
        "(use get_by_category for elements, get_lines for lines; part type references are not directly discoverable via MCP). " +
        "When deletion fails for any of these reasons, treat it as a stop signal: report the blocked scope and ask for explicit confirmation before taking further steps. " +
        "Warning: any purpose, note, description, or user manual stored on the category will be lost. " +
        "If the full path is not known, call list_categories first. " +
        "Note: pre-seeded categories should rarely be deleted; consider update_category to rename instead.")]
    public static string DeleteCategory(
        [Description("Full path, name, or short name of the category. Optional when oid is provided.")] string category = "",
        [Description("Stable category OID. Optional when category is provided. When both are supplied, they must identify the same category.")] string? oid = null,
        [Description("Version returned by get_category_details. When supplied, deletion fails if the category changed meanwhile.")] int? expected_version = null)
    {
        category = category?.Trim() ?? "";
        var versionError = QueryHelpers.ValidateExpectedVersion(expected_version);
        if (versionError != null) return versionError;

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn  = FirebirdDb.OpenConnection();
            var selection = QueryHelpers.ResolveCategorySelector(conn, category, oid);
            if (selection.Error != null) return selection.Error;
            oid = selection.Oid!;
            category = selection.CanonicalFullName;

            var docError = QueryHelpers.CheckDocumentsAttached(conn, oid, "category");
            if (docError != null) return docError;

            // Blocking check 1: child categories
            var childRows  = FirebirdDb.ExecuteQuery(conn,
                """SELECT COUNT(*) AS CNT FROM "Category" WHERE "ParentCategory" = ?""", oid);
            var childCount = FirebirdDb.CountResult(childRows);
            if (childCount > 0)
                return $"Error: category '{category}' has {childCount} child categor{(childCount == 1 ? "y" : "ies")}. " +
                       "Delete or move child categories first.";

            // Blocking check 2: CItem references, split by subclass (Element/Connection/PartType + other)
            var usageRows = FirebirdDb.ExecuteQuery(conn, """
                SELECT
                    COUNT(e."Oid")  AS ELEM_COUNT,
                    COUNT(cn."Oid") AS CONN_COUNT,
                    COUNT(pt."Oid") AS PT_COUNT,
                    COUNT(ci."Oid") AS CI_COUNT
                FROM "CItem" ci
                LEFT JOIN "Element"    e  ON e."Oid"  = ci."Oid"
                LEFT JOIN "Connection" cn ON cn."Oid" = ci."Oid"
                LEFT JOIN "PartType"   pt ON pt."Oid" = ci."Oid"
                WHERE ci."Category" = ?
                """, oid);
            var elemCount  = usageRows[0].Long("ELEM_COUNT");
            var connCount  = usageRows[0].Long("CONN_COUNT");
            var ptCount    = usageRows[0].Long("PT_COUNT");
            var ciCount    = usageRows[0].Long("CI_COUNT");
            var otherCount = ciCount - elemCount - connCount - ptCount;

            if (ciCount > 0)
            {
                var parts = new List<string>();
                if (elemCount  > 0) parts.Add($"{elemCount} element{(elemCount == 1 ? "" : "s")}");
                if (connCount  > 0) parts.Add($"{connCount} line{(connCount == 1 ? "" : "s")}");
                if (ptCount    > 0) parts.Add($"{ptCount} part type{(ptCount == 1 ? "" : "s")}");
                if (otherCount > 0) parts.Add($"{otherCount} other item{(otherCount == 1 ? "" : "s")}");
                var breakdown = string.Join(", ", parts);

                var hints = new List<string>();
                if (elemCount  > 0) hints.Add($"call get_by_category('{category}') to locate the elements");
                if (connCount  > 0) hints.Add($"call get_lines(category='{category}') to locate the lines");
                if (ptCount    > 0) hints.Add("part type references cannot be discovered via MCP tools directly");
                if (otherCount > 0) hints.Add("other referenced items are not currently manageable via MCP");

                return $"Error: category '{category}' is used by {ciCount} item{(ciCount == 1 ? "" : "s")} ({breakdown}). " +
                       "Reassign or delete them first. " +
                       string.Join("; ", hints) + ".";
            }

            var advisories = QueryHelpers.CollectDeleteAdvisories(conn, oid, "category");

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                if (!QueryHelpers.TouchCEntity(
                        conn, txn, oid, DateTime.UtcNow, "HomeMemory", expected_version))
                    return expected_version.HasValue
                        ? QueryHelpers.VersionConflict("category", expected_version.Value, "get_category_details")
                        : "Error: category no longer exists.";

                // Delete Category row first (FK to CEntity.Oid), then the CEntity base row
                FirebirdDb.ExecuteNonQuery(conn, txn,
                    """DELETE FROM "Category" WHERE "Oid" = ?""", oid);
                FirebirdDb.ExecuteNonQuery(conn, txn,
                    """DELETE FROM "CEntity" WHERE "Oid" = ?""", oid);

                var result = $"✓ Category '{category}' deleted.";
                if (advisories.Count > 0)
                    result += $"\n  Advisory: {string.Join("; ", advisories)}.";
                return result;
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to delete category: {ex.Message}";
        }
    }
}
