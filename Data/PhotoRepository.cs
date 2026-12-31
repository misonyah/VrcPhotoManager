using System.IO;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using VrcPhotoManager.Models;
using VrcPhotoManager.Services;

namespace VrcPhotoManager.Data;

public class PhotoRepository
{
    private readonly string _dbPath;

    public PhotoRepository(string dbPath)
    {
        _dbPath = dbPath;
        EnsureDatabaseUpToDate();
    }

    private VrcdnDbContext NewContext() => new(_dbPath);

    /// <summary>
    /// The db predates EF Core (hand-created via raw SQL). If it already has a `photos`
    /// table but no `__EFMigrationsHistory`, this is that legacy db being opened by EF for
    /// the first time: mark the initial migration as already applied (its CREATE TABLE
    /// matches the existing schema exactly) rather than let Migrate() try to recreate
    /// tables that already exist. A brand new install has neither table, so Migrate()
    /// just creates everything fresh with no bootstrapping needed.
    /// </summary>
    private void EnsureDatabaseUpToDate()
    {
        using var context = NewContext();

        bool historyExists = TableExists(context, "__EFMigrationsHistory");
        bool photosExists = TableExists(context, "photos");

        if (!historyExists && photosExists)
        {
            // GetMigrations() returns every migration in chronological order regardless of
            // applied state - the first one defined is always InitialCreate.
            string initialMigrationId = context.Database.GetMigrations().First();

            context.Database.ExecuteSqlRaw("""
                CREATE TABLE "__EFMigrationsHistory" (
                    "MigrationId" TEXT NOT NULL CONSTRAINT "PK___EFMigrationsHistory" PRIMARY KEY,
                    "ProductVersion" TEXT NOT NULL
                )
                """);
            context.Database.ExecuteSqlRaw(
                """INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ({0}, {1})""",
                initialMigrationId, "10.0.10");
        }

        context.Database.Migrate();
        SeedDefaultLibraryAndBackfillPhotos(context);
    }

    private static bool TableExists(VrcdnDbContext context, string tableName)
    {
        using var conn = new SqliteConnection(context.Database.GetConnectionString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name = @name";
        cmd.Parameters.AddWithValue("@name", tableName);
        return (long)cmd.ExecuteScalar()! > 0;
    }

    /// <summary>One-time seed: every install (fresh or upgraded) gets exactly one Library row
    /// for the app's original hardcoded screenshot folder (see MainViewModel.ScanLibraryAsync,
    /// which used to hardcode this path directly - see docs/superpowers/VrcPhotoManager/specs/
    /// 2026-08-23-multi-library-discord-design.md). Every pre-existing Photo row (library_id
    /// still 0, the AddColumn migration's placeholder default) is backfilled to point at it.
    ///
    /// Idempotent via the DefaultLibrarySeeded setting flag, checked instead of "does a
    /// LocalFolder library currently exist" - the latter would silently re-seed a brand new
    /// default library (and re-run on every subsequent app start) whenever the user deliberately
    /// removes it via Settings' Remove Library button (see SettingsWindow.RemoveLibraryButton_Click):
    /// every photo already scanned from the removed library would stay orphaned on its now-
    /// deleted LibraryId (this backfill only re-targets rows still at LibraryId == 0, not rows
    /// pointing at a real-but-now-deleted id), while the removal itself appeared to silently
    /// undo. An upgrade from a version predating this flag still seeds correctly exactly once:
    /// the flag isn't set yet, so this runs, sees the LocalFolder library that older versions'
    /// idempotency check already created, skips creating a duplicate, and then sets the flag so
    /// it never re-evaluates the LocalFolder check again.</summary>
    private static void SeedDefaultLibraryAndBackfillPhotos(VrcdnDbContext context)
    {
        bool alreadySeeded = context.Settings.Any(s => s.Key == SettingsKeys.DefaultLibrarySeeded);
        if (alreadySeeded) return;

        bool anyLocalFolderLibrary = context.Libraries.Any(l => l.Type == Models.LibraryType.LocalFolder);
        if (!anyLocalFolderLibrary)
        {
            string defaultPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "VRChat");
            var seedLibrary = new Models.Library
            {
                Type = Models.LibraryType.LocalFolder,
                LocalPath = defaultPath,
                DisplayName = "VRChat Screenshots",
            };
            context.Libraries.Add(seedLibrary);
            context.SaveChanges();

            context.Photos.Where(p => p.LibraryId == 0)
                .ExecuteUpdate(s => s.SetProperty(p => p.LibraryId, seedLibrary.Id));
        }

        context.Settings.Add(new AppSetting
        {
            Key = SettingsKeys.DefaultLibrarySeeded,
            Value = System.Text.Encoding.UTF8.GetBytes("true"),
        });
        context.SaveChanges();
    }

    public long UpsertLocalFile(string path, long size, double mtime, long libraryId)
    {
        using var context = NewContext();
        var existing = context.Photos.FirstOrDefault(p => p.LocalPath == path);
        if (existing is not null)
        {
            existing.FileSize = size;
            existing.Mtime = mtime;
            context.SaveChanges();
            return existing.Id;
        }

        var photo = new Photo { LocalPath = path, FileSize = size, Mtime = mtime, LibraryId = libraryId };
        context.Photos.Add(photo);
        context.SaveChanges();
        return photo.Id;
    }

