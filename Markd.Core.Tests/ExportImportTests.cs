using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Markd.Core.Data;
using Markd.Core.Services;
using Xunit;

namespace Markd.Core.Tests
{
    public class ExportImportTests
    {
        private MarkdDbContext CreateSqliteContext(string dbPath)
        {
            var cs = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
            var options = new DbContextOptionsBuilder<MarkdDbContext>()
                .UseSqlite(cs)
                .Options;
            var db = new MarkdDbContext(options);
            db.Database.EnsureCreated();
            return db;
        }

        [Fact]
        public async Task Export_DoesNotNameTheComputer()
        {
            var (db, connection) = TestDbFactory.CreateSqliteInMemoryContext();
            using var _ = connection;
            using var __ = db;
            db.Occasions.Add(new Markd.Core.Domain.Occasion { Title = "Anniversary", AnchorDate = new DateTime(2020, 1, 1) });
            await db.SaveChangesAsync();

            var json = System.Text.Encoding.UTF8.GetString(await new ExportService(db).CreateExportJsonAsync());

            // Users share export files: the machine name says whose PC it was and is never read back.
            Assert.DoesNotContain(Environment.MachineName, json, StringComparison.OrdinalIgnoreCase);
            Assert.Null(ExportModelJson.Deserialize(json)!.DeviceId);
        }

        [Fact]
        public async Task ExportAndImport_RoundTrip_Works()
        {
            // Seed source DB (in-memory file)
            var srcPath = Path.Combine(Path.GetTempPath(), $"markd_src_{Guid.NewGuid():N}.db");
            using (var src = CreateSqliteContext(srcPath))
            {
                src.Categories.Add(new Markd.Core.Domain.Category { Name = "Family", Emoji = "👪" });
                await src.SaveChangesAsync();

                var cat = src.Categories.First();
                var occ = new Markd.Core.Domain.Occasion
                {
                    Title = "Anniversary",
                    AnchorDate = new DateTime(2020, 1, 1),
                    Direction = Markd.Core.Domain.OccasionDirection.Since,
                    CategoryId = cat.Id,
                };
                src.Occasions.Add(occ);
                await src.SaveChangesAsync();

                var milestone = new Markd.Core.Domain.Milestone
                {
                    OccasionId = occ.Id,
                    ThresholdDays = 365,
                    Label = "1 year",
                    Notified = false
                };
                src.Milestones.Add(milestone);

                var sourceSettings = await src.AppSettings.FirstAsync();
                sourceSettings.Theme = "Light";
                sourceSettings.Language = "en";
                sourceSettings.NotificationsEnabled = true;
                await src.SaveChangesAsync();

                var exporter = new ExportService(src);
                var package = await exporter.CreateExportPackageAsync();

                // Import into new DB with existing data that should be replaced
                var tgtPath = Path.Combine(Path.GetTempPath(), $"markd_tgt_{Guid.NewGuid():N}.db");
                using (var tgt = CreateSqliteContext(tgtPath))
                {
                    tgt.Categories.Add(new Markd.Core.Domain.Category { Name = "Old Category", Emoji = "🗂️" });
                    await tgt.SaveChangesAsync();

                    var oldCategory = tgt.Categories.First();
                    tgt.Occasions.Add(new Markd.Core.Domain.Occasion
                    {
                        Title = "Old Occasion",
                        AnchorDate = new DateTime(2019, 1, 1),
                        Direction = Markd.Core.Domain.OccasionDirection.Since,
                        CategoryId = oldCategory.Id
                    });

                    var targetSettings = await tgt.AppSettings.FirstAsync();
                    targetSettings.Theme = "Dark";
                    targetSettings.Language = "cs";
                    targetSettings.NotificationsEnabled = false;
                    await tgt.SaveChangesAsync();

                    var importer = new ImportService(tgt);
                    var model = await importer.ParseImportPackageAsync(package);
                    await importer.ApplyImportAsync(model);

                    // Validate replacement
                    Assert.Equal(1, await tgt.Categories.CountAsync());
                    Assert.Equal(1, await tgt.Occasions.CountAsync());
                    Assert.Equal(1, await tgt.Milestones.CountAsync());
                    Assert.DoesNotContain(await tgt.Categories.Select(x => x.Name).ToListAsync(), name => name == "Old Category");
                    Assert.DoesNotContain(await tgt.Occasions.Select(x => x.Title).ToListAsync(), title => title == "Old Occasion");

                    var settings = await tgt.AppSettings.FirstOrDefaultAsync();
                    Assert.NotNull(settings);
                    Assert.Equal("Light", settings.Theme);
                    Assert.Equal("en", settings.Language);
                    Assert.True(settings.NotificationsEnabled);
                }
            }
        }

