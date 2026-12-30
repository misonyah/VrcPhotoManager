using System.IO;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using VrcPhotoManager.Data;
using Xunit;

namespace VrcPhotoManager.Tests;

public class UpgradeTests
{
    /// <summary>The last migration in release 1.1.0.</summary>
    private const string Release110 = "20260814004205_AddUploadedOffsetBaseline";

    [Fact]
    public void ADatabaseOfRelease110KeepsItsPhotos()
    {
        string path = Path.Combine(Path.GetTempPath(), $"vpm-upgrade-{Guid.NewGuid():N}.db");
        try
        {
            using (var old = new VrcdnDbContext(path))
            {
                old.GetService<IMigrator>().Migrate(Release110);
                Fill(old, "photos", 2);
            }

            var photos = new PhotoRepository(path).GetAll();

            Assert.Equal(2, photos.Count);
            long library = Assert.Single(new LibraryRepository(path).GetAll()).Id;
            Assert.All(photos, p => Assert.Equal(library, p.LibraryId));
            Assert.Equal([@"X:\1.png", @"X:\2.png"], photos.Select(p => p.LocalPath).Order());
            using var now = new VrcdnDbContext(path);
            Assert.Empty(now.Database.GetPendingMigrations());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    /// <summary>Rows as the old schema wants them: the path, and a zero for every other column that must have a value.</summary>
    private static void Fill(VrcdnDbContext context, string table, int rows)
    {
        using var connection = new SqliteConnection(context.Database.GetConnectionString());
        connection.Open();
        var required = new List<string>();
        using (var info = connection.CreateCommand())
        {
            info.CommandText = $"SELECT name FROM pragma_table_info('{table}') WHERE \"notnull\" = 1 AND pk = 0 AND dflt_value IS NULL AND name <> 'local_path'";
            using var reader = info.ExecuteReader();
            while (reader.Read()) required.Add(reader.GetString(0));
        }
        for (int i = 1; i <= rows; i++)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = $"INSERT INTO {table} (local_path{string.Concat(required.Select(c => $", \"{c}\""))}) VALUES ('X:\\{i}.png'{string.Concat(required.Select(_ => ", 0"))})";
            insert.ExecuteNonQuery();
        }
    }
}
