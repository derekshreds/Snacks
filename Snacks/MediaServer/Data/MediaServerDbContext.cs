using Microsoft.EntityFrameworkCore;

namespace Snacks.MediaServer.Data;

/// <summary>
///     Entity Framework Core context for the optional media server's own SQLite database
///     (<c>config/mediaserver.db</c>). Completely separate from the transcoder's
///     <c>snacks.db</c>: no table, migration or connection is shared.
/// </summary>
/// <remarks>
///     <para>Every relationship states its delete behaviour explicitly (EF convention cascades are
///     never relied on): <b>Restrict</b> on the catalog hierarchy, on <see cref="UserItemState"/>
///     and on <see cref="PlaybackHistory.CatalogItemId"/>, so no catalog delete can silently drop
///     watch state; <b>SET NULL</b> for pointers to files and devices that may be purged;
///     <b>Cascade</b> for pure link tables.</para>
///     <para>Enums are stored as lower-cased names (<see cref="LowercaseEnumConverter{TEnum}"/>);
///     the partial unique indexes and the FTS triggers (<see cref="MediaServerSearchSchema"/>)
///     depend on that form.</para>
///     <para>Migrations live in <c>MediaServer/Data/Migrations</c>; create contexts through
///     <see cref="IDbContextFactory{TContext}"/> only while the media server is enabled —
///     opening a connection creates the database file.</para>
/// </remarks>
public class MediaServerDbContext : DbContext
{
    /// <summary> Creates a new context with the specified options. </summary>
    public MediaServerDbContext(DbContextOptions<MediaServerDbContext> options) : base(options) { }

    /******************************************************************
     *  Library
     ******************************************************************/

    /// <summary> Media-server libraries. </summary>
    public DbSet<Library> Libraries => Set<Library>();

    /// <summary> Physical files, keyed by <see cref="LibraryFile.PathKey"/>. </summary>
    public DbSet<LibraryFile> LibraryFiles => Set<LibraryFile>();

    /// <summary> File ↔ library memberships. </summary>
    public DbSet<LibraryFileMember> LibraryFileMembers => Set<LibraryFileMember>();

    /******************************************************************
     *  Catalog
     ******************************************************************/

    /// <summary> The unified catalog hierarchy. </summary>
    public DbSet<CatalogItem> CatalogItems => Set<CatalogItem>();

    /// <summary> Leaf item ↔ file links (versions, multi-episode files). </summary>
    public DbSet<CatalogItemFile> CatalogItemFiles => Set<CatalogItemFile>();

    /// <summary> Item ↔ library availability. </summary>
    public DbSet<CatalogItemLibrary> CatalogItemLibraries => Set<CatalogItemLibrary>();

    /// <summary> Merge forwarding entries. </summary>
    public DbSet<CatalogItemAlias> CatalogItemAliases => Set<CatalogItemAlias>();

    /// <summary> Genre names. </summary>
    public DbSet<Genre> Genres => Set<Genre>();

    /// <summary> Item genres. </summary>
    public DbSet<ItemGenre> ItemGenres => Set<ItemGenre>();

    /// <summary> Provider keywords. </summary>
    public DbSet<Keyword> Keywords => Set<Keyword>();

    /// <summary> Item keywords. </summary>
    public DbSet<ItemKeyword> ItemKeywords => Set<ItemKeyword>();

    /// <summary> Cast and crew. </summary>
    public DbSet<Person> People => Set<Person>();

    /// <summary> Cast and crew credits on movies and shows. </summary>
    public DbSet<Credit> Credits => Set<Credit>();

    /// <summary> Track performer links. </summary>
    public DbSet<TrackArtist> TrackArtists => Set<TrackArtist>();

    /******************************************************************
     *  Accounts
     ******************************************************************/

    /// <summary> Households. </summary>
    public DbSet<Household> Households => Set<Household>();

    /// <summary> Player accounts / profiles. </summary>
    public DbSet<PlayerUser> PlayerUsers => Set<PlayerUser>();