        [Fact]
        public async Task ApplyImportAsync_FailureKeepsDataAndLeavesNothingPending()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"markd_fail_{Guid.NewGuid():N}.db");
            using var db = CreateSqliteContext(dbPath);
            db.Occasions.Add(new Markd.Core.Domain.Occasion { Title = "Keep me", AnchorDate = new DateTime(2020, 1, 1) });
            await db.SaveChangesAsync();

            // Two pinned occasions break the single-pin index halfway through the import.
            var model = new ExportModel
            {
                SchemaVersion = "1",
                Occasions =
                [
                    new OccasionDto { SourceId = 1, Title = "First", IsPinned = true, AnchorDate = new DateTime(2021, 1, 1) },
                    new OccasionDto { SourceId = 2, Title = "Second", IsPinned = true, AnchorDate = new DateTime(2022, 1, 1) }
                ]
            };

            var importer = new ImportService(db);
            await Assert.ThrowsAnyAsync<Exception>(() => importer.ApplyImportAsync(model));

            // The app keeps one context for its whole session: a failed import must not leave
            // rolled-back entities behind for the next SaveChanges to write.
            Assert.False(db.ChangeTracker.HasChanges());
            await db.SaveChangesAsync();
            Assert.Equal(["Keep me"], await db.Occasions.Select(o => o.Title).ToListAsync());
        }

        [Fact]
        public async Task Import_replaces_by_tombstoning_and_leaves_no_backup_file()
        {
            var path = Path.Combine(Path.GetTempPath(), $"markd_imp_{Guid.NewGuid():N}.db");
            try
            {
                using var db = CreateSqliteContext(path);
                var occasions = new OccasionService(db);
                var old = await occasions.CreateAsync(new Markd.Core.Domain.Occasion { Title = "old", AnchorDate = DateTime.UtcNow });

                var model = new ExportModel
                {
                    SchemaVersion = "1",
                    Occasions = { new OccasionDto { SourceId = 1, Title = "imported", AnchorDate = DateTime.UtcNow, Direction = "Since", CreatedAt = DateTime.UtcNow } },
                    Settings = new AppSettingsDto(),
                };
                await new ImportService(db).ApplyImportAsync(model);

                Assert.Equal(new[] { "imported" }, (await occasions.GetAllAsync()).Select(o => o.Title));
                var tomb = await db.Occasions.IgnoreQueryFilters().SingleAsync(o => o.SyncId == old.SyncId);
                Assert.NotNull(tomb.DeletedAt);
                Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".backup-*"));
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public async Task Import_of_a_v2_file_keeps_its_SyncIds()
        {
            var path = Path.Combine(Path.GetTempPath(), $"markd_imp_{Guid.NewGuid():N}.db");
            try
            {
                using var db = CreateSqliteContext(path);
                var id = Guid.NewGuid();
                var model = new ExportModel
                {
                    Occasions = { new OccasionDto { SyncId = id, Title = "kept", AnchorDay = DateOnly.FromDateTime(DateTime.Today), Direction = "Since", UpdatedAt = DateTime.UtcNow } },
                };
                await new ImportService(db).ApplyImportAsync(model);

                Assert.Equal(id, (await db.Occasions.SingleAsync()).SyncId);
            }
            finally
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                if (File.Exists(path)) File.Delete(path);
            }
        }

        [Fact]
        public async Task ParseImportPackageAsync_UnsupportedSchema_ThrowsClearError()
        {
            var dbPath = Path.Combine(Path.GetTempPath(), $"markd_schema_{Guid.NewGuid():N}.db");
            using var db = CreateSqliteContext(dbPath);
            var importer = new ImportService(db);
            var bytes = System.Text.Encoding.UTF8.GetBytes("""
                {
                  "schemaVersion": "3",
                  "appVersion": "1.0.0",
                  "exportedAt": "2026-01-01T00:00:00Z",
                  "categories": [],
                  "occasions": [],
                  "milestones": []
                }
                """);

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ParseImportPackageAsync(bytes));
            Assert.Equal("Unsupported import schema version '3'. This app supports schema versions 1 and 2.", ex.Message);
        }

        [Theory]
        [InlineData("cs", "cs")]
        [InlineData("de", "de")]
        [InlineData("fr", "fr")]
        [InlineData("system", "system")]
        [InlineData("klingon", "system")]
        [InlineData("", "system")]
        public async Task Import_NormalizesLanguage(string imported, string stored)
        {
            var (db, connection) = TestDbFactory.CreateSqliteInMemoryContext();
            using var _ = connection;
            using var __ = db;

            var importer = new ImportService(db);
            var json = $$$"""{"schemaVersion":"1","settings":{"theme":"Dark","language":"{{{imported}}}","notificationsEnabled":true}}""";
            var model = await importer.ParseImportPackageAsync(System.Text.Encoding.UTF8.GetBytes(json));
            await importer.ApplyImportAsync(model);

            Assert.Equal(stored, (await db.AppSettings.FirstAsync()).Language);
        }
    }
}
