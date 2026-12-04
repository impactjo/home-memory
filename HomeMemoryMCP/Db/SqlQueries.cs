namespace HomeMemory.MCP.Db;

/// <summary>
/// Recursive CTEs for element tree and category tree.
/// All identifiers are quoted (case-sensitive in Firebird).
/// FullName is not stored in the DB – computed dynamically via CTE.
/// </summary>
public static class SqlQueries
{
    /// <summary>
    /// Width of FULLNAME and LONGNAME in <see cref="EtreeCteBody"/>. A longer path makes the
    /// CTE fail for every query over the element tree, so element writes must stay within it.
    /// The write checks prevent new overlong paths; a database that already holds one still
    /// fails on read and needs a separate repair. Keep in sync with the VARCHAR lengths below.
    /// </summary>
    internal const int ElementPathMaxLength = 2000;

    /// <summary>Width of SORTPATH in <see cref="EtreeCteBody"/>.</summary>
    internal const int ElementSortPathMaxLength = 4000;

    /// <summary>
    /// SORTPATH puts the zero-padded sort index in front of every path segment, so it is
    /// always FULLNAME plus this many characters per level.
    /// </summary>
    internal const int ElementSortKeyLength = 10;

    /// <summary>CTE body without the WITH RECURSIVE wrapper — for composing multiple CTEs.</summary>
    public const string EtreeCteBody = """

            SELECT
                e."Oid",
                e."Name",
                e."ShortName",
                e."PartOfElement",
                e."Position",
                e."SortIndex",
                CAST(COALESCE(NULLIF(TRIM(e."ShortName"), ''), e."Name") AS VARCHAR(2000)) AS FULLNAME,
                CAST(e."Name" AS VARCHAR(2000)) AS LONGNAME,
                CAST(LPAD(CAST(COALESCE(e."SortIndex", 2147483647) AS VARCHAR(10)), 10, '0')
                     || COALESCE(NULLIF(TRIM(e."ShortName"), ''), e."Name")
                     AS VARCHAR(4000)) AS SORTPATH,
                0 AS DEPTH
            FROM "Element" e
            WHERE e."PartOfElement" IS NULL

            UNION ALL

            SELECT
                e."Oid",
                e."Name",
                e."ShortName",
                e."PartOfElement",
                e."Position",
                e."SortIndex",
                CAST(parent.FULLNAME || '/' || COALESCE(NULLIF(TRIM(e."ShortName"), ''), e."Name") AS VARCHAR(2000)) AS FULLNAME,
                CAST(parent.LONGNAME || '/' || e."Name" AS VARCHAR(2000)) AS LONGNAME,
                CAST(parent.SORTPATH || '/' || LPAD(CAST(COALESCE(e."SortIndex", 2147483647) AS VARCHAR(10)), 10, '0')
                     || COALESCE(NULLIF(TRIM(e."ShortName"), ''), e."Name")
                     AS VARCHAR(4000)) AS SORTPATH,
                parent.DEPTH + 1
            FROM "Element" e
            JOIN ETREE parent ON e."PartOfElement" = parent."Oid"

        """;

    public const string EtreeCte = $"WITH RECURSIVE ETREE AS ({EtreeCteBody})";

    /// <summary>
    /// Width of CAT_FULLNAME in <see cref="CatCteBody"/>. A longer path makes the CTE fail
    /// for every query over the category tree, so category writes must stay within it.
    /// As with elements, a database that already holds a longer path still fails on read.
    /// Keep in sync with the VARCHAR length below.
    /// </summary>
    internal const int CategoryPathMaxLength = 2000;

    /// <summary>CTE body without the WITH RECURSIVE wrapper — for composing multiple CTEs.</summary>
    public const string CatCteBody = """

            SELECT
                cat."Oid", cat."Name", cat."ShortName", cat."IsAreaCategory", cat."ParentCategory",
                CAST(COALESCE(NULLIF(TRIM(cat."ShortName"), ''), cat."Name") AS VARCHAR(2000)) AS CAT_FULLNAME,
                0 AS CAT_DEPTH
            FROM "Category" cat
            WHERE cat."ParentCategory" IS NULL
            UNION ALL
            SELECT
                cat."Oid", cat."Name", cat."ShortName", cat."IsAreaCategory", cat."ParentCategory",
                CAST(parent.CAT_FULLNAME || '/' || COALESCE(NULLIF(TRIM(cat."ShortName"), ''), cat."Name") AS VARCHAR(2000)) AS CAT_FULLNAME,
                parent.CAT_DEPTH + 1
            FROM "Category" cat
            JOIN CAT_TREE parent ON cat."ParentCategory" = parent."Oid"

        """;

    public const string CatCte = $"WITH RECURSIVE CAT_TREE AS ({CatCteBody})";
}
