using System.ComponentModel;
using System.Text;
using ModelContextProtocol.Server;
using HomeMemory.MCP.Db;

namespace HomeMemory.MCP.Tools;

[McpServerToolType]
public static class ConnectionTools
{
    private const string EndpointHint =
        "Give one of them a distinct name or short name with update_element and its oid, then retry.";


    [McpServerTool(Name = "get_lines", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "All lines of a category, grouped by source element. " +
        "A line is a physical run such as a pipe, cable, duct, or conduit from one element to another. " +
        "It has a source element, a destination element, an optional route description, and an optional length. " +
        "Examples: get_lines('Pipe') returns all pipelines; " +
        "get_lines('Cable', under='House/GF') returns all cables on the ground floor. " +
        "Without category: all lines under 'under'. " +
        "Category: partial name (e.g. 'Cable'), full path (e.g. 'Electrical/Cable'), or short name – includes all subcategories. " +
        "If the exact category name is uncertain, use searchTerm first – " +
        "results show the category of each match, which you can then pass as the category parameter. " +
        "searchTerm filters by line name (partial, case-insensitive) – " +
        "use this to find lines by keyword, e.g. searchTerm='conduit' or searchTerm='leerrohr'. " +
        "With searchAllFields=true, searchTerm also matches Route, Purpose, Note, Description, and UserManual – " +
        "useful when a keyword appears in a field other than the line name. " +
        "With status: filter by status type name (Existing / Planned / Removed – language-independent) " +
        "or by status name (exact match first, partial match as fallback). " +
        "'Existing' also includes lines with no status set, since most existing things carry no explicit status. " +
        "Returns up to 100 lines; refine with category, under, searchTerm, or status for complete results. " +
        "Lines with status Planned or Removed are marked with their status name. " +
        "Note: conduit/cable endpoints may also be documented as elements – " +
        "combine with find_element(searchTerm) for a complete picture.")]
    public static string GetConnections(
        [Description("Line category: exact name or short name (e.g. 'Cable'), full path with '/' (e.g. 'Electrical/Cable'). Partial match as fallback; if ambiguous, an error lists full paths. Includes all subcategories.")] string category = "",
        [Description("Spatial filter: lines whose source or destination is under this path.")] string under = "",
        [Description("Filter by line name (partial match, case-insensitive), e.g. 'conduit' or 'leerrohr'.")] string searchTerm = "",
        [Description("Also search in Route, Purpose, Note, Description, and UserManual. Default: false (name only).")] bool? searchAllFields = null,
        [Description("Filter by status type name (Existing / Planned / Removed) or status name. 'Existing' also includes lines with no status set. Call list_statuses for options.")] string status = "")
    {
        category   = category.Trim();
        under      = under.Trim().TrimEnd('/');
        searchTerm = searchTerm.Trim();
        status     = status.Trim();

        if (string.IsNullOrEmpty(category) && string.IsNullOrEmpty(under) && string.IsNullOrEmpty(searchTerm) && string.IsNullOrEmpty(status))
            return "Error: provide at least one of category, searchTerm, under, or status.";

        try
        {
            using var conn = FirebirdDb.OpenConnection();

            var allElements = FirebirdDb.ExecuteQuery(conn,
                $"{SqlQueries.EtreeCte} SELECT \"Oid\", FULLNAME FROM ETREE");
            var oidToFn = allElements.ToDictionary(
                r => FirebirdDb.OidKey(r["Oid"]),
                r => r.Str("FULLNAME"),
                StringComparer.OrdinalIgnoreCase);

            HashSet<string>? catOids = null;
            if (!string.IsNullOrEmpty(category))
            {
                var (catResolution, catError) = QueryHelpers.ResolveCategoryOidsWithDescendants(conn, category);
                if (catError is not null) return catError;
                catOids = catResolution?.Oids;
                if (catOids is null)
                    return $"Error: category '{category}' not found. Call list_categories for available category names.";
            }

            var detailsSelect = searchAllFields == true
                ? """, ce."Purpose", ce."Note", ce."Description", ce."UserManual" """
                : "";
            var sql = new StringBuilder($"""
                SELECT c."Name", c."Source", c."Destination", c."Route", c."Length",
                       cat."Name" AS CATNAME, ci."Category" AS CAT_OID,
                       s."Name" AS STATUSNAME, s."StatusType" AS STATUSTYPE{detailsSelect}
                FROM "Connection" c
                JOIN "CItem"    ci  ON ci."Oid"  = c."Oid"
                JOIN "Category" cat ON cat."Oid" = ci."Category"
                LEFT JOIN "CEntity" ce ON ce."Oid" = c."Oid"
                LEFT JOIN "Status"  s  ON s."Oid"  = ce."Status"
                WHERE 1=1
                """);
            var paramList = new List<object?>();
            if (!string.IsNullOrEmpty(searchTerm))
            {
                var term = $"%{FirebirdDb.EscapeLike(searchTerm.ToUpperInvariant())}%";
                if (searchAllFields == true)
                {
                    sql.Append(" AND (UPPER(c.\"Name\") LIKE ? ESCAPE '\\'" +
                               " OR UPPER(c.\"Route\") LIKE ? ESCAPE '\\'" +
                               " OR UPPER(ce.\"Purpose\") LIKE ? ESCAPE '\\'" +
                               " OR UPPER(ce.\"Note\") LIKE ? ESCAPE '\\'" +
                               " OR UPPER(ce.\"Description\") LIKE ? ESCAPE '\\'" +
                               " OR UPPER(ce.\"UserManual\") LIKE ? ESCAPE '\\')");
                    paramList.Add(term); paramList.Add(term);
                    paramList.Add(term); paramList.Add(term);
                    paramList.Add(term); paramList.Add(term);
                }
                else
                {
                    sql.Append(" AND UPPER(c.\"Name\") LIKE ? ESCAPE '\\'");
                    paramList.Add(term);
                }
            }
            if (!string.IsNullOrEmpty(status))
            {
                // Priority: 1) English type keywords, 2) exact status name, 3) LIKE fallback. Mirrors find_element.
                int? statusTypeFilter = status.ToLowerInvariant() switch
                {
                    "existing"                    => 0,
                    "planned"                     => 1,
                    "removed" or "decommissioned" => 2,
                    _                             => (int?)null
                };
                if (statusTypeFilter.HasValue)
                {
                    // "Existing" (type 0) also matches connections with no status set: a missing status
                    // is the normal case for things that simply exist (ce."Status" IS NULL via LEFT JOIN).
                    // Planned/Removed still require an explicit status.
                    sql.Append(statusTypeFilter.Value == 0
                        ? " AND (ce.\"Status\" IS NULL OR s.\"StatusType\" = ?)"
                        : " AND s.\"StatusType\" = ?");
                    paramList.Add(statusTypeFilter.Value);
                }
                else
                {
                    var exactCount = FirebirdDb.CountResult(
                        FirebirdDb.ExecuteQuery(conn,
                            """SELECT COUNT(*) AS CNT FROM "Status" WHERE UPPER("Name") = UPPER(?)""",
                            status));
                    if (exactCount > 0)
                    {
                        sql.Append(" AND UPPER(s.\"Name\") = UPPER(?)");
                        paramList.Add(status);
                    }
                    else
                    {
                        sql.Append(" AND UPPER(s.\"Name\") LIKE UPPER(?) ESCAPE '\\'");
                        paramList.Add($"%{FirebirdDb.EscapeLike(status.ToUpperInvariant())}%");
                    }
                }
            }
            sql.Append(" ORDER BY c.\"Source\", c.\"Name\"");

            var fetched = FirebirdDb.ExecuteQuery(conn, sql.ToString(), paramList.ToArray());
            var raw = catOids is not null
                ? fetched.Where(r => catOids.Contains(FirebirdDb.OidKey(r.GetValueOrDefault("CAT_OID")))).ToList()
                : fetched;

            if (!string.IsNullOrEmpty(under))
            {
                var resolved = QueryHelpers.ResolveElementFullName(conn, under);
                if (resolved is null)
                    return $"Error: element '{under}' not found. Call get_structure_overview or find_element to find the correct path.";
                under = resolved;
            }

            var prefix = !string.IsNullOrEmpty(under) ? under.TrimEnd('/') + "/" : "";
            var results = new List<(Row row, string srcFn, string dstFn)>();
            foreach (var r in raw)
            {
                var srcFn = oidToFn.GetValueOrDefault(FirebirdDb.OidKey(r.GetValueOrDefault("Source")), "");
                var dstFn = oidToFn.GetValueOrDefault(FirebirdDb.OidKey(r.GetValueOrDefault("Destination")), "");
                if (!string.IsNullOrEmpty(under) &&
                    !string.Equals(srcFn, under, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(dstFn, under, StringComparison.OrdinalIgnoreCase) &&
                    !srcFn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                    !dstFn.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                results.Add((r, srcFn, dstFn));
            }

            // Sort by source first, then name. Concatenating srcFn + name would interleave
            // sources whose paths are prefixes of one another (e.g. "Office" vs "Office2"),
            // which then prints the same source header more than once.
            results.Sort((a, b) =>
            {
                var bySrc = string.Compare(a.srcFn, b.srcFn, StringComparison.OrdinalIgnoreCase);
                return bySrc != 0
                    ? bySrc
                    : string.Compare(a.row.Str("Name"), b.row.Str("Name"), StringComparison.OrdinalIgnoreCase);
            });

            var totalCount = results.Count;
            var truncated = totalCount > 100;
            if (truncated) results = results.Take(100).ToList();

            var scope   = !string.IsNullOrEmpty(under)      ? $" under '{under}'"        : "";
            var catLbl  = !string.IsNullOrEmpty(category)   ? $"'{category}'"            : "all categories";
            var termLbl = !string.IsNullOrEmpty(searchTerm)
                ? (searchAllFields == true ? $" ~'{searchTerm}'" : $" name~'{searchTerm}'")
                : "";
            var stLbl   = !string.IsNullOrEmpty(status) ? $" with status '{status}'" : "";

            if (results.Count == 0)
            {
                var tip = !string.IsNullOrEmpty(category) ? " Tip: call list_categories for available category names." : "";
                return $"No lines found for {catLbl}{termLbl}{stLbl}{scope}.{tip}";
            }

            var lines = new List<string> { $"Lines {catLbl}{termLbl}{stLbl}{scope} ({results.Count}{(truncated ? $" of {totalCount}" : "")}):\n" };

            string? currentSrc = null;
            foreach (var (r, srcFn, dstFn) in results)
            {
                if (srcFn != currentSrc)
                {
                    var (srcParent, srcName) = QueryHelpers.SplitParentAndName(srcFn);
                    lines.Add($"\n  {srcParent}{srcName}:");
                    currentSrc = srcFn;
                }

                var dst    = !string.IsNullOrEmpty(dstFn) ? dstFn : r.Str("Destination");
                var name   = r.Str("Name");
                var length = r.GetValueOrDefault("Length");
                var route  = r.Str("Route");
                var detail = (length is not null and not DBNull) ? $"  ({length} m)" : "";
                var st     = r.GetValueOrDefault("STATUSTYPE");
                var stHint = st is not null and not DBNull && Convert.ToInt32(st) is 1 or 2
                    ? $"  {{{r.Str("STATUSNAME")}}}"
                    : "";
                lines.Add($"    --> {dst}  [{name}]{detail}{stHint}");
                if (!string.IsNullOrEmpty(route))
                    lines.Add($"        Route: {route}");

                if (searchAllFields == true && !string.IsNullOrEmpty(searchTerm))
                {
                    var termUp = searchTerm.ToUpperInvariant();
                    if (!name.ToUpperInvariant().Contains(termUp))
                    {
                        // Route is already shown above — skip it for the hint, show only non-visible fields
                        var matchField =
                            r.Str("Purpose").ToUpperInvariant().Contains(termUp)     ? ("Purpose",     r.Str("Purpose"))     :
                            r.Str("Note").ToUpperInvariant().Contains(termUp)        ? ("Note",        r.Str("Note"))        :
                            r.Str("Description").ToUpperInvariant().Contains(termUp) ? ("Description", r.Str("Description")) :
                            r.Str("UserManual").ToUpperInvariant().Contains(termUp)  ? ("UserManual",  r.Str("UserManual"))  :
                            default;
                        if (matchField != default)
                        {
                            var snippet = matchField.Item2.Length > 80
                                ? matchField.Item2[..80].TrimEnd() + "…"
                                : matchField.Item2;
                            lines.Add($"        ↳ {matchField.Item1}: {snippet}");
                        }
                    }
                }
            }
            if (truncated)
                lines.Add($"\n(Showing first 100 of {totalCount} lines. Narrow with category, under, searchTerm, or status.)");
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    // ── Tool: get_line_details ───────────────────────────────────────────────

    [McpServerTool(Name = "get_line_details", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Full details of a single line: category, status, source, destination, route, length, " +
        "purpose, note, description, and user manual. " +
        "Identify by name or stable OID. Source and destination can narrow or verify the selection. " +
        "update_line requires calling this first before modifying description, note, purpose, or user_manual. " +
        "Returns the stable OID, version, creation metadata and, when available, last-update metadata; records imported from external tools may lack audit data.")]
    public static string GetConnectionDetails(
        [Description("Line name to look up. Optional when oid is provided.")] string name = "",
        [Description("Full path of the source element – narrows search if name is ambiguous (optional)")] string? source = null,
        [Description("Full path of the destination element – narrows search if name is ambiguous (optional)")] string? destination = null,
        [Description("Stable line OID returned by create_line or this tool. Optional when name is provided.")] string? oid = null)
    {
        name = name?.Trim() ?? "";
        source = string.IsNullOrWhiteSpace(source) ? null : QueryHelpers.NormalizePath(source);
        destination = string.IsNullOrWhiteSpace(destination) ? null : QueryHelpers.NormalizePath(destination);

        try
        {
            using var conn = FirebirdDb.OpenConnection();

            var (allElements, _, byFullName) = QueryHelpers.LoadEtree(conn);
            var oidToFn = allElements.ToDictionary(
                r => FirebirdDb.OidKey(r["Oid"]),
                r => r.Str("FULLNAME"),
                StringComparer.OrdinalIgnoreCase);

            var resolution = QueryHelpers.ResolveConnectionSelector(
                conn, byFullName, name, source, destination, oid);
            if (resolution.error != null) return resolution.error;
            var selected = resolution.row!;
            var targetOid = selected.Str("Oid");
            name = selected.Str("Name");

            var detail = FirebirdDb.ExecuteQuery(conn, $"""
                {SqlQueries.CatCte}
                SELECT c."Oid", c."Name", c."Source", c."Destination", c."Route", c."Length",
                       ce."Purpose", ce."Note", ce."Description", ce."UserManual",
                       ce."CreatedOn", ce."CreatedBy", ce."UpdatedOn", ce."UpdatedBy",
                       ce."OptimisticLockField",
                       cat."Name" AS CategoryName,
                       s."Name"   AS StatusName,
                       pt."Name"  AS PartTypeName,
                {QueryHelpers.CategoryReferenceColumns}
                FROM "Connection" c
                JOIN "CEntity"  ce  ON ce."Oid"  = c."Oid"
                JOIN "CItem"    ci  ON ci."Oid"   = c."Oid"
                JOIN "Category" cat ON cat."Oid"  = ci."Category"
                {QueryHelpers.CategoryReferenceJoins}
                LEFT JOIN "Status"   s  ON s."Oid"   = ce."Status"
                LEFT JOIN "Part"     p  ON p."Oid"   = c."Oid"
                LEFT JOIN "PartType" pt ON pt."Oid"  = p."PartType"
                WHERE c."Oid" = ?
                """, targetOid);

            if (detail.Count == 0)
                return $"Error: could not load details for line '{name}'.";

            var d      = detail[0];
            var srcFn  = oidToFn.GetValueOrDefault(FirebirdDb.OidKey(d.GetValueOrDefault("Source")), "");
            var dstFn  = oidToFn.GetValueOrDefault(FirebirdDb.OidKey(d.GetValueOrDefault("Destination")), "");
            var length = d.GetValueOrDefault("Length");

            var lines = new List<string> { $"Line: {d.Str("Name")}\n" };
            lines.Add($"  OID         : {d.Str("Oid")}");
            lines.Add($"  Version     : {d.Int("OptimisticLockField")}");
            lines.AddRange(QueryHelpers.FormatCategoryLines(d, 12));
            var status = d.Str("StatusName");
            if (!string.IsNullOrEmpty(status))      lines.Add($"  Status      : {status}");
            var partType = d.Str("PartTypeName");
            if (!string.IsNullOrEmpty(partType))    lines.Add($"  Part type   : {partType}");
            lines.Add($"  Source      : {srcFn}");
            lines.Add($"  Destination : {dstFn}");
            if (length is not null and not DBNull) lines.Add($"  Length      : {length} m");

            var route = d.Str("Route");
            if (!string.IsNullOrEmpty(route))       lines.Add($"  Route       : {route}");

            var purpose = d.Str("Purpose");
            if (!string.IsNullOrEmpty(purpose))     lines.Add($"  Purpose     : {purpose}");

            var note = d.Str("Note");
            if (!string.IsNullOrEmpty(note))        lines.Add($"  Note        : {note}");

            var desc = d.Str("Description");
            if (!string.IsNullOrEmpty(desc))        lines.Add($"  Description : {desc}");

            var userManual = d.Str("UserManual");
            if (!string.IsNullOrEmpty(userManual))  lines.Add($"  User manual : {userManual}");

            lines.AddRange(QueryHelpers.FormatAuditLines(d, 12));

            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    // ── Tool: create_line ─────────────────────────────────────────────────────

    [McpServerTool(Name = "create_line", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Creates a new line between two elements. " +
        "A line is a physical run such as a pipe, cable, duct, or conduit from a source element " +
        "to a destination element. It has a name, a category, and optionally a route description and length. " +
        "Lines are a power feature – use only when the physical run itself is worth documenting " +
        "(e.g. to track cable routes, pipe runs, or duct paths). " +
        "Required fields: name, category, source (full path of source element), " +
        "destination (full path of destination element). " +
        "IMPORTANT – category workflow: call list_categories first; if no suitable line " +
        "category exists (e.g. 'Electrical Cable', 'Pipe', 'Ventilation Duct'), call create_category first. " +
        "Source and destination must be exact full paths – use find_element to look them up if unsure. " +
        "Direction convention: source should be the supply/distribution side, " +
        "destination the consumer/endpoint – following the flow direction " +
        "(e.g. circuit breaker → socket, boiler → radiator, main pipe → tap). " +
        "Optional: route (text description of the physical path), length (in meters), " +
        "status (e.g. 'Planned', 'Removed' – call list_statuses), purpose, note, description, user_manual. " +
        "Field choice: short temporary to-do -> note (single line, 200 chars); permanent technical info -> description (multiline, 4000 chars); end-user instructions -> user_manual (multiline, 4000 chars). " +
        "Forbidden characters in name: *|<>?\" and tab.")]
    public static string CreateConnection(
        [Description("Line name, e.g. 'NYM-J 3x1.5 Lighting circuit' or 'Cold water supply bathroom'")] string name,
        [Description("Object category: name, short name, or full path (e.g. 'Electrical Cable', 'Pipe', or 'Electrical/Cable' when the name is ambiguous). Required!")] string category,
        [Description("Full path of the source element (where the line originates), e.g. 'House/GF/Distribution/Circuit-L1'")] string source,
        [Description("Full path of the destination element (where the line ends), e.g. 'House/GF/Living/Ceiling-Light'")] string destination,
        [Description("Route / physical path description, e.g. 'along north wall, through ceiling void' (optional)")] string? route = null,
        [Description("Length in meters (optional), e.g. 4.5")] decimal? length = null,
        [Description("Status name (optional). Most lines need no status – omit for normal existing lines. Set only when the user mentions a status like 'Planned' (new line not yet pulled) or 'Removed' (decommissioned). Call list_statuses for options.")] string? status = null,
        [Description("Intended use, when not self-evident from the name (optional). Only fill with information the user explicitly provided.")] string? purpose = null,
        [Description("Short temporary to-do during planning/construction (optional). For permanent technical info use description instead. Only fill with information the user explicitly provided.")] string? note = null,
        [Description("Permanent technical information (default for longer-lived info): material, specifications, installation details (optional). Only fill with information the user explicitly provided — do not generate or infer. Write distinct topics as separate paragraphs rather than one dense block of text.")] string? description = null,
        [Description("User-facing information: operating instructions, maintenance schedule, troubleshooting tips (optional). Only fill with information the user explicitly provided. Write distinct topics as separate paragraphs rather than one dense block of text.")] string? user_manual = null,
        [Description("Stable OID of the status from list_statuses (optional). Use it when a status name matches several statuses; a status name given as well must match it. Not combinable with status='CLEAR'.")] string? status_oid = null)
    {
        name        = Validate.NormalizeSingleline(name)?.Trim() ?? "";
        category    = category?.Trim()    ?? "";
        source      = string.IsNullOrWhiteSpace(source) ? "" : QueryHelpers.NormalizePath(source);
        destination = string.IsNullOrWhiteSpace(destination) ? "" : QueryHelpers.NormalizePath(destination);

        if (string.IsNullOrEmpty(name))        return "Error: 'name' is required.";
        if (string.IsNullOrEmpty(category))    return "Error: 'category' is required.";
        if (string.IsNullOrEmpty(source))      return "Error: 'source' is required.";
        if (string.IsNullOrEmpty(destination)) return "Error: 'destination' is required.";
        if (Validate.InvalidCharsConnection.IsMatch(name))
            return "Error: name contains invalid characters (*|<>?\" or tab).";

        route       = Validate.NormalizeMultiline(route);
        purpose     = Validate.NormalizeSingleline(purpose);
        note        = Validate.NormalizeSingleline(note);
        description = Validate.NormalizeMultiline(description);
        user_manual = Validate.NormalizeMultiline(user_manual);

        var lenErr = Validate.Length(name, "name", 150)
                  ?? Validate.Length(route?.Trim(), "route", 1000)
                  ?? Validate.Length(purpose?.Trim(), "purpose", 200)
                  ?? Validate.Length(note?.Trim(), "note", 200, "For permanent or longer information, use description instead.")
                  ?? Validate.Length(description?.Trim(), "description", 4000)
                  ?? Validate.Length(user_manual?.Trim(), "user_manual", 4000)
                  ?? Validate.Positive(length, "length");
        if (lenErr != null) return lenErr;

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn = FirebirdDb.OpenConnection();
            var (_, _, byFullName) = QueryHelpers.LoadEtree(conn);

            var (srcRow, srcError) = QueryHelpers.ResolveElementPath(byFullName, source, "source element", EndpointHint);
            if (srcError != null) return srcError;
            if (srcRow == null) return $"Error: source element '{source}' not found.";
            var (dstRow, dstError) = QueryHelpers.ResolveElementPath(byFullName, destination, "destination element", EndpointHint);
            if (dstError != null) return dstError;
            if (dstRow == null) return $"Error: destination element '{destination}' not found.";
            var sourceFullName      = srcRow.Str("FULLNAME");
            var destinationFullName = dstRow.Str("FULLNAME");

            var srcOid = srcRow.Str("Oid");
            var dstOid = dstRow.Str("Oid");

            var (categoryOid, catError) = QueryHelpers.ResolveCategoryOid(conn, category);
            if (catError != null) return catError;
            if (categoryOid == null)
                return $"Error: category '{category}' not found. Call list_categories for available categories.";

            var combError = QueryHelpers.CheckConnectionCombinationUniqueness(conn, name, categoryOid, srcOid, dstOid);
            if (combError != null) return combError;

            var (statusOid, statusError) = QueryHelpers.ResolveStatusReference(
                conn, string.IsNullOrWhiteSpace(status) ? null : status, status_oid);
            if (statusError != null) return statusError;

            var hint = QueryHelpers.ConnectionSameSrcDstCategoryHint(conn, srcOid, dstOid, categoryOid);
            var nameAdvisory = QueryHelpers.ConnectionSameNameAdvisory(conn, name);

            var oid = Guid.NewGuid().ToString("D");
            var now = DateTime.UtcNow;

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                FirebirdDb.ExecuteNonQuery(conn, txn, """
                    INSERT INTO "CEntity" ("Oid", "OptimisticLockField", "ObjectType", "CreatedOn", "CreatedBy",
                                          "Status", "Purpose", "Note", "Description", "UserManual")
                    VALUES (?, 0, ?, ?, ?, ?, ?, ?, ?, ?)
                    """, oid, XPObjectTypes.Connection, now, "HomeMemory",
                    (object?)statusOid           ?? DBNull.Value,
                    (object?)purpose?.Trim()     ?? DBNull.Value,
                    (object?)note?.Trim()        ?? DBNull.Value,
                    (object?)description?.Trim() ?? DBNull.Value,
                    (object?)user_manual?.Trim() ?? DBNull.Value);

                FirebirdDb.ExecuteNonQuery(conn, txn, """
                    INSERT INTO "CItem" ("Oid", "Category") VALUES (?, ?)
                    """, oid, categoryOid);

                FirebirdDb.ExecuteNonQuery(conn, txn, """
                    INSERT INTO "Part" ("Oid", "PartType") VALUES (?, NULL)
                    """, oid);

                FirebirdDb.ExecuteNonQuery(conn, txn, """
                    INSERT INTO "Connection" ("Oid", "Name", "Source", "Destination", "Route", "Length")
                    VALUES (?, ?, ?, ?, ?, ?)
                    """,
                    oid, name, srcOid, dstOid,
                    (object?)route?.Trim() ?? DBNull.Value,
                    (object?)length        ?? DBNull.Value);

                return $"✓ Line '{name}' created: {source} → {destination} (OID: {oid}).{nameAdvisory}{hint}";
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to create line: {ex.Message}";
        }
    }

    // ── Tool: update_line ─────────────────────────────────────────────────────

    [McpServerTool(Name = "update_line", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Updates an existing line. Only provided fields are changed. " +
        "Identify the line by its current name or stable OID. Source and destination can narrow or verify the selection. " +
        "Pass expected_version from get_line_details to prevent overwriting concurrent changes. " +
        "Pass 'CLEAR' to empty route, length, status, purpose, note, description, or user_manual. " +
        "IMPORTANT: ALWAYS call get_line_details before updating description, note, purpose, or user_manual. " +
        "If the field already has content, inform the user and ask whether to replace or extend. " +
        "Field choice: short temporary to-do -> note (single line, 200 chars); permanent technical info -> description (multiline, 4000 chars); end-user instructions -> user_manual (multiline, 4000 chars).")]
    public static string UpdateConnection(
        [Description("Current name of the line to update. Optional when oid is provided.")] string name = "",
        [Description("Full path of the current source element – narrows search if name is ambiguous (optional)")] string? source = null,
        [Description("Full path of the current destination element – narrows search if name is ambiguous (optional)")] string? destination = null,
        [Description("New name (optional). Forbidden characters: *|<>?\" and tab.")] string? new_name = null,
        [Description("New category: name, short name, or full path (e.g. 'Electrical/Cable' when the name is ambiguous). Cannot be cleared – required field.")] string? category = null,
        [Description("New source element: full path (optional)")] string? new_source = null,
        [Description("New destination element: full path (optional)")] string? new_destination = null,
        [Description("New route description ('CLEAR' to remove)")] string? route = null,
        [Description("New length in meters ('CLEAR' to remove), e.g. 4.5")] string? length = null,
        [Description("New status name ('CLEAR' to remove). Set only when the user mentions a status like 'Planned' or 'Removed'. Call list_statuses for options.")] string? status = null,
        [Description("Intended use, when not self-evident from the name ('CLEAR' to remove)")] string? purpose = null,
        [Description("Short temporary to-do during planning/construction. For permanent technical info use description instead ('CLEAR' to remove)")] string? note = null,
        [Description("Permanent technical information (default for longer-lived info): material, specifications, installation details ('CLEAR' to remove). Write distinct topics as separate paragraphs rather than one dense block of text.")] string? description = null,
        [Description("User-facing information: operating instructions, maintenance schedule, troubleshooting tips ('CLEAR' to remove). Write distinct topics as separate paragraphs rather than one dense block of text.")] string? user_manual = null,
        [Description("Stable line OID. Optional when name is provided. When both are supplied, they must identify the same line.")] string? oid = null,
        [Description("Version returned by get_line_details. When supplied, the update fails if the line changed meanwhile.")] int? expected_version = null,
        [Description("Stable OID of the status from list_statuses (optional). Use it when a status name matches several statuses; a status name given as well must match it. Not combinable with status='CLEAR'.")] string? status_oid = null)
    {
        name = name?.Trim() ?? "";
        var versionError = QueryHelpers.ValidateExpectedVersion(expected_version);
        if (versionError != null) return versionError;

        source = string.IsNullOrWhiteSpace(source) ? null : QueryHelpers.NormalizePath(source);
        destination = string.IsNullOrWhiteSpace(destination) ? null : QueryHelpers.NormalizePath(destination);
        new_source = string.IsNullOrWhiteSpace(new_source) ? null : QueryHelpers.NormalizePath(new_source);
        new_destination = string.IsNullOrWhiteSpace(new_destination) ? null : QueryHelpers.NormalizePath(new_destination);

        route       = Validate.NormalizeClear(route);
        length      = string.IsNullOrWhiteSpace(length) ? null : Validate.NormalizeClear(length);
        status      = Validate.NormalizeClear(status);
        purpose     = Validate.NormalizeClear(purpose);
        note        = Validate.NormalizeClear(note);
        description = Validate.NormalizeClear(description);
        user_manual = Validate.NormalizeClear(user_manual);

        // source/destination only narrow the lookup; they are not updates. Require at least one real change.
        if (new_name == null && category == null && new_source == null && new_destination == null
            && route == null && length == null && status == null && string.IsNullOrWhiteSpace(status_oid)
            && purpose == null && note == null && description == null && user_manual == null)
            return "Error: provide at least one of new_name, category, new_source, new_destination, route, length, status, status_oid, purpose, note, description, user_manual.";

        route       = Validate.NormalizeMultiline(route);
        purpose     = Validate.NormalizeSingleline(purpose);
        note        = Validate.NormalizeSingleline(note);
        description = Validate.NormalizeMultiline(description);
        user_manual = Validate.NormalizeMultiline(user_manual);

        if (new_name != null)
        {
            new_name = Validate.NormalizeSingleline(new_name)?.Trim();
            if (string.IsNullOrEmpty(new_name))
                return "Error: 'new_name' cannot be empty.";
            if (Validate.InvalidCharsConnection.IsMatch(new_name))
                return "Error: new_name contains invalid characters (*|<>?\" or tab).";
        }

        var lenErr = Validate.Length(new_name, "new_name", 150)
                  ?? Validate.Length(route is not null and not "CLEAR" ? route.Trim() : null, "route", 1000)
                  ?? Validate.Length(purpose is not null and not "CLEAR" ? purpose.Trim() : null, "purpose", 200)
                  ?? Validate.Length(note is not null and not "CLEAR" ? note.Trim() : null, "note", 200, "For permanent or longer information, use description instead.")
                  ?? Validate.Length(description is not null and not "CLEAR" ? description.Trim() : null, "description", 4000)
                  ?? Validate.Length(user_manual is not null and not "CLEAR" ? user_manual.Trim() : null, "user_manual", 4000);
        if (lenErr != null) return lenErr;

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn = FirebirdDb.OpenConnection();
            var (_, _, byFullName) = QueryHelpers.LoadEtree(conn);
            var resolution = QueryHelpers.ResolveConnectionSelector(
                conn, byFullName, name, source, destination, oid);
            if (resolution.error != null) return resolution.error;
            var selected = resolution.row!;
            var targetOid = selected.Str("Oid");
            name = selected.Str("Name");
            var now = DateTime.UtcNow;

            var curConnRows = FirebirdDb.ExecuteQuery(conn, """
                SELECT c."Name", c."Source", c."Destination", ci."Category"
                FROM "Connection" c
                JOIN "CItem" ci ON ci."Oid" = c."Oid"
                WHERE c."Oid" = ?
                """, targetOid);
            if (curConnRows.Count == 0)
                return "Error: line data not found.";
            var curConn = curConnRows[0];

            string? categoryOid = null;
            bool updateCategory = false;
            if (category != null)
            {
                if (category == "CLEAR")
                    return "Error: 'category' is required and cannot be cleared.";
                updateCategory = true;
                var (resolvedCatOid, catErr) = QueryHelpers.ResolveCategoryOid(conn, category.Trim());
                if (catErr != null) return catErr;
                if (resolvedCatOid == null)
                    return $"Error: category '{category}' not found. Call list_categories for available categories.";
                categoryOid = resolvedCatOid;
            }

            string? newSrcOid = null, newDstOid = null;
            if (new_source != null || new_destination != null)
            {
                if (new_source != null)
                {
                    var (row, error) = QueryHelpers.ResolveElementPath(byFullName, new_source, "new source element", EndpointHint);
                    if (error != null) return error;
                    if (row == null) return $"Error: new source element '{new_source}' not found.";
                    newSrcOid = row.Str("Oid");
                }
                if (new_destination != null)
                {
                    var (row, error) = QueryHelpers.ResolveElementPath(byFullName, new_destination, "new destination element", EndpointHint);
                    if (error != null) return error;
                    if (row == null) return $"Error: new destination element '{new_destination}' not found.";
                    newDstOid = row.Str("Oid");
                }
            }

            bool needsCombCheck = new_name != null || updateCategory || newSrcOid != null || newDstOid != null;
            if (needsCombCheck)
            {
                var checkName = new_name    ?? curConn.Str("Name");
                var checkCat  = categoryOid ?? curConn.Str("Category");
                var checkSrc  = newSrcOid   ?? curConn.Str("Source");
                var checkDst  = newDstOid   ?? curConn.Str("Destination");
                var combError = QueryHelpers.CheckConnectionCombinationUniqueness(conn, checkName, checkCat, checkSrc, checkDst, targetOid);
                if (combError != null) return combError;
            }

            decimal? newLength  = null;
            bool     updateLength = false;
            if (length != null)
            {
                updateLength = true;
                if (length != "CLEAR")
                {
                    if (!decimal.TryParse(length.Trim(),
                            System.Globalization.NumberStyles.AllowDecimalPoint |
                            System.Globalization.NumberStyles.AllowLeadingSign,
                            System.Globalization.CultureInfo.InvariantCulture,
                            out var parsed))
                        return $"Error: '{length}' is not a valid number for length. Use a decimal point, e.g. 4.5.";
                    var valueError = Validate.Positive(parsed, "length");
                    if (valueError != null) return valueError;
                    newLength = parsed;
                }
            }

            string? statusOid = null;
            bool updateStatus = status != null || !string.IsNullOrWhiteSpace(status_oid);
            if (updateStatus && (status != "CLEAR" || !string.IsNullOrWhiteSpace(status_oid)))
            {
                var (resolvedStatusOid, statusError) = QueryHelpers.ResolveStatusReference(conn, status, status_oid);
                if (statusError != null) return statusError;
                statusOid = resolvedStatusOid;
            }

            var overwriteAdvisories = QueryHelpers.CollectOverwriteAdvisories(
                conn, targetOid, description, note, purpose, user_manual);
            var effectiveName = new_name ?? curConn.Str("Name");
            var effectiveCategoryOid = categoryOid ?? curConn.Str("Category");
            var effectiveSrcOid = newSrcOid ?? curConn.Str("Source");
            var effectiveDstOid = newDstOid ?? curConn.Str("Destination");
            var nameAdvisory = QueryHelpers.ConnectionSameNameAdvisory(conn, effectiveName, targetOid);
            var combinationHint = QueryHelpers.ConnectionSameSrcDstCategoryHint(
                conn, effectiveSrcOid, effectiveDstOid, effectiveCategoryOid, targetOid);

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                if (!QueryHelpers.TouchCEntity(
                        conn, txn, targetOid, now, "HomeMemory", expected_version))
                    return expected_version.HasValue
                        ? QueryHelpers.VersionConflict(
                            "line", expected_version.Value, "get_line_details")
                        : "Error: line no longer exists. Call get_line_details again.";

                if (updateCategory)
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        """UPDATE "CItem" SET "Category" = ? WHERE "Oid" = ?""",
                        (object?)categoryOid ?? DBNull.Value, targetOid);

                if (new_name != null)
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        """UPDATE "Connection" SET "Name" = ? WHERE "Oid" = ?""",
                        new_name, targetOid);

                if (newSrcOid != null)
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        """UPDATE "Connection" SET "Source" = ? WHERE "Oid" = ?""",
                        newSrcOid, targetOid);

                if (newDstOid != null)
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        """UPDATE "Connection" SET "Destination" = ? WHERE "Oid" = ?""",
                        newDstOid, targetOid);

                if (route != null)
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        """UPDATE "Connection" SET "Route" = ? WHERE "Oid" = ?""",
                        route == "CLEAR" ? DBNull.Value : (object)route.Trim(), targetOid);

                if (updateLength)
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        """UPDATE "Connection" SET "Length" = ? WHERE "Oid" = ?""",
                        newLength.HasValue ? (object)newLength.Value : DBNull.Value, targetOid);