    /// <summary>
    /// Deliberately excludes the thumbnail BLOB - loading all of them upfront would defeat
    /// the point of lazy per-row loading. Use GetThumbnail(id) on demand (PhotoViewModel does
    /// this only when a row is actually realized by the virtualizing panel).
    /// </summary>
    /// <summary>Shared by GetAll and GetById - deliberately re-selects into a fresh Photo rather
    /// than returning the tracked entity as-is, purely to exclude the Thumbnail BLOB from the
    /// generated SQL (see GetAll's doc comment). A single shared expression means the two can't
    /// drift out of sync on which columns are included - see the CropOffsetX/Y comment below for
    /// what happened the one time this list was duplicated instead of shared.</summary>
    private static readonly System.Linq.Expressions.Expression<Func<Photo, Photo>> ProjectWithoutThumbnail = p => new Photo
    {
        Id = p.Id,
        LocalPath = p.LocalPath,
        LibraryId = p.LibraryId,
        FileSize = p.FileSize,
        Mtime = p.Mtime,
        Width = p.Width,
        Height = p.Height,
        FileHash = p.FileHash,
        HasThumbnail = p.Thumbnail != null,
        Rating = p.Rating,
        RatingByUser = p.RatingByUser,
        UnsafeScore = p.UnsafeScore,
        ShareDecision = p.ShareDecision,
        AvatarType = p.AvatarType,
        AvatarTypeConfidence = p.AvatarTypeConfidence,
        AvatarCatalogId = p.AvatarCatalogId,
        MetadataScanned = p.MetadataScanned,
        FacesScanned = p.FacesScanned,
        AuthorId = p.AuthorId,
        AuthorDisplayName = p.AuthorDisplayName,
        WorldName = p.WorldName,
        WorldId = p.WorldId,
        WorldNameInferred = p.WorldNameInferred,
        Selected = p.Selected,
        RemoteStatus = p.RemoteStatus,
        RemoteUrl = p.RemoteUrl,
        RemoteId = p.RemoteId,
        UploadedAt = p.UploadedAt,
        UploadCropMode = p.UploadCropMode,
        UploadedFormat = p.UploadedFormat,
        // Previously missing from this explicit projection - object initializers leave
        // unlisted properties at their type default, so every app load/reload silently
        // reset these four to 0/null in memory even though the database had real values.
        // Position (CropOffsetX/Y) looked like it "forgot" itself across a restart while
        // the crop ratio (UploadCropMode, listed above) stayed correct - a real report.
        CropOffsetX = p.CropOffsetX,
        CropOffsetY = p.CropOffsetY,
        CropRatioOverride = p.CropRatioOverride,
        PendingRemovalRemoteId = p.PendingRemovalRemoteId,
        UploadedOffsetX = p.UploadedOffsetX,
        UploadedOffsetY = p.UploadedOffsetY,
        RemoteSourceUrl = p.RemoteSourceUrl,
        RemoteSourceId = p.RemoteSourceId,
        LastAccessedAt = p.LastAccessedAt,
        DiscordChannelId = p.DiscordChannelId,
        PhotographerOverride = p.PhotographerOverride,
        WorldOverride = p.WorldOverride,
        CapturedOverride = p.CapturedOverride,
        RemovedInVrChatAt = p.RemovedInVrChatAt, GalleryApprovedAt = p.GalleryApprovedAt, RejectedInVrChatAt = p.RejectedInVrChatAt,
        GalleryProfileMask = p.GalleryProfileMask,
        Caption = p.Caption,
    };

    public List<Photo> GetAll()
    {
        using var context = NewContext();
        return context.Photos
            .AsNoTracking()
            .OrderBy(p => p.LocalPath)
            .Select(ProjectWithoutThumbnail)
            .ToList();
    }

