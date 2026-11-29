using Snacks.MediaServer.Library.Classification;

namespace Snacks.MediaServer.Library.Cataloging;

/// <summary> An album the music classifier just bound, with the cover candidates found in its folder. </summary>
/// <param name="AlbumId"> The album item. </param>
/// <param name="ArtistId"> Its album artist item. </param>
/// <param name="Album"> The classification (tracks, <see cref="MusicAlbumClassification.CoverCandidates"/>). </param>
public sealed record BoundMusicAlbum(int AlbumId, int ArtistId, MusicAlbumClassification Album);

/// <summary>
///     Hook the Library area calls after a music folder was classified and committed (gate released): the Catalog area
///     ingests album covers and artist images there (<c>Catalog/Artwork/MusicCoverService</c>). Implementations do their
///     own file and image work outside <see cref="LibraryMutationGate"/>, write in a short session of their own, and
///     never throw (a cover failure must not fail classification); cancellation propagates.
/// </summary>
public interface IMusicAlbumArtwork
{
    /// <summary> Albums of one library were bound (or re-bound) by the classifier. </summary>
    /// <param name="libraryId"> The library. </param>
    /// <param name="albums"> The albums with their cover candidates. </param>
    /// <param name="cancellationToken"> Cancels the work. </param>
    Task AlbumsBoundAsync(int libraryId, IReadOnlyList<BoundMusicAlbum> albums, CancellationToken cancellationToken);
}

/// <summary> Default <see cref="IMusicAlbumArtwork"/> for hosts without the Catalog area: does nothing. </summary>
public sealed class NullMusicAlbumArtwork : IMusicAlbumArtwork
{
    /// <inheritdoc/>
    public Task AlbumsBoundAsync(int libraryId, IReadOnlyList<BoundMusicAlbum> albums, CancellationToken cancellationToken) => Task.CompletedTask;
}
