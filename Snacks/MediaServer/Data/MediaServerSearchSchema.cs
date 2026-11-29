namespace Snacks.MediaServer.Data;

/// <summary>
///     Raw-SQL schema of the catalog full-text search index: an FTS5 table
///     <see cref="TableName"/> whose <c>rowid</c> is <see cref="CatalogItem.Id"/>, with the columns
///     <c>Title</c>, <c>OriginalTitle</c>, <c>ArtistName</c> and <c>SeriesTitle</c> (the show title,
///     filled for episodes only), kept in sync by triggers on <c>CatalogItems</c>.
/// </summary>
/// <remarks>
///     <para>EF Core does not model virtual tables or triggers: the migration that creates the catalog
///     (<c>InitialCreate</c>) holds their DDL as literal SQL, frozen (a golden test keeps a
///     copy). This class only names them for run-time queries; a later change to the search schema is a
///     forward migration of its own, never an edit here.</para>
///     <para>A regular (not external-content) FTS5 table is used because <c>SeriesTitle</c> is
///     derived from the grandparent row and has no column in <c>CatalogItems</c> to point at.
///     The <c>unicode61 remove_diacritics 2</c> tokenizer makes "Amelie" find "Amélie"; the
///     2- and 3-character prefix indexes keep search-as-you-type (<c>"term"*</c>) queries fast.</para>
///     <para>Query example: <c>SELECT rowid FROM "CatalogItemSearch" WHERE "CatalogItemSearch" MATCH '"dune"*'</c>,
///     then join <c>rowid</c> to <c>CatalogItems.Id</c> through the visibility policy.</para>
/// </remarks>
public static class MediaServerSearchSchema
{
    /// <summary> Name of the FTS5 virtual table. </summary>
    public const string TableName = "CatalogItemSearch";

    /// <summary> Trigger that indexes a new catalog item. </summary>
    public const string InsertTrigger = "TR_CatalogItems_Search_Insert";

    /// <summary> Trigger that re-indexes an item whose indexed columns changed. </summary>
    public const string UpdateTrigger = "TR_CatalogItems_Search_Update";

    /// <summary> Trigger that re-titles a show's episodes in the index when the show is renamed. </summary>
    public const string ShowRenameTrigger = "TR_CatalogItems_Search_ShowRename";

    /// <summary> Trigger that removes a deleted item from the index. </summary>
    public const string DeleteTrigger = "TR_CatalogItems_Search_Delete";
}
