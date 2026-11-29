using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Snacks.MediaServer.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Genres",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Genres", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Households",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Households", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Keywords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TmdbId = table.Column<int>(type: "INTEGER", nullable: true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Keywords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Libraries",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    FoldersJson = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: false),
                    ScanIntervalMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    TrickplayEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastScanStartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastScanCompletedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastScanError = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    LastScanWarning = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    Revision = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Libraries", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "LibraryFiles",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Path = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    PathKey = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    Directory = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    FileName = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    Size = table.Column<long>(type: "INTEGER", nullable: false),
                    Mtime = table.Column<long>(type: "INTEGER", nullable: false),
                    Fingerprint = table.Column<long>(type: "INTEGER", nullable: true),
                    Container = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    DurationSeconds = table.Column<double>(type: "REAL", nullable: true),
                    Bitrate = table.Column<long>(type: "INTEGER", nullable: true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    VideoCodec = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    VideoProfile = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    VideoLevel = table.Column<int>(type: "INTEGER", nullable: true),
                    Width = table.Column<int>(type: "INTEGER", nullable: true),
                    Height = table.Column<int>(type: "INTEGER", nullable: true),
                    SarNum = table.Column<int>(type: "INTEGER", nullable: true),
                    SarDen = table.Column<int>(type: "INTEGER", nullable: true),
                    BitDepth = table.Column<int>(type: "INTEGER", nullable: true),
                    PixelFormat = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    FrameRate = table.Column<double>(type: "REAL", nullable: true),
                    ColorPrimaries = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    ColorTransfer = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    ColorSpace = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    HdrFormat = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    DolbyVisionProfile = table.Column<int>(type: "INTEGER", nullable: true),
                    DolbyVisionCompatibility = table.Column<int>(type: "INTEGER", nullable: true),
                    Rotation = table.Column<int>(type: "INTEGER", nullable: true),
                    FieldOrder = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    Edition = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    AudioStreamsJson = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: true),
                    SubtitleStreamsJson = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: true),
                    ChaptersJson = table.Column<string>(type: "TEXT", maxLength: 65536, nullable: true),
                    StartTimeSeconds = table.Column<double>(type: "REAL", nullable: true),
                    AddedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ProbedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ProbeError = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: true),
                    ProbeAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    NextProbeAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    MusicTagsJson = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: true),
                    MusicClassifyDueAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    SidecarSignature = table.Column<long>(type: "INTEGER", nullable: false),
                    IsExternalOutput = table.Column<bool>(type: "INTEGER", nullable: false),
                    MissingSince = table.Column<DateTime>(type: "TEXT", nullable: true),
                    IsStackedPart = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LibraryFiles", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "People",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TmdbId = table.Column<int>(type: "INTEGER", nullable: true),
                    Name = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    ProfileKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_People", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlayerUsers",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Username = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    DisplayName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                    PinHash = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    AvatarColor = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    IsHouseholdProfile = table.Column<bool>(type: "INTEGER", nullable: false),
                    MaxMovieRank = table.Column<int>(type: "INTEGER", nullable: true),
                    MaxTvRank = table.Column<int>(type: "INTEGER", nullable: true),
                    AllowUnrated = table.Column<bool>(type: "INTEGER", nullable: false),
                    AllLibraries = table.Column<bool>(type: "INTEGER", nullable: false),
                    PreferencesJson = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: true),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Version = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlayerUsers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "CatalogItems",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Type = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    ParentId = table.Column<int>(type: "INTEGER", nullable: true),
                    GrandparentId = table.Column<int>(type: "INTEGER", nullable: true),
                    Index = table.Column<int>(type: "INTEGER", nullable: true),
                    ParentIndex = table.Column<int>(type: "INTEGER", nullable: true),
                    Title = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    SortTitle = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    NormalizedTitle = table.Column<string>(type: "TEXT", maxLength: 512, nullable: false),
                    OriginalTitle = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    ArtistName = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    Tagline = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    Overview = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: true),
                    Year = table.Column<int>(type: "INTEGER", nullable: true),
                    ReleaseDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    LastAirDate = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    RuntimeMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    ContentRating = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    RatingCountry = table.Column<string>(type: "TEXT", maxLength: 8, nullable: true),
                    RatingSystem = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    RatingRank = table.Column<int>(type: "INTEGER", nullable: true),
                    CommunityRating = table.Column<double>(type: "REAL", nullable: true),
                    CommunityRatingVotes = table.Column<int>(type: "INTEGER", nullable: true),
                    Status = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Studio = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    TmdbId = table.Column<int>(type: "INTEGER", nullable: true),
                    ImdbId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    TvdbId = table.Column<int>(type: "INTEGER", nullable: true),
                    MusicBrainzId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    CollectionTmdbId = table.Column<int>(type: "INTEGER", nullable: true),
                    PosterKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    BackdropKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    LogoKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ThumbKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ColorsJson = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    ArtworkMetaJson = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    BackdropsJson = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    TrailersJson = table.Column<string>(type: "TEXT", maxLength: 8192, nullable: true),
                    CertificationsJson = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    MetadataLanguage = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    MatchState = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    MatchLocked = table.Column<bool>(type: "INTEGER", nullable: false),
                    MatchAttempts = table.Column<int>(type: "INTEGER", nullable: false),
                    NextMatchAttemptAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    MatchIssue = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    MatchNote = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    IdentityKey = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    IsAvailable = table.Column<bool>(type: "INTEGER", nullable: false),
                    LeafCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastLeafAddedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    DefaultFileId = table.Column<int>(type: "INTEGER", nullable: true),
                    DurationSeconds = table.Column<double>(type: "REAL", nullable: true),
                    BadgesMask = table.Column<int>(type: "INTEGER", nullable: false),
                    AddedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    MetadataRefreshedAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_CatalogItems_CatalogItems_GrandparentId",
                        column: x => x.GrandparentId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CatalogItems_CatalogItems_ParentId",
                        column: x => x.ParentId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_CatalogItems_LibraryFiles_DefaultFileId",
                        column: x => x.DefaultFileId,
                        principalTable: "LibraryFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "LibraryFileMembers",
                columns: table => new
                {
                    LibraryId = table.Column<int>(type: "INTEGER", nullable: false),
                    LibraryFileId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_LibraryFileMembers", x => new { x.LibraryId, x.LibraryFileId });
                    table.ForeignKey(
                        name: "FK_LibraryFileMembers_Libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "Libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_LibraryFileMembers_LibraryFiles_LibraryFileId",
                        column: x => x.LibraryFileId,
                        principalTable: "LibraryFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PlayerDevices",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PlayerUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Platform = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RefreshTokenHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    HouseholdScoped = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LastSeenAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    Version = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlayerDevices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlayerDevices_PlayerUsers_PlayerUserId",
                        column: x => x.PlayerUserId,
                        principalTable: "PlayerUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PlayerUserLibraries",
                columns: table => new
                {
                    PlayerUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    LibraryId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlayerUserLibraries", x => new { x.PlayerUserId, x.LibraryId });
                    table.ForeignKey(
                        name: "FK_PlayerUserLibraries_Libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "Libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PlayerUserLibraries_PlayerUsers_PlayerUserId",
                        column: x => x.PlayerUserId,
                        principalTable: "PlayerUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CatalogItemAliases",
                columns: table => new
                {
                    OldId = table.Column<int>(type: "INTEGER", nullable: false),
                    NewId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogItemAliases", x => x.OldId);
                    table.ForeignKey(
                        name: "FK_CatalogItemAliases_CatalogItems_NewId",
                        column: x => x.NewId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "CatalogItemFiles",
                columns: table => new
                {
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    LibraryFileId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogItemFiles", x => new { x.CatalogItemId, x.LibraryFileId });
                    table.ForeignKey(
                        name: "FK_CatalogItemFiles_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CatalogItemFiles_LibraryFiles_LibraryFileId",
                        column: x => x.LibraryFileId,
                        principalTable: "LibraryFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "CatalogItemLibraries",
                columns: table => new
                {
                    LibraryId = table.Column<int>(type: "INTEGER", nullable: false),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CatalogItemLibraries", x => new { x.LibraryId, x.CatalogItemId });
                    table.ForeignKey(
                        name: "FK_CatalogItemLibraries_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_CatalogItemLibraries_Libraries_LibraryId",
                        column: x => x.LibraryId,
                        principalTable: "Libraries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Credits",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    PersonId = table.Column<int>(type: "INTEGER", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Character = table.Column<string>(type: "TEXT", maxLength: 512, nullable: true),
                    Job = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Order = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Credits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Credits_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_Credits_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ItemGenres",
                columns: table => new
                {
                    GenreId = table.Column<int>(type: "INTEGER", nullable: false),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ItemGenres", x => new { x.GenreId, x.CatalogItemId });
                    table.ForeignKey(
                        name: "FK_ItemGenres_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ItemGenres_Genres_GenreId",
                        column: x => x.GenreId,
                        principalTable: "Genres",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ItemKeywords",
                columns: table => new
                {
                    KeywordId = table.Column<int>(type: "INTEGER", nullable: false),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ItemKeywords", x => new { x.KeywordId, x.CatalogItemId });
                    table.ForeignKey(
                        name: "FK_ItemKeywords_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ItemKeywords_Keywords_KeywordId",
                        column: x => x.KeywordId,
                        principalTable: "Keywords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MediaAssets",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    LibraryFileId = table.Column<int>(type: "INTEGER", nullable: false),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: true),
                    PlayerUserId = table.Column<int>(type: "INTEGER", nullable: true),
                    ContentKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    FileSize = table.Column<long>(type: "INTEGER", nullable: false),
                    FileMtime = table.Column<long>(type: "INTEGER", nullable: false),
                    TimelineShift = table.Column<double>(type: "REAL", nullable: false),
                    GeneratorVersion = table.Column<int>(type: "INTEGER", nullable: false),
                    State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Priority = table.Column<int>(type: "INTEGER", nullable: false),
                    ParamsJson = table.Column<string>(type: "TEXT", maxLength: 4096, nullable: false),
                    UrlKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    Progress = table.Column<int>(type: "INTEGER", nullable: false),
                    Units = table.Column<int>(type: "INTEGER", nullable: false),
                    Bytes = table.Column<long>(type: "INTEGER", nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Error = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: true),
                    RequestedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ReadyAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastServedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    RetryAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ArtworkKey = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    PositionSeconds = table.Column<double>(type: "REAL", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MediaAssets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MediaAssets_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_MediaAssets_LibraryFiles_LibraryFileId",
                        column: x => x.LibraryFileId,
                        principalTable: "LibraryFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_MediaAssets_PlayerUsers_PlayerUserId",
                        column: x => x.PlayerUserId,
                        principalTable: "PlayerUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TrackArtists",
                columns: table => new
                {
                    TrackId = table.Column<int>(type: "INTEGER", nullable: false),
                    ArtistId = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TrackArtists", x => new { x.TrackId, x.ArtistId });
                    table.ForeignKey(
                        name: "FK_TrackArtists_CatalogItems_ArtistId",
                        column: x => x.ArtistId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_TrackArtists_CatalogItems_TrackId",
                        column: x => x.TrackId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "UserItemStates",
                columns: table => new
                {
                    PlayerUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    PositionSeconds = table.Column<double>(type: "REAL", nullable: false),
                    Completed = table.Column<bool>(type: "INTEGER", nullable: false),
                    PlayCount = table.Column<int>(type: "INTEGER", nullable: false),
                    LastPlayedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    LastFileId = table.Column<int>(type: "INTEGER", nullable: true),
                    InMyList = table.Column<bool>(type: "INTEGER", nullable: false),
                    MyListAddedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    HiddenFromContinueAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserItemStates", x => new { x.PlayerUserId, x.CatalogItemId });
                    table.ForeignKey(
                        name: "FK_UserItemStates_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_UserItemStates_LibraryFiles_LastFileId",
                        column: x => x.LastFileId,
                        principalTable: "LibraryFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_UserItemStates_PlayerUsers_PlayerUserId",
                        column: x => x.PlayerUserId,
                        principalTable: "PlayerUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PlaybackHistory",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    PlayerUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    CatalogItemId = table.Column<int>(type: "INTEGER", nullable: false),
                    TitleSnapshot = table.Column<string>(type: "TEXT", maxLength: 1024, nullable: false),
                    LibraryFileId = table.Column<int>(type: "INTEGER", nullable: true),
                    DeviceId = table.Column<int>(type: "INTEGER", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    StartPosition = table.Column<double>(type: "REAL", nullable: false),
                    EndPosition = table.Column<double>(type: "REAL", nullable: true),
                    Completed = table.Column<bool>(type: "INTEGER", nullable: false),
                    PlayMethod = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    VideoNode = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlaybackHistory", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlaybackHistory_CatalogItems_CatalogItemId",
                        column: x => x.CatalogItemId,
                        principalTable: "CatalogItems",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PlaybackHistory_LibraryFiles_LibraryFileId",
                        column: x => x.LibraryFileId,
                        principalTable: "LibraryFiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PlaybackHistory_PlayerDevices_DeviceId",
                        column: x => x.DeviceId,
                        principalTable: "PlayerDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PlaybackHistory_PlayerUsers_PlayerUserId",
                        column: x => x.PlayerUserId,
                        principalTable: "PlayerUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PlayerAccessTokens",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    TokenHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    PlayerUserId = table.Column<int>(type: "INTEGER", nullable: false),
                    PlayerDeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    PinVerified = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlayerAccessTokens", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlayerAccessTokens_PlayerDevices_PlayerDeviceId",
                        column: x => x.PlayerDeviceId,
                        principalTable: "PlayerDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PlayerAccessTokens_PlayerUsers_PlayerUserId",
                        column: x => x.PlayerUserId,
                        principalTable: "PlayerUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItemAliases_NewId",
                table: "CatalogItemAliases",
                column: "NewId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItemFiles_LibraryFileId",
                table: "CatalogItemFiles",
                column: "LibraryFileId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItemLibraries_CatalogItemId",
                table: "CatalogItemLibraries",
                column: "CatalogItemId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_DefaultFileId",
                table: "CatalogItems",
                column: "DefaultFileId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_GrandparentId",
                table: "CatalogItems",
                column: "GrandparentId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_MatchState_NextMatchAttemptAt",
                table: "CatalogItems",
                columns: new[] { "MatchState", "NextMatchAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_ParentId_ParentIndex_Index",
                table: "CatalogItems",
                columns: new[] { "ParentId", "ParentIndex", "Index" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_RatingSystem_RatingRank",
                table: "CatalogItems",
                columns: new[] { "RatingSystem", "RatingRank" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_TmdbId",
                table: "CatalogItems",
                column: "TmdbId");

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_Type_IsAvailable_AddedAt",
                table: "CatalogItems",
                columns: new[] { "Type", "IsAvailable", "AddedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_Type_IsAvailable_LastLeafAddedAt",
                table: "CatalogItems",
                columns: new[] { "Type", "IsAvailable", "LastLeafAddedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_CatalogItems_Type_IsAvailable_SortTitle",
                table: "CatalogItems",
                columns: new[] { "Type", "IsAvailable", "SortTitle" });

            migrationBuilder.CreateIndex(
                name: "UX_CatalogItems_Episode",
                table: "CatalogItems",
                columns: new[] { "GrandparentId", "ParentIndex", "Index" },
                unique: true,
                filter: "\"Type\" = 'episode'");

            migrationBuilder.CreateIndex(
                name: "UX_CatalogItems_IdentityKey",
                table: "CatalogItems",
                column: "IdentityKey",
                unique: true,
                filter: "\"IdentityKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UX_CatalogItems_Season",
                table: "CatalogItems",
                columns: new[] { "ParentId", "Index" },
                unique: true,
                filter: "\"Type\" = 'season'");

            migrationBuilder.CreateIndex(
                name: "UX_CatalogItems_Track",
                table: "CatalogItems",
                columns: new[] { "ParentId", "ParentIndex", "Index", "NormalizedTitle" },
                unique: true,
                filter: "\"Type\" = 'track'");

            migrationBuilder.CreateIndex(
                name: "IX_Credits_CatalogItemId_Kind_Order",
                table: "Credits",
                columns: new[] { "CatalogItemId", "Kind", "Order" });

            migrationBuilder.CreateIndex(
                name: "IX_Credits_PersonId",
                table: "Credits",
                column: "PersonId");

            migrationBuilder.CreateIndex(
                name: "UX_Genres_Name",
                table: "Genres",
                column: "Name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ItemGenres_CatalogItemId",
                table: "ItemGenres",
                column: "CatalogItemId");

            migrationBuilder.CreateIndex(
                name: "IX_ItemKeywords_CatalogItemId",
                table: "ItemKeywords",
                column: "CatalogItemId");

            migrationBuilder.CreateIndex(
                name: "UX_Keywords_TmdbId",
                table: "Keywords",
                column: "TmdbId",
                unique: true,
                filter: "\"TmdbId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFileMembers_LibraryFileId",
                table: "LibraryFileMembers",
                column: "LibraryFileId");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFiles_Directory",
                table: "LibraryFiles",
                column: "Directory");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFiles_Fingerprint",
                table: "LibraryFiles",
                column: "Fingerprint");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFiles_MissingSince",
                table: "LibraryFiles",
                column: "MissingSince");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFiles_MusicClassifyDueAt",
                table: "LibraryFiles",
                column: "MusicClassifyDueAt");

            migrationBuilder.CreateIndex(
                name: "IX_LibraryFiles_NextProbeAt",
                table: "LibraryFiles",
                column: "NextProbeAt");

            migrationBuilder.CreateIndex(
                name: "UX_LibraryFiles_PathKey",
                table: "LibraryFiles",
                column: "PathKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_CatalogItemId",
                table: "MediaAssets",
                column: "CatalogItemId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_Kind_LastServedAt",
                table: "MediaAssets",
                columns: new[] { "Kind", "LastServedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_Kind_State",
                table: "MediaAssets",
                columns: new[] { "Kind", "State" });

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_LibraryFileId",
                table: "MediaAssets",
                column: "LibraryFileId");

            migrationBuilder.CreateIndex(
                name: "IX_MediaAssets_PlayerUserId_CatalogItemId",
                table: "MediaAssets",
                columns: new[] { "PlayerUserId", "CatalogItemId" });

            migrationBuilder.CreateIndex(
                name: "UX_MediaAssets_ContentKey",
                table: "MediaAssets",
                column: "ContentKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_MediaAssets_UrlKey",
                table: "MediaAssets",
                column: "UrlKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_People_TmdbId",
                table: "People",
                column: "TmdbId",
                unique: true,
                filter: "\"TmdbId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PlaybackHistory_CatalogItemId",
                table: "PlaybackHistory",
                column: "CatalogItemId");

            migrationBuilder.CreateIndex(
                name: "IX_PlaybackHistory_DeviceId",
                table: "PlaybackHistory",
                column: "DeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_PlaybackHistory_LibraryFileId",
                table: "PlaybackHistory",
                column: "LibraryFileId");

            migrationBuilder.CreateIndex(
                name: "IX_PlaybackHistory_PlayerUserId_StartedAt",
                table: "PlaybackHistory",
                columns: new[] { "PlayerUserId", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PlayerAccessTokens_ExpiresAt",
                table: "PlayerAccessTokens",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_PlayerAccessTokens_PlayerDeviceId",
                table: "PlayerAccessTokens",
                column: "PlayerDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_PlayerAccessTokens_PlayerUserId",
                table: "PlayerAccessTokens",
                column: "PlayerUserId");

            migrationBuilder.CreateIndex(
                name: "UX_PlayerAccessTokens_TokenHash",
                table: "PlayerAccessTokens",
                column: "TokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlayerDevices_PlayerUserId",
                table: "PlayerDevices",
                column: "PlayerUserId");

            migrationBuilder.CreateIndex(
                name: "UX_PlayerDevices_RefreshTokenHash",
                table: "PlayerDevices",
                column: "RefreshTokenHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlayerUserLibraries_LibraryId",
                table: "PlayerUserLibraries",
                column: "LibraryId");

            migrationBuilder.CreateIndex(
                name: "UX_PlayerUsers_Username",
                table: "PlayerUsers",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TrackArtists_ArtistId",
                table: "TrackArtists",
                column: "ArtistId");

            migrationBuilder.CreateIndex(
                name: "IX_UserItemStates_CatalogItemId",
                table: "UserItemStates",
                column: "CatalogItemId");

            migrationBuilder.CreateIndex(
                name: "IX_UserItemStates_LastFileId",
                table: "UserItemStates",
                column: "LastFileId");

            migrationBuilder.CreateIndex(
                name: "IX_UserItemStates_PlayerUserId_Completed",
                table: "UserItemStates",
                columns: new[] { "PlayerUserId", "Completed" });

            migrationBuilder.CreateIndex(
                name: "IX_UserItemStates_PlayerUserId_LastPlayedAt",
                table: "UserItemStates",
                columns: new[] { "PlayerUserId", "LastPlayedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_UserItemStates_PlayerUserId_MyListAddedAt",
                table: "UserItemStates",
                columns: new[] { "PlayerUserId", "MyListAddedAt" },
                filter: "\"InMyList\" = 1");

            // Full-text search (MediaServerSearchSchema names them): an FTS5 table and the triggers that keep it in sync with
            // CatalogItems — EF does not model virtual tables or triggers. Frozen as text here, so editing the schema
            // class can never change what this shipped migration does (MediaServerMigrationGoldenTests holds a copy).
            migrationBuilder.Sql("CREATE VIRTUAL TABLE \"CatalogItemSearch\" USING fts5(\"Title\", \"OriginalTitle\", \"ArtistName\", \"SeriesTitle\", tokenize = 'unicode61 remove_diacritics 2', prefix = '2 3');");
            migrationBuilder.Sql("CREATE TRIGGER \"TR_CatalogItems_Search_Insert\" AFTER INSERT ON \"CatalogItems\" BEGIN INSERT INTO \"CatalogItemSearch\" (rowid, \"Title\", \"OriginalTitle\", \"ArtistName\", \"SeriesTitle\") VALUES (NEW.\"Id\", NEW.\"Title\", NEW.\"OriginalTitle\", NEW.\"ArtistName\", CASE WHEN NEW.\"Type\" = 'episode' THEN (SELECT s.\"Title\" FROM \"CatalogItems\" AS s WHERE s.\"Id\" = NEW.\"GrandparentId\") END); END;");
            migrationBuilder.Sql("CREATE TRIGGER \"TR_CatalogItems_Search_Update\" AFTER UPDATE OF \"Title\", \"OriginalTitle\", \"ArtistName\", \"Type\", \"GrandparentId\" ON \"CatalogItems\" BEGIN DELETE FROM \"CatalogItemSearch\" WHERE rowid = OLD.\"Id\"; INSERT INTO \"CatalogItemSearch\" (rowid, \"Title\", \"OriginalTitle\", \"ArtistName\", \"SeriesTitle\") VALUES (NEW.\"Id\", NEW.\"Title\", NEW.\"OriginalTitle\", NEW.\"ArtistName\", CASE WHEN NEW.\"Type\" = 'episode' THEN (SELECT s.\"Title\" FROM \"CatalogItems\" AS s WHERE s.\"Id\" = NEW.\"GrandparentId\") END); END;");
            migrationBuilder.Sql("CREATE TRIGGER \"TR_CatalogItems_Search_ShowRename\" AFTER UPDATE OF \"Title\" ON \"CatalogItems\" WHEN NEW.\"Type\" = 'show' AND NEW.\"Title\" IS NOT OLD.\"Title\" BEGIN UPDATE \"CatalogItemSearch\" SET \"SeriesTitle\" = NEW.\"Title\" WHERE rowid IN (SELECT e.\"Id\" FROM \"CatalogItems\" AS e WHERE e.\"GrandparentId\" = NEW.\"Id\" AND e.\"Type\" = 'episode'); END;");
            migrationBuilder.Sql("CREATE TRIGGER \"TR_CatalogItems_Search_Delete\" AFTER DELETE ON \"CatalogItems\" BEGIN DELETE FROM \"CatalogItemSearch\" WHERE rowid = OLD.\"Id\"; END;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // The search triggers and FTS table, frozen as text (see Up).
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_Delete\";");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_ShowRename\";");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_Update\";");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS \"TR_CatalogItems_Search_Insert\";");
            migrationBuilder.Sql("DROP TABLE IF EXISTS \"CatalogItemSearch\";");

            migrationBuilder.DropTable(
                name: "CatalogItemAliases");

            migrationBuilder.DropTable(
                name: "CatalogItemFiles");

            migrationBuilder.DropTable(
                name: "CatalogItemLibraries");

            migrationBuilder.DropTable(
                name: "Credits");

            migrationBuilder.DropTable(
                name: "Households");

            migrationBuilder.DropTable(
                name: "ItemGenres");

            migrationBuilder.DropTable(
                name: "ItemKeywords");

            migrationBuilder.DropTable(
                name: "LibraryFileMembers");

            migrationBuilder.DropTable(
                name: "MediaAssets");

            migrationBuilder.DropTable(
                name: "PlaybackHistory");

            migrationBuilder.DropTable(
                name: "PlayerAccessTokens");

            migrationBuilder.DropTable(
                name: "PlayerUserLibraries");

            migrationBuilder.DropTable(
                name: "TrackArtists");

            migrationBuilder.DropTable(
                name: "UserItemStates");

            migrationBuilder.DropTable(
                name: "People");

            migrationBuilder.DropTable(
                name: "Genres");

            migrationBuilder.DropTable(
                name: "Keywords");

            migrationBuilder.DropTable(
                name: "PlayerDevices");

            migrationBuilder.DropTable(
                name: "Libraries");

            migrationBuilder.DropTable(
                name: "CatalogItems");

            migrationBuilder.DropTable(
                name: "PlayerUsers");

            migrationBuilder.DropTable(
                name: "LibraryFiles");
        }
    }
}