                QueryHelpers.SetCEntityField(conn, txn, targetOid, "Purpose",     purpose);
                QueryHelpers.SetCEntityField(conn, txn, targetOid, "Note",        note);
                QueryHelpers.SetCEntityField(conn, txn, targetOid, "Description", description);
                QueryHelpers.SetCEntityField(conn, txn, targetOid, "UserManual",  user_manual);

                if (updateStatus)
                    FirebirdDb.ExecuteNonQuery(conn, txn,
                        """UPDATE "CEntity" SET "Status" = ? WHERE "Oid" = ?""",
                        status == "CLEAR" ? DBNull.Value : (object)statusOid!, targetOid);

                var displayName = new_name ?? curConn.Str("Name");
                var result = $"✓ Line '{displayName}' updated.";
                foreach (var adv in overwriteAdvisories)
                    result += $"\n  Advisory: {adv}.";
                result += nameAdvisory + combinationHint;
                return result;
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to update line: {ex.Message}";
        }
    }

    // ── Tool: delete_line ─────────────────────────────────────────────────────

    [McpServerTool(Name = "delete_line", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Deletes a line identified by name or stable OID. Source and destination can narrow or verify the selection. " +
        "Pass expected_version from get_line_details to prevent deleting a concurrently changed line. " +
        "Blocked if documents are attached. Treat this as a stop signal: report the attached documents " +
        "and ask for explicit confirmation before detaching them. Never detach them on your own.")]
    public static string DeleteConnection(
        [Description("Line name, e.g. 'NYM-J 3x1.5 Lighting'. Optional when oid is provided.")] string name = "",
        [Description("Full path of the source element to narrow the search (optional)")] string? source = null,
        [Description("Full path of the destination element to narrow the search (optional)")] string? destination = null,
        [Description("Stable line OID. Optional when name is provided. When both are supplied, they must identify the same line.")] string? oid = null,
        [Description("Version returned by get_line_details. When supplied, deletion fails if the line changed meanwhile.")] int? expected_version = null)
    {
        name = name?.Trim() ?? "";
        var versionError = QueryHelpers.ValidateExpectedVersion(expected_version);
        if (versionError != null) return versionError;

        source = string.IsNullOrWhiteSpace(source) ? null : QueryHelpers.NormalizePath(source);
        destination = string.IsNullOrWhiteSpace(destination) ? null : QueryHelpers.NormalizePath(destination);

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn = FirebirdDb.OpenConnection();
            var (_, _, byFullName) = QueryHelpers.LoadEtree(conn);
            var resolution = QueryHelpers.ResolveConnectionSelector(
                conn, byFullName, name, source, destination, oid);
            if (resolution.error != null) return resolution.error;
            var selected = resolution.row!;
            var targetOid = selected.Str("Oid");
            name = selected.Str("Name");

            var docError = QueryHelpers.CheckDocumentsAttached(conn, targetOid, "line");
            if (docError != null) return docError;

            var advisories = QueryHelpers.CollectDeleteAdvisories(conn, targetOid, "line");

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                if (expected_version.HasValue
                    && !QueryHelpers.TouchCEntity(
                        conn, txn, targetOid, DateTime.UtcNow, "HomeMemory", expected_version))
                    return QueryHelpers.VersionConflict(
                        "line", expected_version.Value, "get_line_details");

                FirebirdDb.ExecuteNonQuery(conn, txn, """DELETE FROM "Connection"     WHERE "Oid"   = ?""", targetOid);
                FirebirdDb.ExecuteNonQuery(conn, txn, """DELETE FROM "Part"           WHERE "Oid"   = ?""", targetOid);
                // Remove image associations before CItem (FK has no CASCADE).
                // Table may not exist in all DB versions – skip silently (mirrors CollectDeleteAdvisories read-path).
                try { FirebirdDb.ExecuteNonQuery(conn, txn, """DELETE FROM "ImagesToCItems" WHERE "CItem" = ?""", targetOid); }
                catch (FbException ex) when (ex.ErrorCode is 335544580 or 335544569) { /* table absent – skip */ }
                FirebirdDb.ExecuteNonQuery(conn, txn, """DELETE FROM "CItem"          WHERE "Oid"   = ?""", targetOid);
                FirebirdDb.ExecuteNonQuery(conn, txn, """DELETE FROM "CEntity"        WHERE "Oid"   = ?""", targetOid);
                var result = $"✓ Line '{name}' deleted.";
                if (advisories.Count > 0)
                    result += $"\n  Advisory: {string.Join("; ", advisories)}.";
                return result;
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to delete line: {ex.Message}";
        }
    }
}
