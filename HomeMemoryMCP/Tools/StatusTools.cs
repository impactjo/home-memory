using System.ComponentModel;
using ModelContextProtocol.Server;
using HomeMemory.MCP.Db;

namespace HomeMemory.MCP.Tools;

[McpServerToolType]
public static class StatusTools
{

    private static string StatusTypeName(object? val) => Convert.ToInt32(val ?? 0) switch
    {
        0 => "Existing",
        1 => "Planned",
        2 => "Removed",
        _ => "Unknown"
    };

    // ── Tool: list_statuses ───────────────────────────────────────────────────

    [McpServerTool(Name = "list_statuses", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Lists all available statuses with reference counts, grouped by status type. " +
        "Counts are shown separately for elements, lines, part types, and other records (when non-zero). " +
        "Status types: Existing (0), Planned (1), Removed (2). " +
        "Use status names from this list in create_element, update_element, create_line, update_line, find_element, and get_lines. " +
        "create/update tools require the exact status name (case-insensitive). " +
        "find_element and get_lines also accept partial name matches and language-independent type keywords (Existing/Planned/Removed); " +
        "the 'Existing' keyword additionally matches records with no status set. " +
        "If no suitable status exists, use create_status.")]
    public static string ListStatuses()
    {
        try
        {
            using var conn = FirebirdDb.OpenConnection();

            var rows = FirebirdDb.ExecuteQuery(conn, """
                SELECT s."Oid", s."Name", s."StatusType", s."Note", s."OptimisticLockField",
                       COUNT(e."Oid")  AS ELEM_COUNT,
                       COUNT(cn."Oid") AS CONN_COUNT,
                       COUNT(pt."Oid") AS PT_COUNT,
                       COUNT(ce."Oid") AS CE_COUNT
                FROM "Status" s
                LEFT JOIN "CEntity"    ce ON ce."Status" = s."Oid"
                LEFT JOIN "Element"    e  ON e."Oid"     = ce."Oid"
                LEFT JOIN "Connection" cn ON cn."Oid"    = ce."Oid"
                LEFT JOIN "PartType"   pt ON pt."Oid"    = ce."Oid"
                GROUP BY s."Oid", s."Name", s."StatusType", s."Note", s."OptimisticLockField"
                ORDER BY s."StatusType", s."Name"
                """);

            if (rows.Count == 0)
                return "No statuses found. Use create_status to add one.";

            var lines = new List<string> { $"Statuses ({rows.Count}):\n" };

            int? currentType = null;
            foreach (var row in rows)
            {
                var sType = row.Int("StatusType");
                if (sType != currentType)
                {
                    lines.Add($"\n  {StatusTypeName(sType)} (type {sType}):");
                    currentType = sType;
                }

                var name       = row.Str("Name");
                var note       = row.Str("Note");
                var elemCount  = row.Long("ELEM_COUNT");
                var connCount  = row.Long("CONN_COUNT");
                var ptCount    = row.Long("PT_COUNT");
                var ceCount    = row.Long("CE_COUNT");
                var otherCount = ceCount - elemCount - connCount - ptCount;

                var parts = new List<string>();
                if (elemCount  > 0) parts.Add($"{elemCount} elem.");
                if (connCount  > 0) parts.Add($"{connCount} conn.");
                if (ptCount    > 0) parts.Add($"{ptCount} part type{(ptCount == 1 ? "" : "s")}");
                if (otherCount > 0) parts.Add($"{otherCount} other");
                var detail  = parts.Count > 0 ? $"  ({string.Join(" / ", parts)})" : "";
                var noteStr = !string.IsNullOrEmpty(note) ? $"  – {note}" : "";
                lines.Add($"    - {name} [OID: {row.Str("Oid")}, version: {row.Int("OptimisticLockField")}]{detail}{noteStr}");
            }

            lines.Add("\n  Use exact name (case-insensitive) in create/update_element and create/update_line. find_element and get_lines also accept partial matches plus type keywords (Existing/Planned/Removed); 'Existing' additionally matches records with no status set.");
            return string.Join("\n", lines);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    // ── Tool: update_status ───────────────────────────────────────────────────

    [McpServerTool(Name = "update_status", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false)]
    [Description(
        "Updates an existing status: rename, change type, or update the note. " +
        "Identify by current name or stable OID. " +
        "Optional: new_name, new_status_type ('existing', 'planned', or 'removed'), " +
        "note (CLEAR to remove). " +
        "At least one optional field must be provided. " +
        "Pass expected_version from list_statuses to prevent overwriting concurrent changes. " +
        "Forbidden characters in new_name: $*[{}]|\\<>?\"/;: and tab.")]
    public static string UpdateStatus(
        [Description("Current name of the status to update. Optional when oid is provided.")] string name = "",
        [Description("New name (optional).")] string? new_name = null,
        [Description("New status type: 'existing', 'planned', or 'removed' (optional).")] string? new_status_type = null,
        [Description("New note (optional). Use 'CLEAR' to remove.")] string? note = null,
        [Description("Stable status OID. Optional when name is provided. When both are supplied, they must identify the same status.")] string? oid = null,
        [Description("Version returned by list_statuses. When supplied, the update fails if the status changed meanwhile.")] int? expected_version = null)
    {
        name = name?.Trim() ?? "";
        var versionError = QueryHelpers.ValidateExpectedVersion(expected_version);
        if (versionError != null) return versionError;

        if (new_name == null && new_status_type == null && note == null)
            return "Error: provide at least one of new_name, new_status_type, note.";

        // Validate new_name
        if (new_name != null)
        {
            new_name = Validate.NormalizeSingleline(new_name)?.Trim();
            if (string.IsNullOrEmpty(new_name))
                return "Error: 'new_name' cannot be empty.";
            if (Validate.InvalidChars.IsMatch(new_name))
                return "Error: new_name contains invalid characters ($*[{}]|\\<>?\"/;: or tab).";
        }

        // Parse new_status_type
        int statusTypeInt = -1;
        if (new_status_type != null)
        {
            statusTypeInt = new_status_type.Trim().ToLowerInvariant() switch
            {
                "installed" or "existing" or "0" => 0,
                "planned"   or "1"               => 1,
                "removed"   or "decommissioned"  or "2" => 2,
                _ => -1
            };
            if (statusTypeInt < 0)
                return "Error: 'new_status_type' must be 'existing', 'planned', or 'removed'.";
        }

        note = Validate.NormalizeClear(note);
        bool clearNote = note == "CLEAR";
        note = Validate.NormalizeSingleline(note);

        // Field length validation
        var lenErr = Validate.Length(new_name, "new_name", 100)
                  ?? Validate.Length(!clearNote ? note?.Trim() : null, "note", 200);
        if (lenErr != null) return lenErr;

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn = FirebirdDb.OpenConnection();

            var selection = ResolveStatusSelector(conn, name, oid);
            if (selection.Error != null) return selection.Error;
            var row         = selection.Row!;
            oid             = row.Str("Oid");
            var currentST   = row.Int("StatusType");
            var currentNote = row.Str("Note");

            // Effective values. Fall back to the stored name (not the case-insensitive lookup
            // input) so a note-only update never silently rewrites the canonical name casing.
            var effectiveName = new_name ?? row.Str("Name");
            var effectiveST   = new_status_type != null ? statusTypeInt : currentST;
            string? effectiveNote;
            if (clearNote)
                effectiveNote = null;
            else if (note != null)
                effectiveNote = note.Trim();
            else
                effectiveNote = string.IsNullOrEmpty(currentNote) ? null : currentNote;

            // Check name uniqueness (excluding self)
            if (new_name != null)
            {
                var existRows = FirebirdDb.ExecuteQuery(conn,
                    """SELECT COUNT(*) AS CNT FROM "Status" WHERE UPPER("Name") = UPPER(?) AND "Oid" <> ?""",
                    effectiveName, oid);
                if (FirebirdDb.CountResult(existRows) > 0)
                    return $"Error: a status named '{effectiveName}' already exists.";
            }

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                var sql = """
                    UPDATE "Status"
                    SET "OptimisticLockField" = COALESCE("OptimisticLockField", 0) + 1,
                        "Name"               = COALESCE(?, "Name"),
                        "StatusType"         = ?,
                        "Note"               = ?
                    WHERE "Oid" = ?
                    """;
                // A stored name is only rewritten by a rename, so other changes keep it verbatim.
                var args = new List<object?>
                {
                    (object?)new_name ?? DBNull.Value,
                    effectiveST,
                    (object?)effectiveNote ?? DBNull.Value,
                    oid
                };
                if (expected_version.HasValue)
                {
                    sql += """ AND COALESCE("OptimisticLockField", 0) = ?""";
                    args.Add(expected_version.Value);
                }
                if (FirebirdDb.ExecuteNonQuery(conn, txn, sql, args.ToArray()) != 1)
                    return expected_version.HasValue
                        ? QueryHelpers.VersionConflict("status", expected_version.Value, "list_statuses")
                        : "Error: status no longer exists.";

                var changes = new List<string>();
                if (new_name != null)        changes.Add($"name → '{effectiveName}'");
                if (new_status_type != null) changes.Add($"type → {StatusTypeName(effectiveST)}");
                if (note != null)            changes.Add(clearNote ? "note → (removed)" : "note updated");

                return $"✓ Status '{effectiveName}' updated: {string.Join(", ", changes)}.";
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to update status: {ex.Message}";
        }
    }

    // ── Tool: create_status ───────────────────────────────────────────────────

    [McpServerTool(Name = "create_status", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description(
        "Creates a new status value. " +
        "Required: name, status_type ('existing', 'planned', or 'removed'). " +
        "Optional: note (short description of what this status means). " +
        "Name must be globally unique. " +
        "Forbidden characters: $*[{}]|\\<>?\"/;: and tab. " +
        "After creating, use the name in create_element or update_element.")]
    public static string CreateStatus(
        [Description("Status name, e.g. 'Existing', 'Under Construction', 'Decommissioned'")] string name,
        [Description("Status type: 'existing' (present in the building), 'planned' (not yet built), 'removed' (decommissioned)")] string status_type,
        [Description("Short note describing when to use this status (optional)")] string? note = null)
    {
        name        = Validate.NormalizeSingleline(name)?.Trim() ?? "";
        status_type = status_type?.Trim() ?? "";
        note        = Validate.NormalizeSingleline(note);

        if (string.IsNullOrEmpty(name))
            return "Error: 'name' is required.";
        if (Validate.InvalidChars.IsMatch(name))
            return "Error: name contains invalid characters ($*[{}]|\\<>?\"/;: or tab).";
        // Field length validation
        var lenErr = Validate.Length(name, "name", 100)
                  ?? Validate.Length(note?.Trim(), "note", 200);
        if (lenErr != null) return lenErr;

        // StatusType values: 0=Existing, 1=Planned, 2=Removed
        int statusTypeInt = status_type.ToLowerInvariant() switch
        {
            "installed" or "existing" or "0" => 0,
            "planned"   or "1"               => 1,
            "removed"   or "decommissioned"  or "2" => 2,
            _ => -1
        };
        if (statusTypeInt < 0)
            return "Error: 'status_type' must be 'existing', 'planned', or 'removed'.";

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn = FirebirdDb.OpenConnection();

            // Name must be globally unique
            var existRows = FirebirdDb.ExecuteQuery(conn,
                """SELECT COUNT(*) AS CNT FROM "Status" WHERE UPPER("Name") = UPPER(?)""", name);
            if (FirebirdDb.CountResult(existRows) > 0)
                return $"Error: a status named '{name}' already exists.";

            var oid = Guid.NewGuid().ToString("D");

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                FirebirdDb.ExecuteNonQuery(conn, txn, """
                    INSERT INTO "Status" ("Oid", "OptimisticLockField", "StatusType", "Name", "Note")
                    VALUES (?, 0, ?, ?, ?)
                    """,
                    oid, statusTypeInt, name,
                    (object?)note?.Trim() ?? DBNull.Value);

                return $"✓ Status '{name}' created (type: {StatusTypeName(statusTypeInt)}, OID: {oid}).";
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to create status: {ex.Message}";
        }
    }

    // ── Tool: delete_status ───────────────────────────────────────────────────

    [McpServerTool(Name = "delete_status", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description(
        "Permanently deletes a status value. " +
        "Identify by current name or stable OID. Pass expected_version from list_statuses to prevent deleting a concurrently changed status. " +
        "Blocked if any record (element, line, part type, or other) references this status. " +
        "Treat this as a stop signal: report the references and ask for explicit confirmation before " +
        "reassigning or clearing the status on those records. Never modify the references on your own. " +
        "If the status name is not known, call list_statuses first. " +
        "Default statuses should rarely be deleted.")]
    public static string DeleteStatus(
        [Description("Name of the status to delete. Optional when oid is provided.")] string name = "",
        [Description("Stable status OID. Optional when name is provided. When both are supplied, they must identify the same status.")] string? oid = null,
        [Description("Version returned by list_statuses. When supplied, deletion fails if the status changed meanwhile.")] int? expected_version = null)
    {
        name = name?.Trim() ?? "";
        var versionError = QueryHelpers.ValidateExpectedVersion(expected_version);
        if (versionError != null) return versionError;

        try
        {
            using var writeScope = FirebirdDb.AcquireWriteLock();
            using var conn  = FirebirdDb.OpenConnection();
            var selection = ResolveStatusSelector(conn, name, oid);
            if (selection.Error != null) return selection.Error;
            var selectedStatus = selection.Row!;
            oid = selectedStatus.Str("Oid");
            name = selectedStatus.Str("Name");

            // Blocking check: CEntity references, split by subclass
            var usageRows  = FirebirdDb.ExecuteQuery(conn, """
                SELECT
                    COUNT(e."Oid")  AS ELEM_COUNT,
                    COUNT(cn."Oid") AS CONN_COUNT,
                    COUNT(pt."Oid") AS PT_COUNT,
                    COUNT(ce."Oid") AS CE_COUNT
                FROM "CEntity" ce
                LEFT JOIN "Element"    e  ON e."Oid"  = ce."Oid"
                LEFT JOIN "Connection" cn ON cn."Oid" = ce."Oid"
                LEFT JOIN "PartType"   pt ON pt."Oid" = ce."Oid"
                WHERE ce."Status" = ?
                """, oid);
            var elemCount  = usageRows[0].Long("ELEM_COUNT");
            var connCount  = usageRows[0].Long("CONN_COUNT");
            var ptCount    = usageRows[0].Long("PT_COUNT");
            var ceCount    = usageRows[0].Long("CE_COUNT");
            var otherCount = ceCount - elemCount - connCount - ptCount;

            if (ceCount > 0)
            {
                var parts = new List<string>();
                if (elemCount  > 0) parts.Add($"{elemCount} element{(elemCount == 1 ? "" : "s")}");
                if (connCount  > 0) parts.Add($"{connCount} line{(connCount == 1 ? "" : "s")}");
                if (ptCount    > 0) parts.Add($"{ptCount} part type{(ptCount == 1 ? "" : "s")}");
                if (otherCount > 0) parts.Add($"{otherCount} other record{(otherCount == 1 ? "" : "s")}");
                var breakdown = string.Join(", ", parts);

                var hints = new List<string>();
                if (elemCount  > 0) hints.Add($"call find_element with status='{name}' to locate the elements");
                if (connCount  > 0) hints.Add($"call get_lines with status='{name}' to locate the lines");
                if (ptCount    > 0) hints.Add("part type status is not currently manageable via MCP");
                if (otherCount > 0) hints.Add("other referenced records are not currently manageable via MCP");

                return $"Error: status '{name}' is assigned to {ceCount} record{(ceCount == 1 ? "" : "s")} ({breakdown}). " +
                       string.Join("; ", hints) + ".";
            }

            return FirebirdDb.RunInTransaction(conn, txn =>
            {
                if (!TouchStatus(conn, txn, oid, expected_version))
                    return expected_version.HasValue
                        ? QueryHelpers.VersionConflict("status", expected_version.Value, "list_statuses")
                        : "Error: status no longer exists.";

                FirebirdDb.ExecuteNonQuery(conn, txn,
                    """DELETE FROM "Status" WHERE "Oid" = ?""", oid);

                return $"✓ Status '{name}' deleted.";
            });
        }
        catch (Exception ex)
        {
            return $"Error: failed to delete status: {ex.Message}";
        }
    }

    private static (Row? Row, string? Error) ResolveStatusSelector(
        FbConnection conn,
        string? name,
        string? oid)
    {
        name = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
        oid = string.IsNullOrWhiteSpace(oid) ? null : oid.Trim();
        if (name == null && oid == null)
            return (null, "Error: provide 'name' or 'oid'.");

        // The OID is resolved first; a name given with it only confirms it.
        if (oid != null)
        {
            if (!Guid.TryParse(oid, out var parsedOid))
                return (null, "Error: 'oid' must be a valid GUID.");
            var oidRows = FirebirdDb.ExecuteQuery(conn, """
                SELECT "Oid", "Name", "StatusType", "Note", "OptimisticLockField"
                FROM "Status" WHERE "Oid" = ?
                """, parsedOid.ToString("D"));
            if (oidRows.Count == 0)
                return (null, $"Error: status OID '{parsedOid:D}' not found.");
            if (name != null && !string.Equals(oidRows[0].Str("Name"), name, StringComparison.OrdinalIgnoreCase))
                return (null, "Error: 'name' and 'oid' identify different statuses.");
            return (oidRows[0], null);
        }

        var nameRows = FirebirdDb.ExecuteQuery(conn, """
            SELECT "Oid", "Name", "StatusType", "Note", "OptimisticLockField"
            FROM "Status" WHERE UPPER("Name") = UPPER(?)
            """, name);
        if (nameRows.Count == 0)
            return (null, $"Error: status '{name}' not found. Call list_statuses to see available statuses.");
        if (nameRows.Count > 1)
            return (null, $"Error: status '{name}' is ambiguous ({nameRows.Count} matches, OIDs: " +
                          $"{string.Join(", ", nameRows.Select(r => r.Str("Oid")))}). Pass 'oid' to select one.");
        return (nameRows[0], null);
    }

    private static bool TouchStatus(
        FbConnection conn,
        FbTransaction txn,
        string oid,
        int? expectedVersion)
    {
        var sql = """
            UPDATE "Status"
            SET "OptimisticLockField" = COALESCE("OptimisticLockField", 0) + 1
            WHERE "Oid" = ?
            """;
        var args = new List<object?> { oid };
        if (expectedVersion.HasValue)
        {
            sql += """ AND COALESCE("OptimisticLockField", 0) = ?""";
            args.Add(expectedVersion.Value);
        }
        return FirebirdDb.ExecuteNonQuery(conn, txn, sql, args.ToArray()) == 1;
    }
}