    /// <summary> Per-user library allow-lists. </summary>
    public DbSet<PlayerUserLibrary> PlayerUserLibraries => Set<PlayerUserLibrary>();

    /// <summary> Signed-in devices (refresh tokens). </summary>
    public DbSet<PlayerDevice> PlayerDevices => Set<PlayerDevice>();

    /// <summary> Access tokens. </summary>
    public DbSet<PlayerAccessToken> PlayerAccessTokens => Set<PlayerAccessToken>();

    /// <summary> Per-user item state (progress, watched, My List). </summary>
    public DbSet<UserItemState> UserItemStates => Set<UserItemState>();

    /// <summary> Playback history. </summary>
    public DbSet<PlaybackHistory> PlaybackHistory => Set<PlaybackHistory>();

    /// <summary> Titles the watch-history import marked watched, per profile (an un-watch in Snacks is then respected). </summary>
    public DbSet<WatchImportMark> WatchImportMarks => Set<WatchImportMark>();

    /******************************************************************
     *  Extras
     ******************************************************************/

    /// <summary> Generated extras (trickplay sheets, motion previews, resume frames) and their background jobs. </summary>
    public DbSet<MediaAsset> MediaAssets => Set<MediaAsset>();

    /// <summary> Configures tables, keys, relationships (explicit delete behaviours) and indexes. </summary>
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ConfigureLibrary(modelBuilder);
        ConfigureCatalog(modelBuilder);
        ConfigureAccounts(modelBuilder);
        ConfigureExtras(modelBuilder);
    }

    /******************************************************************
     *  Library Configuration
     ******************************************************************/

    private static void ConfigureLibrary(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Library>(entity =>
        {
            entity.ToTable("Libraries");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Name).IsRequired().HasMaxLength(128);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<LibraryKind>());
            entity.Property(e => e.FoldersJson).IsRequired().HasMaxLength(16384);
            entity.Property(e => e.LastScanError).HasMaxLength(2048);
            entity.Property(e => e.LastScanWarning).HasMaxLength(2048);
            entity.Property(e => e.Revision).IsRequired();
        });

        modelBuilder.Entity<LibraryFile>(entity =>
        {
            entity.ToTable("LibraryFiles");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Path).IsRequired().HasMaxLength(4096);
            entity.Property(e => e.PathKey).IsRequired().HasMaxLength(4096);
            entity.Property(e => e.Directory).IsRequired().HasMaxLength(4096);
            entity.Property(e => e.FileName).IsRequired().HasMaxLength(1024);
            entity.Property(e => e.Container).HasMaxLength(64);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<LibraryFileKind>());
            entity.Property(e => e.VideoCodec).HasMaxLength(32);
            entity.Property(e => e.VideoProfile).HasMaxLength(64);
            entity.Property(e => e.PixelFormat).HasMaxLength(32);
            entity.Property(e => e.FieldOrder).HasMaxLength(16);
            entity.Property(e => e.ColorPrimaries).HasMaxLength(32);
            entity.Property(e => e.ColorTransfer).HasMaxLength(32);
            entity.Property(e => e.ColorSpace).HasMaxLength(32);
            entity.Property(e => e.HdrFormat).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<HdrFormat>());
            entity.Property(e => e.Edition).HasMaxLength(128);
            // Bounded so pathological track counts cannot bloat rows (~100 tracks of detail).
            entity.Property(e => e.AudioStreamsJson).HasMaxLength(16384);
            entity.Property(e => e.SubtitleStreamsJson).HasMaxLength(16384);
            entity.Property(e => e.ChaptersJson).HasMaxLength(65536);
            entity.Property(e => e.ProbeError).HasMaxLength(2048);
            entity.Property(e => e.MusicTagsJson).HasMaxLength(16384);

            // Every scan, event and rebind looks files up by their normalized key.
            entity.HasIndex(e => e.PathKey).IsUnique().HasDatabaseName("UX_LibraryFiles_PathKey");
            // Rebind rule (2): missing files in the same directory with the same base name.
            entity.HasIndex(e => e.Directory).HasDatabaseName("IX_LibraryFiles_Directory");
            // Rebind rule (1b): a missing file with the same fingerprint anywhere in the library.
            entity.HasIndex(e => e.Fingerprint).HasDatabaseName("IX_LibraryFiles_Fingerprint");
            // Purge walks files missing longer than the grace period.
            entity.HasIndex(e => e.MissingSince).HasDatabaseName("IX_LibraryFiles_MissingSince");
            // Probe queue: files due for a (re-)probe.
            entity.HasIndex(e => e.NextProbeAt).HasDatabaseName("IX_LibraryFiles_NextProbeAt");
            // Music classification queue: audio files whose disc root still has to be (re-)classified.
            entity.HasIndex(e => e.MusicClassifyDueAt).HasDatabaseName("IX_LibraryFiles_MusicClassifyDueAt");
        });

        modelBuilder.Entity<LibraryFileMember>(entity =>
        {
            entity.ToTable("LibraryFileMembers");
            entity.HasKey(e => new { e.LibraryId, e.LibraryFileId });
            entity.HasIndex(e => e.LibraryFileId).HasDatabaseName("IX_LibraryFileMembers_LibraryFileId");

            entity.HasOne<Library>().WithMany().HasForeignKey(e => e.LibraryId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LibraryFile>().WithMany().HasForeignKey(e => e.LibraryFileId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    /******************************************************************
     *  Catalog Configuration
     ******************************************************************/

    private static void ConfigureCatalog(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CatalogItem>(entity =>
        {
            // The FTS5 search index is maintained by these triggers (raw SQL in the migration,
            // see MediaServerSearchSchema). Declaring them keeps EF from assuming it owns every
            // side effect of a write to this table.
            entity.ToTable("CatalogItems", table =>
            {
                table.HasTrigger(MediaServerSearchSchema.InsertTrigger);
                table.HasTrigger(MediaServerSearchSchema.UpdateTrigger);
                table.HasTrigger(MediaServerSearchSchema.ShowRenameTrigger);
                table.HasTrigger(MediaServerSearchSchema.DeleteTrigger);
            });
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Type).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<CatalogItemType>());
            entity.Property(e => e.Title).IsRequired().HasMaxLength(512);
            entity.Property(e => e.SortTitle).IsRequired().HasMaxLength(512);
            entity.Property(e => e.NormalizedTitle).IsRequired().HasMaxLength(512);
            entity.Property(e => e.OriginalTitle).HasMaxLength(512);
            entity.Property(e => e.ArtistName).HasMaxLength(512);
            entity.Property(e => e.Tagline).HasMaxLength(1024);
            entity.Property(e => e.Overview).HasMaxLength(16384);
            entity.Property(e => e.ContentRating).HasMaxLength(32);
            entity.Property(e => e.RatingCountry).HasMaxLength(8);
            entity.Property(e => e.RatingSystem).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<RatingSystem>());
            entity.Property(e => e.Status).HasMaxLength(64);
            entity.Property(e => e.Studio).HasMaxLength(256);
            entity.Property(e => e.ImdbId).HasMaxLength(32);
            entity.Property(e => e.MusicBrainzId).HasMaxLength(64);
            entity.Property(e => e.MusicBrainzMatchId).HasMaxLength(64);
            entity.Property(e => e.CreditsJson).HasMaxLength(2048);
            entity.Property(e => e.PosterKey).HasMaxLength(64);
            entity.Property(e => e.BackdropKey).HasMaxLength(64);
            entity.Property(e => e.LogoKey).HasMaxLength(64);
            entity.Property(e => e.ThumbKey).HasMaxLength(64);
            entity.Property(e => e.ColorsJson).HasMaxLength(256);
            entity.Property(e => e.ArtworkMetaJson).HasMaxLength(512);
            entity.Property(e => e.BackdropsJson).HasMaxLength(1024);
            entity.Property(e => e.TrailersJson).HasMaxLength(8192);
            entity.Property(e => e.CertificationsJson).HasMaxLength(1024);
            entity.Property(e => e.MetadataLanguage).HasMaxLength(16);
            entity.Property(e => e.MatchState).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<MatchState>());
            entity.Property(e => e.MatchIssue).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<MatchIssue>());
            entity.Property(e => e.MatchNote).HasMaxLength(512);
            entity.Property(e => e.IdentityKey).HasMaxLength(256);

            // Hierarchy: Restrict, never cascade — a delete that would orphan children (and
            // their watch state) fails; merge/purge delete bottom-up.
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.ParentId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.GrandparentId).OnDelete(DeleteBehavior.Restrict);
            // Denormalized pointer to the best version; a purged file clears it.
            entity.HasOne<LibraryFile>().WithMany().HasForeignKey(e => e.DefaultFileId).OnDelete(DeleteBehavior.SetNull);

            // Root identity lookups (merge on collision). Children carry no key.
            entity.HasIndex(e => e.IdentityKey).IsUnique()
                  .HasFilter("\"IdentityKey\" IS NOT NULL")
                  .HasDatabaseName("UX_CatalogItems_IdentityKey");

            // Structural uniqueness per type (stored enum names, see LowercaseEnumConverter).
            entity.HasIndex(e => new { e.ParentId, e.Index }).IsUnique()
                  .HasFilter("\"Type\" = 'season'")
                  .HasDatabaseName("UX_CatalogItems_Season");
            entity.HasIndex(e => new { e.GrandparentId, e.ParentIndex, e.Index }).IsUnique()
                  .HasFilter("\"Type\" = 'episode'")
                  .HasDatabaseName("UX_CatalogItems_Episode");
            entity.HasIndex(e => new { e.ParentId, e.ParentIndex, e.Index, e.NormalizedTitle }).IsUnique()
                  .HasFilter("\"Type\" = 'track'")
                  .HasDatabaseName("UX_CatalogItems_Track");

            // Browse paths: grids by title/added, "new episodes", children in order, show
            // episode lists, TMDB lookups and rating-policy filtering.
            entity.HasIndex(e => new { e.Type, e.IsAvailable, e.SortTitle }).HasDatabaseName("IX_CatalogItems_Type_IsAvailable_SortTitle");
            entity.HasIndex(e => new { e.Type, e.IsAvailable, e.AddedAt }).HasDatabaseName("IX_CatalogItems_Type_IsAvailable_AddedAt");
            entity.HasIndex(e => new { e.Type, e.IsAvailable, e.LastLeafAddedAt }).HasDatabaseName("IX_CatalogItems_Type_IsAvailable_LastLeafAddedAt");
            entity.HasIndex(e => new { e.ParentId, e.ParentIndex, e.Index }).HasDatabaseName("IX_CatalogItems_ParentId_ParentIndex_Index");
            entity.HasIndex(e => e.GrandparentId).HasDatabaseName("IX_CatalogItems_GrandparentId");
            entity.HasIndex(e => e.TmdbId).HasDatabaseName("IX_CatalogItems_TmdbId");
            entity.HasIndex(e => new { e.RatingSystem, e.RatingRank }).HasDatabaseName("IX_CatalogItems_RatingSystem_RatingRank");
            // Matching worker: unmatched items due for a retry.
            entity.HasIndex(e => new { e.MatchState, e.NextMatchAttemptAt }).HasDatabaseName("IX_CatalogItems_MatchState_NextMatchAttemptAt");
            entity.HasIndex(e => e.DefaultFileId).HasDatabaseName("IX_CatalogItems_DefaultFileId");
        });

        modelBuilder.Entity<CatalogItemFile>(entity =>
        {
            entity.ToTable("CatalogItemFiles");
            entity.HasKey(e => new { e.CatalogItemId, e.LibraryFileId });
            entity.HasIndex(e => e.LibraryFileId).HasDatabaseName("IX_CatalogItemFiles_LibraryFileId");

            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<LibraryFile>().WithMany().HasForeignKey(e => e.LibraryFileId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CatalogItemLibrary>(entity =>
        {
            entity.ToTable("CatalogItemLibraries");
            entity.HasKey(e => new { e.LibraryId, e.CatalogItemId });
            entity.HasIndex(e => e.CatalogItemId).HasDatabaseName("IX_CatalogItemLibraries_CatalogItemId");

            entity.HasOne<Library>().WithMany().HasForeignKey(e => e.LibraryId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CatalogItemAlias>(entity =>
        {
            entity.ToTable("CatalogItemAliases");
            entity.HasKey(e => e.OldId);
            entity.Property(e => e.OldId).ValueGeneratedNever();
            entity.HasIndex(e => e.NewId).HasDatabaseName("IX_CatalogItemAliases_NewId");

            // Restrict (fail loud): MergeItems re-points aliases that target the source before deleting
            // it, and purge deletes the aliases of the items it removes.
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.NewId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Genre>(entity =>
        {
            entity.ToTable("Genres");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(128);
            entity.HasIndex(e => e.Name).IsUnique().HasDatabaseName("UX_Genres_Name");
        });

        modelBuilder.Entity<ItemGenre>(entity =>
        {
            entity.ToTable("ItemGenres");
            entity.HasKey(e => new { e.GenreId, e.CatalogItemId });
            entity.HasIndex(e => e.CatalogItemId).HasDatabaseName("IX_ItemGenres_CatalogItemId");

            entity.HasOne<Genre>().WithMany().HasForeignKey(e => e.GenreId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Keyword>(entity =>
        {
            entity.ToTable("Keywords");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(128);
            entity.HasIndex(e => e.TmdbId).IsUnique()
                  .HasFilter("\"TmdbId\" IS NOT NULL")
                  .HasDatabaseName("UX_Keywords_TmdbId");
        });

        modelBuilder.Entity<ItemKeyword>(entity =>
        {
            entity.ToTable("ItemKeywords");
            entity.HasKey(e => new { e.KeywordId, e.CatalogItemId });
            entity.HasIndex(e => e.CatalogItemId).HasDatabaseName("IX_ItemKeywords_CatalogItemId");

            entity.HasOne<Keyword>().WithMany().HasForeignKey(e => e.KeywordId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Person>(entity =>
        {
            entity.ToTable("People");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(256);
            entity.Property(e => e.ProfileKey).HasMaxLength(64);
            entity.HasIndex(e => e.TmdbId).IsUnique()
                  .HasFilter("\"TmdbId\" IS NOT NULL")
                  .HasDatabaseName("UX_People_TmdbId");
        });

        modelBuilder.Entity<Credit>(entity =>
        {
            entity.ToTable("Credits");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Kind).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<CreditKind>());
            entity.Property(e => e.Character).HasMaxLength(512);
            entity.Property(e => e.Job).HasMaxLength(128);

            // Detail pages list an item's cast/crew in billing order; person pages list credits.
            entity.HasIndex(e => new { e.CatalogItemId, e.Kind, e.Order }).HasDatabaseName("IX_Credits_CatalogItemId_Kind_Order");
            entity.HasIndex(e => e.PersonId).HasDatabaseName("IX_Credits_PersonId");

            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Person>().WithMany().HasForeignKey(e => e.PersonId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TrackArtist>(entity =>
        {
            entity.ToTable("TrackArtists");
            entity.HasKey(e => new { e.TrackId, e.ArtistId });
            entity.HasIndex(e => e.ArtistId).HasDatabaseName("IX_TrackArtists_ArtistId");

            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.TrackId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.ArtistId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    /******************************************************************
     *  Accounts Configuration
     ******************************************************************/

    private static void ConfigureAccounts(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Household>(entity =>
        {
            entity.ToTable("Households");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Name).IsRequired().HasMaxLength(128);
        });

        modelBuilder.Entity<PlayerUser>(entity =>
        {
            entity.ToTable("PlayerUsers");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Username).IsRequired().HasMaxLength(64);
            entity.Property(e => e.DisplayName).IsRequired().HasMaxLength(64);
            entity.Property(e => e.PasswordHash).IsRequired().HasMaxLength(256);
            entity.Property(e => e.PinHash).HasMaxLength(256);
            entity.Property(e => e.AvatarColor).HasMaxLength(16);
            entity.Property(e => e.PreferencesJson).HasMaxLength(4096);

            entity.HasIndex(e => e.Username).IsUnique().HasDatabaseName("UX_PlayerUsers_Username");
        });

        modelBuilder.Entity<PlayerUserLibrary>(entity =>
        {
            entity.ToTable("PlayerUserLibraries");
            entity.HasKey(e => new { e.PlayerUserId, e.LibraryId });
            entity.HasIndex(e => e.LibraryId).HasDatabaseName("IX_PlayerUserLibraries_LibraryId");

            entity.HasOne<PlayerUser>().WithMany().HasForeignKey(e => e.PlayerUserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<Library>().WithMany().HasForeignKey(e => e.LibraryId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlayerDevice>(entity =>
        {
            entity.ToTable("PlayerDevices");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Name).IsRequired().HasMaxLength(128);
            entity.Property(e => e.Platform).IsRequired().HasMaxLength(32);
            entity.Property(e => e.RefreshTokenHash).IsRequired().HasMaxLength(128);

            entity.HasIndex(e => e.RefreshTokenHash).IsUnique().HasDatabaseName("UX_PlayerDevices_RefreshTokenHash");
            entity.HasIndex(e => e.PlayerUserId).HasDatabaseName("IX_PlayerDevices_PlayerUserId");

            entity.HasOne<PlayerUser>().WithMany().HasForeignKey(e => e.PlayerUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlayerAccessToken>(entity =>
        {
            entity.ToTable("PlayerAccessTokens");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.TokenHash).IsRequired().HasMaxLength(128);

            entity.HasIndex(e => e.TokenHash).IsUnique().HasDatabaseName("UX_PlayerAccessTokens_TokenHash");
            entity.HasIndex(e => e.PlayerDeviceId).HasDatabaseName("IX_PlayerAccessTokens_PlayerDeviceId");
            entity.HasIndex(e => e.PlayerUserId).HasDatabaseName("IX_PlayerAccessTokens_PlayerUserId");
            // Expired-token sweeps.
            entity.HasIndex(e => e.ExpiresAt).HasDatabaseName("IX_PlayerAccessTokens_ExpiresAt");

            entity.HasOne<PlayerUser>().WithMany().HasForeignKey(e => e.PlayerUserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<PlayerDevice>().WithMany().HasForeignKey(e => e.PlayerDeviceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<UserItemState>(entity =>
        {
            entity.ToTable("UserItemStates");
            entity.HasKey(e => new { e.PlayerUserId, e.CatalogItemId });

            entity.HasIndex(e => e.CatalogItemId).HasDatabaseName("IX_UserItemStates_CatalogItemId");
            // Continue watching / recently played, My List, watched counts.
            entity.HasIndex(e => new { e.PlayerUserId, e.LastPlayedAt }).HasDatabaseName("IX_UserItemStates_PlayerUserId_LastPlayedAt");
            entity.HasIndex(e => new { e.PlayerUserId, e.MyListAddedAt })
                  .HasFilter("\"InMyList\" = 1")
                  .HasDatabaseName("IX_UserItemStates_PlayerUserId_MyListAddedAt");
            entity.HasIndex(e => new { e.PlayerUserId, e.Completed }).HasDatabaseName("IX_UserItemStates_PlayerUserId_Completed");
            entity.HasIndex(e => e.LastFileId).HasDatabaseName("IX_UserItemStates_LastFileId");

            entity.HasOne<PlayerUser>().WithMany().HasForeignKey(e => e.PlayerUserId).OnDelete(DeleteBehavior.Cascade);
            // Watch state is never deleted by a catalog delete — merges move it first.
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<LibraryFile>().WithMany().HasForeignKey(e => e.LastFileId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<WatchImportMark>(entity =>
        {
            entity.ToTable("WatchImportMarks");
            entity.HasKey(e => new { e.PlayerUserId, e.CatalogItemId });
            entity.Property(e => e.Source).IsRequired().HasMaxLength(16);
            entity.HasIndex(e => e.CatalogItemId).HasDatabaseName("IX_WatchImportMarks_CatalogItemId");

            // A pure record of what an import did: it goes with its profile or title (a merged title loses its mark, so only
            // its un-watch protection, never any watch state).
            entity.HasOne<PlayerUser>().WithMany().HasForeignKey(e => e.PlayerUserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PlaybackHistory>(entity =>
        {
            entity.ToTable("PlaybackHistory");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.TitleSnapshot).IsRequired().HasMaxLength(1024);
            entity.Property(e => e.PlayMethod).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<PlayMethod>());
            entity.Property(e => e.VideoNode).HasMaxLength(128);

            entity.HasIndex(e => new { e.PlayerUserId, e.StartedAt }).HasDatabaseName("IX_PlaybackHistory_PlayerUserId_StartedAt");
            entity.HasIndex(e => e.CatalogItemId).HasDatabaseName("IX_PlaybackHistory_CatalogItemId");
            entity.HasIndex(e => e.LibraryFileId).HasDatabaseName("IX_PlaybackHistory_LibraryFileId");
            entity.HasIndex(e => e.DeviceId).HasDatabaseName("IX_PlaybackHistory_DeviceId");

            entity.HasOne<PlayerUser>().WithMany().HasForeignKey(e => e.PlayerUserId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<LibraryFile>().WithMany().HasForeignKey(e => e.LibraryFileId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<PlayerDevice>().WithMany().HasForeignKey(e => e.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
    }
    /******************************************************************
     *  Extras Configuration
     ******************************************************************/

    private static void ConfigureExtras(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MediaAsset>(entity =>
        {
            entity.ToTable("MediaAssets");
            entity.HasKey(e => e.Id);

            entity.Property(e => e.Kind).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<MediaAssetKind>());
            entity.Property(e => e.State).IsRequired().HasMaxLength(16).HasConversion(new LowercaseEnumConverter<MediaAssetState>());
            entity.Property(e => e.ContentKey).IsRequired().HasMaxLength(64);
            entity.Property(e => e.UrlKey).HasMaxLength(64);
            entity.Property(e => e.ParamsJson).IsRequired().HasMaxLength(4096);
            entity.Property(e => e.Error).HasMaxLength(1024);
            entity.Property(e => e.ArtworkKey).HasMaxLength(64);

            entity.HasIndex(e => e.ContentKey).IsUnique().HasDatabaseName("UX_MediaAssets_ContentKey");
            entity.HasIndex(e => e.UrlKey).IsUnique().HasDatabaseName("UX_MediaAssets_UrlKey");
            // The job queue at start, the maintenance sweep and the admin view.
            entity.HasIndex(e => new { e.Kind, e.State }).HasDatabaseName("IX_MediaAssets_Kind_State");
            entity.HasIndex(e => e.LibraryFileId).HasDatabaseName("IX_MediaAssets_LibraryFileId");
            // Least-recently-used eviction per kind.
            entity.HasIndex(e => new { e.Kind, e.LastServedAt }).HasDatabaseName("IX_MediaAssets_Kind_LastServedAt");
            entity.HasIndex(e => e.CatalogItemId).HasDatabaseName("IX_MediaAssets_CatalogItemId");
            // A profile's resume frame of a title (the userState read; also the PlayerUserId foreign key's index).
            entity.HasIndex(e => new { e.PlayerUserId, e.CatalogItemId }).HasDatabaseName("IX_MediaAssets_PlayerUserId_CatalogItemId");

            // A purged file takes its extras with it (the files are swept by the media-job service's maintenance).
            entity.HasOne<LibraryFile>().WithMany().HasForeignKey(e => e.LibraryFileId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<CatalogItem>().WithMany().HasForeignKey(e => e.CatalogItemId).OnDelete(DeleteBehavior.SetNull);
            entity.HasOne<PlayerUser>().WithMany().HasForeignKey(e => e.PlayerUserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