    /// <summary>Single-photo counterpart to GetAll, for callers that only need one (e.g.
    /// TagFacesWindow's Previous/Next navigation) - not a full-library load just to find one row.
    /// Null if the id no longer exists (photo deleted/moved out from under a stale reference).</summary>
    public Photo? GetById(long id)
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking().Where(p => p.Id == id).Select(ProjectWithoutThumbnail).FirstOrDefault();
    }

    public byte[]? GetThumbnail(long id)
    {
        using var context = NewContext();
        return context.Photos.Where(p => p.Id == id).Select(p => p.Thumbnail).FirstOrDefault();
    }

    public void SetThumbnail(long id, byte[] thumbnail)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s.SetProperty(p => p.Thumbnail, thumbnail));
    }

    public void SetImageDimensions(long id, int width, int height)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.Width, width).SetProperty(p => p.Height, height));
    }

    public void SetFacesScanned(long id)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s.SetProperty(p => p.FacesScanned, true));
    }

    /// <summary>Forgets photos: their rows and everything stored about them. The files are the caller's business.</summary>
    public void DeletePhotos(IReadOnlyCollection<long> ids)
    {
        using var context = NewContext();
        using var transaction = context.Database.BeginTransaction();
        var faces = context.DetectedFaces.Where(f => ids.Contains(f.PhotoId)).Select(f => f.Id);
        context.FaceLabels.Where(l => faces.Contains(l.DetectedFaceId)).ExecuteDelete();
        context.SuggestionLogs.Where(l => faces.Contains(l.DetectedFaceId)).ExecuteDelete();
        context.DetectedFaces.Where(f => ids.Contains(f.PhotoId)).ExecuteDelete();
        context.PersonReferencePhotos.Where(p => ids.Contains(p.PhotoId)).ExecuteDelete();
        context.PhotoPlayers.Where(p => ids.Contains(p.PhotoId)).ExecuteDelete();
        context.GamelogInferredPlayers.Where(p => ids.Contains(p.PhotoId)).ExecuteDelete();
        context.AvatarRegions.Where(r => ids.Contains(r.PhotoId)).ExecuteDelete();
        context.Photos.Where(p => ids.Contains(p.Id)).ExecuteDelete(); // the other tables cascade
        transaction.Commit();
    }

    /// <summary>Stores what the photo file says. No world in it keeps the one already there,
    /// like a name inferred from the gamelog.</summary>
    public void SetVrcxMetadata(
        long id, string? authorId, string? authorDisplayName, string? worldName, string? worldId,
        IEnumerable<(string UserId, string DisplayName)>? players = null)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s
            .SetProperty(p => p.MetadataScanned, true)
            .SetProperty(p => p.AuthorId, authorId)
            .SetProperty(p => p.AuthorDisplayName, authorDisplayName));
        if (worldName is not null)
            context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s
                .SetProperty(p => p.WorldName, worldName)
                .SetProperty(p => p.WorldId, worldId)
                .SetProperty(p => p.WorldNameInferred, false));

        // Replace this photo's stored players (re-scanning shouldn't accumulate duplicates -
        // same idempotency approach as FaceRepository.InsertDetectedFaces).
        context.PhotoPlayers.Where(p => p.PhotoId == id).ExecuteDelete();
        if (players is not null)
        {
            // A photo has recorded or gamelog-inferred players, never both.
            context.GamelogInferredPlayers.Where(p => p.PhotoId == id).ExecuteDelete();
            foreach (var player in players)
            {
                context.PhotoPlayers.Add(new PhotoPlayer { PhotoId = id, UserId = player.UserId, DisplayName = player.DisplayName });
            }
            context.SaveChanges();
        }
    }

    public List<PhotoPlayer> GetPlayersForPhoto(long photoId)
    {
        using var context = NewContext();
        return context.PhotoPlayers.AsNoTracking().Where(p => p.PhotoId == photoId).ToList();
    }

    /// <summary>The gamelog-inferred fallback for a photo with no real PhotoPlayer rows - see
    /// GamelogCorrelationService. Never has rows for a photo that also has real PhotoPlayer
    /// rows (InsertGamelogInferredPlayers only ever targets photos missing player data).</summary>
    public List<GamelogInferredPlayer> GetGamelogInferredPlayersForPhoto(long photoId)
    {
        using var context = NewContext();
        return context.GamelogInferredPlayers.AsNoTracking().Where(p => p.PhotoId == photoId).ToList();
    }

    /// <summary>Player count per photo, from VRCX-recorded world-instance metadata (how many
    /// people were in the instance when the screenshot was taken) - drives the "People in
    /// world" filter. Distinct from FaceRepository's detected-face count, which counts faces
    /// visible in the image itself, not instance occupancy. Unions in gamelog-inferred counts
    /// for photos with no real PhotoPlayer rows - a given photo only ever has one source or the
    /// other (see GetPhotoIdsMissingPlayerData/InsertGamelogInferredPlayers), so there's no
    /// double-counting risk.</summary>
    public Dictionary<long, int> GetPlayerCountsByPhoto()
    {
        using var context = NewContext();
        var counts = context.PhotoPlayers
            .GroupBy(p => p.PhotoId)
            .Select(g => new { PhotoId = g.Key, Count = g.Count() })
            .ToDictionary(x => x.PhotoId, x => x.Count);

        var inferredCounts = context.GamelogInferredPlayers
            .GroupBy(p => p.PhotoId)
            .Select(g => new { PhotoId = g.Key, Count = g.Count() });
        foreach (var row in inferredCounts)
        {
            counts[row.PhotoId] = row.Count;
        }
        return counts;
    }

    /// <summary>Photo ids with zero PhotoPlayer rows - the eligible set for "Cross-reference
    /// Gamelog" (GamelogCorrelationService), which only ever fills in a fallback, never
    /// overwrites/supplements real VRCX-embedded data.</summary>
    public HashSet<long> GetPhotoIdsMissingPlayerData()
    {
        using var context = NewContext();
        var withPlayers = context.PhotoPlayers.Select(p => p.PhotoId).ToHashSet();
        return context.Photos.Select(p => p.Id).AsEnumerable().Where(id => !withPlayers.Contains(id)).ToHashSet();
    }

    /// <summary>Replaces this photo's gamelog-inferred players (re-running the cross-reference
    /// shouldn't accumulate duplicates), same idempotency idiom as InsertDetectedFaces.</summary>
    public void InsertGamelogInferredPlayers(long photoId, IEnumerable<(string UserId, string DisplayName)> players)
    {
        using var context = NewContext();
        context.GamelogInferredPlayers.Where(p => p.PhotoId == photoId).ExecuteDelete();
        foreach (var (userId, displayName) in players)
        {
            context.GamelogInferredPlayers.Add(new GamelogInferredPlayer
            {
                PhotoId = photoId,
                UserId = userId,
                DisplayName = displayName,
            });
        }
        context.SaveChanges();
    }

    /// <summary>Photo ids with no WorldName at all - eligible set for the gamelog world-name
    /// fallback (GamelogCorrelationService.TryGetWorld). Same "only ever fills a gap" contract
    /// as GetPhotoIdsMissingPlayerData.</summary>
    public HashSet<long> GetPhotoIdsMissingWorldName()
    {
        using var context = NewContext();
        return context.Photos.Where(p => p.WorldName == null).Select(p => p.Id).ToHashSet();
    }

    /// <summary>Photo ids already gamelog-inferred (WorldNameInferred) but still missing a
    /// WorldId - a one-time backfill set for photos processed before GamelogCorrelationService
    /// started reading VRCX's world_id column. Distinct from GetPhotoIdsMissingWorldName: those
    /// have no name at all, these have a name but need only the id filled in, via the same
    /// GamelogCorrelationService.TryGetWorld lookup.</summary>
    public HashSet<long> GetPhotoIdsNeedingWorldIdBackfill()
    {
        using var context = NewContext();
        return context.Photos.Where(p => p.WorldNameInferred && p.WorldId == null).Select(p => p.Id).ToHashSet();
    }

    /// <summary>Sets WorldName (and WorldId, when the gamelog happened to record one) from the
    /// gamelog fallback and marks it as inferred (as opposed to VRChat's own embedded PNG
    /// metadata) - see Photo.WorldNameInferred.</summary>
    public void SetWorldNameInferred(long photoId, string worldName, string? worldId)
    {
        using var context = NewContext();
        var photo = context.Photos.First(p => p.Id == photoId);
        photo.WorldName = worldName;
        photo.WorldId = worldId;
        photo.WorldNameInferred = true;
        context.SaveChanges();
    }

    /// <summary>
    /// Every player VRCX has ever recorded, deduped by UserId (a person can be recorded under
    /// different DisplayNames over time if they rename - this keeps the most
    /// recently-recorded name). Pulled into memory for the group-by-latest logic, same
    /// precedent as SyncRemoteMatches' in-memory regex matching - this table is bounded by
    /// total photos scanned, not a runaway size.
    /// </summary>
    public List<(string UserId, string DisplayName)> GetDistinctPlayers()
    {
        using var context = NewContext();
        return context.PhotoPlayers
            .AsNoTracking()
            .OrderByDescending(p => p.Id)
            .Select(p => new { p.UserId, p.DisplayName })
            .AsEnumerable()
            .GroupBy(p => p.UserId)
            .Select(g => (g.Key, g.First().DisplayName))
            .OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Distinct photo count per VrcUserId, across both PhotoPlayers and authored
    /// photos (same "present" definition as GetPhotoIdsForUser) - drives the player-filter
    /// dropdown's "(tagged/in-photos)" annotation. Pulled into memory as flat (UserId, PhotoId)
    /// pairs and unioned per user in C# rather than a SQL-side set union across two tables -
    /// same "small table, load it all" tradeoff already used elsewhere in this class (e.g.
    /// GetAllAliasesGroupedByUser) for tables in the few-thousand-row range.</summary>
    public Dictionary<string, int> GetPresentPhotoCountsByUser()
    {
        using var context = NewContext();
        var byUser = new Dictionary<string, HashSet<long>>();

        foreach (var p in context.PhotoPlayers.AsNoTracking().Select(p => new { p.UserId, p.PhotoId }))
        {
            if (!byUser.TryGetValue(p.UserId, out var set)) byUser[p.UserId] = set = [];
            set.Add(p.PhotoId);
        }
        foreach (var p in context.Photos.AsNoTracking().Where(p => p.AuthorId != null)
            .Select(p => new { UserId = p.AuthorId!, p.Id }))
        {
            if (!byUser.TryGetValue(p.UserId, out var set)) byUser[p.UserId] = set = [];
            set.Add(p.Id);
        }

        return byUser.ToDictionary(kv => kv.Key, kv => kv.Value.Count);
    }

    /// <summary>Photos where VRCX recorded this user as present - either in the embedded
    /// PlayerList (PhotoPlayers) or as the photo's own Author. VRCX's PlayerList doesn't
    /// reliably duplicate the photographer into their own list (found via a real report: 4
    /// photos authored by the local account, with only the other person present in
    /// photo_players) - whoever took the photo was definitionally there, so their authored
    /// photos are unioned in even when the PlayerList metadata omits them. This matters for
    /// both directions of the player filter: without it, filtering *to* yourself misses photos
    /// you took, and filtering yourself *out* (Exclude) wouldn't exclude them either.</summary>
    public HashSet<long> GetPhotoIdsForUser(string vrcUserId)
    {
        using var context = NewContext();
        var playerPhotoIds = context.PhotoPlayers.Where(p => p.UserId == vrcUserId).Select(p => p.PhotoId);
        var authoredPhotoIds = context.Photos.Where(p => p.AuthorId == vrcUserId).Select(p => p.Id);
        return playerPhotoIds.Union(authoredPhotoIds).ToHashSet();
    }

    public void SetFileHash(long id, string hash)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s.SetProperty(p => p.FileHash, hash));
    }

    public void SetSelected(long id, bool selected)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s.SetProperty(p => p.Selected, selected));
    }

    /// <summary>A rating chosen by the user (null clears it).</summary>
    public void SetRating(long id, string? rating)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.Rating, rating).SetProperty(p => p.RatingByUser, rating != null));
    }

    /// <summary>The scanner's result: always records the score, but only fills in a missing rating.</summary>
    public void SetScannerRating(long id, string rating, double unsafeScore)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.Rating, p => p.Rating ?? rating).SetProperty(p => p.UnsafeScore, unsafeScore));
    }

    /// <summary>SharePolicy.Ok, SharePolicy.Never, or null for no decision.</summary>
    public void SetShareDecision(long id, string? decision)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s.SetProperty(p => p.ShareDecision, decision));
    }

    public void SetAvatarType(long id, string? avatarType, long? avatarCatalogId, float confidence)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id).ExecuteUpdate(s => s
            .SetProperty(p => p.AvatarType, avatarType)
            .SetProperty(p => p.AvatarCatalogId, avatarCatalogId)
            .SetProperty(p => p.AvatarTypeConfidence, confidence));
    }

    /// <summary>Distinct avatar types currently present in the library, for the Avatar
    /// filter dropdown - excludes null (unclassified/no-confident-match) since those are
    /// represented as separate fixed filter options, not real class names.</summary>
    public List<string> GetDistinctAvatarTypes()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.AvatarType != null)
            .Select(p => p.AvatarType!)
            .Distinct()
            .OrderBy(t => t)
            .ToList();
    }

    /// <summary>Classified-photo count per avatar type - drives the avatar filter dropdown's
    /// "(N)" annotation, so it reads as how many photos are actually classified into each
    /// bucket rather than just a bare list of type names.</summary>
    public Dictionary<string, int> GetAvatarTypeCounts()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.AvatarType != null)
            .GroupBy(p => p.AvatarType!)
            .Select(g => new { Type = g.Key, Count = g.Count() })
            .ToDictionary(x => x.Type, x => x.Count);
    }

    public HashSet<long> GetPhotoIdsMissingAvatarType()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.AvatarTypeConfidence == null)
            .Select(p => p.Id)
            .ToHashSet();
    }

    /// <summary>Photos that were already classified but scored "no confident match"
    /// (AvatarTypeConfidence set, AvatarType null) - the retry set for ClassifyAvatarsAsync
    /// once a bigger/better model is downloaded, since Plan A's label set grows over time and
    /// today's model won't recognize most of the library on the first pass.</summary>
    public HashSet<long> GetPhotoIdsWithNoConfidentMatch()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.AvatarTypeConfidence != null && p.AvatarType == null)
            .Select(p => p.Id)
            .ToHashSet();
    }

    public void SetRatingByFileName(string fileName, string rating)
    {
        using var context = NewContext();
        // LocalPath is null for a not-yet-cached Discord photo (see Photo.LocalPath) - excluded
        // up front so this stays a plain SQL-side match instead of a client-evaluated dereference.
        context.Photos.Where(p => p.LocalPath != null && p.LocalPath.EndsWith(fileName))
            .ExecuteUpdate(s => s.SetProperty(p => p.Rating, rating));
    }

    /// <summary>Cheap single-row lookup - just RemoteUrl/RemoteId, not a full Photo (no
    /// thumbnail blob etc.) - for a caller that only needs to see whether a specific photo's
    /// remote identity got resolved by a just-run SyncRemoteMatches, without loading the whole
    /// library via GetAll().</summary>
    public (string? RemoteUrl, string? RemoteId) GetRemoteInfo(long id)
    {
        using var context = NewContext();
        var row = context.Photos.AsNoTracking().Where(p => p.Id == id)
            .Select(p => new { p.RemoteUrl, p.RemoteId })
            .First();
        return (row.RemoteUrl, row.RemoteId);
    }

    /// <summary>Every currently-uploaded photo's live URL, pixel dimensions, and world name -
    /// the data source for MainViewModel.UpdateVrcdnIndexAsync's Udon-world index file.
    /// AsNoTracking + a narrow projection (no Thumbnail blob) since this can run against the
    /// whole library. Photos SharePolicy blocks are left out: the index is public.</summary>
    public List<(string Url, int? Width, int? Height, string? WorldName)> GetUploadedPhotoUrlsForIndex()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.RemoteStatus == RemoteStatus.Uploaded && p.RemoteUrl != null)
            .Select(p => new { p.RemoteUrl, p.Width, p.Height, p.WorldName, p.Rating, p.ShareDecision })
            .AsEnumerable()
            .Where(p => SharePolicy.IsAllowed(p.Rating, p.ShareDecision))
            .Select(p => (p.RemoteUrl!, p.Width, p.Height, p.WorldName))
            .ToList();
    }

    public void UpdateRemoteStatus(long id, RemoteStatus status, string? remoteUrl = null, string? remoteId = null, string? uploadedAt = null)
    {
        using var context = NewContext();
        var photo = context.Photos.First(p => p.Id == id);
        photo.RemoteStatus = status;
        photo.RemoteUrl = remoteUrl ?? photo.RemoteUrl;
        photo.RemoteId = remoteId ?? photo.RemoteId;
        photo.UploadedAt = uploadedAt ?? photo.UploadedAt;
        context.SaveChanges();
    }

    /// <summary>Separate from UpdateRemoteStatus (whose null-coalescing update only ever adds
    /// values, never clears them) since this needs to unconditionally set-or-clear: re-uploading
    /// a photo uncropped after a previous cropped upload must actually null this back out, not
    /// silently keep the stale crop label.</summary>
    public void SetUploadCropMode(long id, string? uploadCropMode)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.UploadCropMode, uploadCropMode));
    }

    /// <summary>The image format ("jpg"/"png") this app actually encoded for this photo's
    /// current upload - see Photo.UploadedFormat's doc comment for why this exists (VRCDN's own
    /// RemoteUrl extension isn't a reliable signal of the real format).</summary>
    public void SetUploadedFormat(long id, string? uploadedFormat)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.UploadedFormat, uploadedFormat));
    }

    /// <summary>Every uploaded photo with a remote id and URL, for the gallery export - without the
    /// thumbnail blob, which the export never needs. Photos SharePolicy blocks are left out.</summary>
    public List<Photo> GetGalleryCandidates()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.RemoteStatus == RemoteStatus.Uploaded && p.RemoteUrl != null && p.RemoteId != null
                && p.RemovedInVrChatAt == null && p.RejectedInVrChatAt == null)
            .OrderBy(p => p.Id)
            .Select(p => new Photo
            {
                Id = p.Id, LibraryId = p.LibraryId, LocalPath = p.LocalPath, RemoteSourceUrl = p.RemoteSourceUrl,
                RemoteSourceId = p.RemoteSourceId, DiscordChannelId = p.DiscordChannelId, LastAccessedAt = p.LastAccessedAt,
                FileSize = p.FileSize, Mtime = p.Mtime, Width = p.Width, Height = p.Height, Rating = p.Rating, ShareDecision = p.ShareDecision,
                WorldName = p.WorldName, WorldId = p.WorldId, RemoteStatus = p.RemoteStatus, RemoteUrl = p.RemoteUrl,
                RemoteId = p.RemoteId, UploadCropMode = p.UploadCropMode, UploadedOffsetX = p.UploadedOffsetX,
                UploadedOffsetY = p.UploadedOffsetY, UploadedWidth = p.UploadedWidth, UploadedHeight = p.UploadedHeight,
                AuthorId = p.AuthorId, AuthorDisplayName = p.AuthorDisplayName, PhotographerOverride = p.PhotographerOverride,
                WorldOverride = p.WorldOverride, CapturedOverride = p.CapturedOverride, Caption = p.Caption,
                GalleryApprovedAt = p.GalleryApprovedAt, GalleryProfileMask = p.GalleryProfileMask,
            })
            .AsEnumerable()
            .Where(SharePolicy.IsAllowed)
            .ToList();
    }

    /// <summary>The folder of every local library, by library id.</summary>
    public IReadOnlyDictionary<long, string> GetLocalLibraryRoots()
    {
        using var context = NewContext();
        return context.Libraries.Where(l => l.Type == LibraryType.LocalFolder && l.LocalPath != null).ToDictionary(l => l.Id, l => l.LocalPath!);
    }

    /// <summary>Saves the user's corrections (see PhotoInfo) for all these photos, or for none if it fails.</summary>
    public void SetInfoOverrides(IReadOnlyCollection<long> ids, Services.Gallery.PhotoInfoChange change)
    {
        using var context = NewContext();
        using var transaction = context.Database.BeginTransaction();
        var rows = context.Photos.Where(p => ids.Contains(p.Id));
        if (change.Photographer is { } photographer) rows.ExecuteUpdate(s => s.SetProperty(p => p.PhotographerOverride, photographer.Value));
        if (change.World is { } world) rows.ExecuteUpdate(s => s.SetProperty(p => p.WorldOverride, world.Value));
        if (change.Caption is { } caption) rows.ExecuteUpdate(s => s.SetProperty(p => p.Caption, caption.Value));
        if (change.Captured is { } captured) rows.ExecuteUpdate(s => s.SetProperty(p => p.CapturedOverride, captured.Value));
        transaction.Commit();
    }

    /// <summary>Records what the user decided about gallery photos, in VRChat or (approve) in the app. The newest decision
    /// replaces the older ones.</summary>
    public void SetGalleryDecision(IReadOnlyCollection<long> ids, Services.Gallery.GalleryDecision decision, DateTime utc)
    {
        DateTime? If(Services.Gallery.GalleryDecision d) => decision == d ? utc : null;
        DateTime? removed = If(Services.Gallery.GalleryDecision.Remove), approved = If(Services.Gallery.GalleryDecision.Approve), rejected = If(Services.Gallery.GalleryDecision.Reject);
        using var context = NewContext();
        context.Photos.Where(p => ids.Contains(p.Id)).ExecuteUpdate(s => s.SetProperty(p => p.RemovedInVrChatAt, removed)
            .SetProperty(p => p.GalleryApprovedAt, approved).SetProperty(p => p.RejectedInVrChatAt, rejected));
    }

    /// <summary>Which gallery profiles show these photos (Photo.GalleryProfileMask), all of them or none.</summary>
    public void SetGalleryProfiles(IEnumerable<(long Id, int? Mask)> masks)
    {
        using var context = NewContext();
        using var transaction = context.Database.BeginTransaction();
        foreach (var group in masks.GroupBy(m => m.Mask))
            foreach (long[] ids in group.Select(m => m.Id).Chunk(500))
                context.Photos.Where(p => ids.Contains(p.Id)).ExecuteUpdate(s => s.SetProperty(p => p.GalleryProfileMask, group.Key));
        transaction.Commit();
    }

    /// <summary>Uploaded photos with a URL whose served size is not recorded yet.</summary>
    public List<(long Id, string RemoteUrl)> GetUploadedPhotosMissingSize()
    {
        using var context = NewContext();
        return context.Photos
            .Where(p => p.RemoteStatus == RemoteStatus.Uploaded && p.RemoteUrl != null && p.UploadedWidth == null)
            .OrderBy(p => p.Id)
            .Select(p => new { p.Id, p.RemoteUrl })
            .AsEnumerable()
            .Select(p => (p.Id, p.RemoteUrl!))
            .ToList();
    }

    /// <summary>Records the served pixel size of a photo's upload (see Photo.UploadedWidth).</summary>
    public void SetUploadedSize(long id, int width, int height)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.UploadedWidth, width).SetProperty(p => p.UploadedHeight, height));
    }

    /// <summary>Snapshots CropOffsetX/Y into UploadedOffsetX/Y - the "what's really live"
    /// baseline (see Photo.UploadedOffsetX's doc comment), set right after a successful
    /// upload.</summary>
    public void SetUploadedOffset(long id, double offsetX, double offsetY)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s
                .SetProperty(p => p.UploadedOffsetX, offsetX)
                .SetProperty(p => p.UploadedOffsetY, offsetY));
    }

    /// <summary>Persists a per-photo pre-upload crop nudge (see Photo.CropOffsetX's doc comment)
    /// so it survives an app restart before the photo actually gets uploaded.</summary>
    public void SetCropOffset(long id, double offsetX, double offsetY)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s
                .SetProperty(p => p.CropOffsetX, offsetX)
                .SetProperty(p => p.CropOffsetY, offsetY));
    }

    /// <summary>Persists a per-photo pre-upload crop-ratio override (see Photo.CropRatioOverride's
    /// doc comment) so it survives an app restart before the photo actually gets uploaded.</summary>
    public void SetCropRatioOverride(long id, string? cropRatioOverride)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.CropRatioOverride, cropRatioOverride));
    }

    /// <summary>Distinct "Uploaded as" values currently on record, for the filter dropdown -
    /// same shape as GetDistinctAvatarTypes.</summary>
    public List<string> GetDistinctUploadCropModes()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.UploadCropMode != null)
            .Select(p => p.UploadCropMode!)
            .Distinct()
            .OrderBy(t => t)
            .ToList();
    }

    /// <summary>
    /// Resets a photo back to NotUploaded and clears its remote identifiers - used when
    /// removing an object from VRCDN. Unlike UpdateRemoteStatus, this explicitly nulls
    /// RemoteUrl/RemoteId/UploadedAt rather than leaving them (its null-coalescing update
    /// only ever adds values, never clears them).
    /// </summary>
    public void ClearRemoteStatus(long id)
    {
        using var context = NewContext();
        var photo = context.Photos.First(p => p.Id == id);
        photo.RemoteStatus = RemoteStatus.NotUploaded;
        photo.RemoteUrl = null;
        photo.RemoteId = null;
        photo.UploadedAt = null;
        photo.UploadCropMode = null;
        photo.UploadedFormat = null;
        context.SaveChanges();
    }

    /// <summary>Same field resets as ClearRemoteStatus, plus stashing the just-cleared RemoteId
    /// into PendingRemovalRemoteId (unless it was already null) - used when
    /// PhotoViewModel.PrepareForReupload reverts an Uploaded photo (with a pending crop edit)
    /// back to NotUploaded right before re-uploading it, so the old VRCDN object can actually be
    /// deleted once the new upload succeeds, instead of left behind as an orphan. Deliberately
    /// does NOT touch an existing PendingRemovalRemoteId if oldRemoteId is null (e.g. re-cropping
    /// a photo a second time before ever re-uploading it the first time - the original pending
    /// removal must still happen).</summary>
    public void MarkPendingReupload(long id, string? oldRemoteId)
    {
        using var context = NewContext();
        var photo = context.Photos.First(p => p.Id == id);
        photo.RemoteStatus = RemoteStatus.NotUploaded;
        photo.RemoteUrl = null;
        photo.RemoteId = null;
        photo.UploadedAt = null;
        photo.UploadCropMode = null;
        photo.UploadedFormat = null;
        if (oldRemoteId is not null) photo.PendingRemovalRemoteId = oldRemoteId;
        context.SaveChanges();
    }

    /// <summary>After PhotoTurner: the new thumbnail, and every box moved to where its face or avatar is now.</summary>
    public void SetTurned(long id, long fileSize, byte[] thumbnail)
    {
        using var context = NewContext();
        var photo = context.Photos.First(p => p.Id == id);
        (photo.FileSize, photo.FileHash, photo.Thumbnail) = (fileSize, null, thumbnail);
        (photo.CropOffsetX, photo.CropOffsetY) = (-photo.CropOffsetX, -photo.CropOffsetY);
        if (photo is { Width: int w, Height: int h })
        {
            foreach (var f in context.DetectedFaces.Where(f => f.PhotoId == id)) (f.X, f.Y) = (w - f.X - f.Width, h - f.Y - f.Height);
            foreach (var r in context.AvatarRegions.Where(r => r.PhotoId == id)) (r.X, r.Y) = (w - r.X - r.Width, h - r.Y - r.Height);
        }
        context.SaveChanges();
    }

    public void SetPendingRemovalRemoteId(long id, string? pendingRemovalRemoteId)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == id)
            .ExecuteUpdate(s => s.SetProperty(p => p.PendingRemovalRemoteId, pendingRemovalRemoteId));
    }

    // The exact-suffix match above only ever succeeds for a source file that was ALREADY
    // .jpg (VRCDN echoes an already-jpg name back verbatim) - VRCDN's own backend reformats
    // every OTHER uploaded filename server-side into this lowercased/no-punctuation shape
    // regardless of which pipeline uploaded it (confirmed live via a real report: a fresh
    // upload from this app's own UploadSelectedAsync, sending
    // "VRChat_2026-07-11_23-30-14.050_7680x4320.jpg", came back from ListObjects as
    // "vrchat_20260711_233014050_7680x4320.jpg" - not this app pre-transforming anything,
    // VRCDN did it). This is therefore the path that resolves the overwhelming majority of
    // this app's own .png/.jpeg-sourced uploads (re-encoded to .jpg before sending, so almost
    // never already-jpg), not just the older Python pipeline's (vrcdn_upload.py)
    // already-reformatted pre-existing uploads it was originally written for.
    private static readonly Regex UploadedNamePattern = new(
        @"^vrchat_(?<date>\d{8})_(?<time>\d{9})_(?<res>\d+x\d+)\.(jpe?g|png)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // MainViewModel.UploadSelectedAsync appends "_<width>x<height>" to a cropped upload's
    // filename (crop-on-upload) - one more segment than the exact-suffix match above expects,
    // and the wrong resolution for UploadedNamePattern's date/time/res key (that would extract
    // the CROP's resolution, not the original file's, so it'd never key-match a local row
    // either). Stripped, what's left must equal a local file's own name-without-extension
    // exactly - deliberately checked AFTER the exact-suffix match (an uncropped upload's name
    // also happens to end in "_<res>.jpg", since VRChat's own native filenames always carry a
    // resolution suffix, so this only ever gets a chance once that's already been ruled out).
    private static readonly Regex CroppedUploadSuffixPattern = new(
        @"_(?<cropW>\d+)x(?<cropH>\d+)\.(jpe?g|png)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Normalized "date-time-resolution" key so an uploaded name and a local
    /// filename can be compared even though neither is a substring of the other.</summary>
    private static string? TryParseUploadedNameKey(string uploadedName)
    {
        var m = UploadedNamePattern.Match(uploadedName);
        return m.Success ? $"{m.Groups["date"].Value}-{m.Groups["time"].Value}-{m.Groups["res"].Value.ToLowerInvariant()}" : null;
    }

    /// <summary>The key of a file on VRCDN, with or without a crop size in its name; null when it is no VRChat photo's name.</summary>
    public static string? UploadedNameKey(string uploadedName) =>
        TryParseUploadedNameKey(CroppedUploadSuffixPattern.Replace(uploadedName, "") + ".jpg") ?? TryParseUploadedNameKey(uploadedName);

    public static string? LocalNameKey(string localPath) => TryParseLocalNameKey(localPath);

    /// <summary>The letters and digits of a file name, which is what VRCDN's rewriting of names leaves alone. Null without any.</summary>
    private static string? PlainNameKey(string fileName)
    {
        string key = string.Concat(Path.GetFileNameWithoutExtension(fileName).Where(char.IsAsciiLetterOrDigit)).ToLowerInvariant();
        return key.Length == 0 ? null : key;
    }

    private static string? TryParseLocalNameKey(string localPath)
    {
        var m = Services.Gallery.CaptureTime.MatchName(Path.GetFileName(localPath));
        if (m is null) return null;

        string date = $"{m.Groups["y"].Value}{m.Groups["mo"].Value}{m.Groups["d"].Value}";
        string time = $"{m.Groups["h"].Value}{m.Groups["mi"].Value}{m.Groups["s"].Value}{m.Groups["ms"].Value}";
        return $"{date}-{time}-{m.Groups["res"].Value.ToLowerInvariant()}";
    }

    /// <summary>
    /// Matches remote objects against local rows and marks the first unclaimed match per
    /// object as Uploaded. Tries an exact filename-suffix match first (objects this app
    /// itself uploaded), then falls back to the normalized date/time/resolution match above
    /// (objects the older Python pipeline uploaded under a reformatted name). Returns the
    /// original names of remote objects that matched neither - either genuinely not part of
    /// this local library (e.g. curated/video-derived content also uploaded for the
    /// photo-frame slideshow) or an unhandled filename shape (~4% of local files have
    /// irregular names - a missing leading zero, an extra suffix, etc.).
    ///
    /// Matches against ALL local photos, not just ones still NotUploaded - a re-sync must
    /// not report a remote object as "unresolved" just because its local twin was already
    /// correctly marked Uploaded by an earlier sync (an earlier version of this method did
    /// exactly that, making every re-sync look like it regressed to 0 matches).
    /// </summary>
    public static bool IsGalleryObject(string originalFileName) =>
        originalFileName.StartsWith("gallery_", StringComparison.OrdinalIgnoreCase);

    public List<string> SyncRemoteMatches(IEnumerable<(string OriginalFileName, string Id, string Extension, long Size)> remoteObjects, string vrcdnUsername)
    {
        using var context = NewContext();

        // Loaded once and matched in memory - the fallback needs regex parsing that EF can't
        // translate to SQL, and re-querying per remote object would be thousands of round trips.
        // LocalPath is null for a Discord photo whose full-size original hasn't been
        // cached (see Photo.LocalPath) - this method is inherently a local-folder-photo concept
        // (matching VRCDN's remote object list against locally-uploaded files), and the
        // client-side regex matching below does string operations on LocalPath that would throw
        // on a null value, so those rows are filtered out up front rather than reached at all.
        var candidates = context.Photos
            .Where(p => p.LocalPath != null)
            .OrderBy(p => p.Id)
            .Select(p => new { p.Id, LocalPath = p.LocalPath!, p.RemoteStatus, p.RemoteUrl, p.RemoteId, p.UploadCropMode })
            .ToList();
        // Photos without a VRChat name, like camera photos: only those this app uploaded, so a stray file on VRCDN
        // can't claim a photo that happens to have the same name.
        var byPlainName = candidates.Where(c => c.RemoteStatus is RemoteStatus.Uploaded or RemoteStatus.Failed && TryParseLocalNameKey(c.LocalPath) is null)
            .ToLookup(c => PlainNameKey(Path.GetFileName(c.LocalPath)) ?? "");
        var hasRemoteUrlById = candidates.ToDictionary(c => c.Id, c => !string.IsNullOrEmpty(c.RemoteUrl));
        var uploadCropModeMissingById = candidates.ToDictionary(c => c.Id, c => c.UploadCropMode is null);
        var byNormalizedKey = candidates
            .Select(c => (c.Id, c.LocalPath, Key: TryParseLocalNameKey(c.LocalPath)))
            .Where(c => c.Key is not null)
            .ToLookup(c => c.Key!);

        // The old copy of a re-uploaded photo has the same name as the new one, and is deleted next.
        var replaced = context.Photos.Where(p => p.PendingRemovalRemoteId != null).Select(p => p.PendingRemovalRemoteId!).ToHashSet();
        var claimed = new HashSet<long>();
        var unresolved = new List<string>();

        foreach (var obj in remoteObjects)
        {
            // Gallery packs/sheets (and hand-uploaded gallery_* files) are never photos - see
            // GalleryRepository; the sync caller records them there instead.
            if (IsGalleryObject(obj.OriginalFileName) || replaced.Contains(obj.Id)) continue;

            long? matchId = candidates.FirstOrDefault(c => !claimed.Contains(c.Id) && c.LocalPath.EndsWith(obj.OriginalFileName))?.Id;

            // Set only when the cropped-suffix branch below actually resolves a match - the
            // extra "_<width>x<height>" segment it strips off is the real, actually-applied crop
            // resolution, letting a retroactively-synced photo (never uploaded through
            // UploadSelectedAsync's own UploadCropMode-setting code path) still get a correct
            // "Uploaded as" label further down, derived straight from what VRCDN reports rather
            // than guessed from the currently-selected dropdown preset.
            string? backfilledCropMode = null;

            if (matchId is null && CroppedUploadSuffixPattern.IsMatch(obj.OriginalFileName))
            {
                // VRCDN's own backend reformats the uploaded filename server-side into the same
                // lowercase/no-punctuation "vrchat_DATE_TIME_RES.jpg" shape UploadedNamePattern
                // already parses (confirmed live: uploading
                // "VRChat_2026-07-11_23-30-14.050_7680x4320_1536x1152.jpg" came back as
                // "vrchat_20260711_233014050_7680x4320_1536x1152.jpg") - it does this
                // regardless of which pipeline uploaded it, not just the older Python one the
                // comment above originally assumed. So the stripped base needs the SAME
                // normalized-key comparison as the legacy-pipeline path below, not a literal
                // string match against the local filename - it's just as reformatted as
                // everything else that path was built for.
                var cropMatch = CroppedUploadSuffixPattern.Match(obj.OriginalFileName);
                string strippedBase = CroppedUploadSuffixPattern.Replace(obj.OriginalFileName, "");
                string? croppedKey = TryParseUploadedNameKey(strippedBase + ".jpg");
                if (croppedKey is not null)
                {
                    matchId = byNormalizedKey[croppedKey]
                        .Where(c => !claimed.Contains(c.Id))
                        .Select(c => (long?)c.Id)
                        .FirstOrDefault();
                    if (matchId is not null
                        && int.TryParse(cropMatch.Groups["cropW"].Value, out int cropW)
                        && int.TryParse(cropMatch.Groups["cropH"].Value, out int cropH))
                    {
                        backfilledCropMode = Services.CropRatioLabels.ForResolution(cropW, cropH);
                    }
                }
            }

            if (matchId is null)
            {
                string? key = TryParseUploadedNameKey(obj.OriginalFileName);
                if (key is not null)
                {
                    matchId = byNormalizedKey[key]
                        .Where(c => !claimed.Contains(c.Id))
                        .Select(c => (long?)c.Id)
                        .FirstOrDefault();
                }
            }

            if (matchId is null && PlainNameKey(obj.OriginalFileName) is { } plain)
            {
                matchId = byPlainName[plain].Concat(byPlainName[PlainNameKey(CroppedUploadSuffixPattern.Replace(obj.OriginalFileName, ".x")) ?? plain])
                    .Where(c => !claimed.Contains(c.Id) && (c.RemoteId == obj.Id || string.IsNullOrEmpty(c.RemoteUrl)))
                    .OrderByDescending(c => c.RemoteId == obj.Id).Select(c => (long?)c.Id).FirstOrDefault();
            }

            if (matchId is null)
            {
                unresolved.Add(obj.OriginalFileName);
                continue;
            }

            claimed.Add(matchId.Value);
            // Status alone isn't proof the URL was ever set - the app's own upload path marks a
            // row Uploaded immediately, before this sync resolves its RemoteUrl, so a status-only
            // check here skipped rows a broken older sync had already marked Uploaded but never
            // actually filled in (the original bug this method exists to fix). Still worth a
            // photo lookup even when the URL's already resolved, to backfill UploadCropMode on a
            // row a prior sync resolved before this backfill existed.
            if (hasRemoteUrlById[matchId.Value] && !uploadCropModeMissingById[matchId.Value]) continue;

            var photo = context.Photos.First(p => p.Id == matchId.Value);
            photo.RemoteStatus = RemoteStatus.Uploaded;
            photo.RemoteUrl = $"https://vrcdn.cloud/{vrcdnUsername}/{obj.Id}.{obj.Extension}";
            photo.RemoteId = obj.Id;
            if (backfilledCropMode is not null && photo.UploadCropMode is null)
            {
                photo.UploadCropMode = backfilledCropMode;
            }
            context.SaveChanges();
        }
        return unresolved;
    }

    public Photo? GetByRemoteSourceId(string remoteSourceId)
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking().FirstOrDefault(p => p.RemoteSourceId == remoteSourceId);
    }

    /// <summary>Insert-only (Discord sync's dedup already checks GetByRemoteSourceId first, so
    /// this is never called for an existing row) - LocalPath stays null until
    /// PhotoSourceResolver caches the full-size original on demand. discordChannelId is
    /// denormalized from the owning Library (see Photo.DiscordChannelId's doc comment) so
    /// PhotoSourceResolver.RefetchAndDownloadAsync can re-fetch the source message without a
    /// join back to Library on every resolve call.</summary>
    public long UpsertDiscordPhoto(long libraryId, string remoteSourceId, string remoteSourceUrl, byte[] thumbnail, string discordChannelId)
    {
        using var context = NewContext();
        var photo = new Photo
        {
            LibraryId = libraryId,
            RemoteSourceId = remoteSourceId,
            RemoteSourceUrl = remoteSourceUrl,
            Thumbnail = thumbnail,
            FileSize = 0,
            Mtime = 0,
            DiscordChannelId = discordChannelId,
        };
        context.Photos.Add(photo);
        context.SaveChanges();
        return photo.Id;
    }

    public void SetLocalPathAndAccessed(long photoId, string localPath, long fileSize)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == photoId).ExecuteUpdate(s => s
            .SetProperty(p => p.LocalPath, localPath)
            .SetProperty(p => p.FileSize, fileSize)
            .SetProperty(p => p.LastAccessedAt, DateTime.UtcNow));
    }

    public void TouchLastAccessed(long photoId)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == photoId).ExecuteUpdate(s => s.SetProperty(p => p.LastAccessedAt, DateTime.UtcNow));
    }

    /// <summary>Eviction's own write - nulls LocalPath back out once its cached file is deleted,
    /// leaving RemoteSourceUrl/RemoteSourceId untouched so PhotoSourceResolver can re-download
    /// it later.</summary>
    public void ClearLocalPath(long photoId)
    {
        using var context = NewContext();
        context.Photos.Where(p => p.Id == photoId).ExecuteUpdate(s => s.SetProperty(p => p.LocalPath, (string?)null));
    }

    /// <summary>Cache-eviction candidates: every Discord photo currently holding a cached
    /// full-size file, tagged with whether it's "fully face-tagged" (FacesScanned=true and
    /// every DetectedFace resolved - no pending suggestions) for DiscordPhotoCacheService's
    /// two-tier priority. See the design spec's "Full-size cache + eviction" section.</summary>
    public List<(long PhotoId, string LocalPath, long FileSize, DateTime? LastAccessedAt, bool FullyFaceTagged)> GetCachedDiscordPhotosForEviction()
    {
        using var context = NewContext();
        return context.Photos.AsNoTracking()
            .Where(p => p.RemoteSourceId != null && p.LocalPath != null)
            .Select(p => new
            {
                p.Id,
                LocalPath = p.LocalPath!,
                p.FileSize,
                p.LastAccessedAt,
                p.FacesScanned,
                HasUnresolvedFace = context.DetectedFaces.Any(f => f.PhotoId == p.Id && !f.Deleted
                    && !context.FaceLabels.Any(l => l.DetectedFaceId == f.Id)),
            })
            .ToList()
            .Select(p => (p.Id, p.LocalPath, p.FileSize, p.LastAccessedAt, p.FacesScanned && !p.HasUnresolvedFace))
            .ToList();
    }

    public byte[]? GetSetting(string key)
    {
        using var context = NewContext();
        return context.Settings.Where(s => s.Key == key).Select(s => s.Value).FirstOrDefault();
    }

    public void SetSetting(string key, byte[] value)
    {
        using var context = NewContext();
        var existing = context.Settings.FirstOrDefault(s => s.Key == key);
        if (existing is not null)
        {
            existing.Value = value;
        }
        else
        {
            context.Settings.Add(new AppSetting { Key = key, Value = value });
        }
        context.SaveChanges();
    }

    public string? GetStringSetting(string key)
    {
        byte[]? bytes = GetSetting(key);
        return bytes is null ? null : System.Text.Encoding.UTF8.GetString(bytes);
    }

    public void SetStringSetting(string key, string value) =>
        SetSetting(key, System.Text.Encoding.UTF8.GetBytes(value));

    public bool GetBoolSetting(string key, bool defaultValue = false)
    {
        string? value = GetStringSetting(key);
        return value is null ? defaultValue : value == "true";
    }

    public void SetBoolSetting(string key, bool value) =>
        SetStringSetting(key, value ? "true" : "false");

    public double GetDoubleSetting(string key, double defaultValue)
    {
        string? value = GetStringSetting(key);
        return value is not null && double.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : defaultValue;
    }

    public void SetDoubleSetting(string key, double value) =>
        SetStringSetting(key, value.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Last time this action button ran to completion without a fatal error - shown
    /// as an extra tooltip line (see MainViewModel's action Tooltip properties). Stored as a
    /// setting (key-prefixed to avoid colliding with the model-path/etag settings above), not a
    /// dedicated column - it's a small, infrequently-read per-action timestamp, not data that
    /// needs querying/filtering.</summary>
    public DateTime? GetLastActionSuccess(string actionKey)
    {
        string? value = GetStringSetting($"last_success_{actionKey}");
        return value is not null
            && DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var dt)
            ? dt
            : null;
    }

    public void RecordActionSuccess(string actionKey) =>
        SetStringSetting($"last_success_{actionKey}", DateTime.UtcNow.ToString("o"));
}
