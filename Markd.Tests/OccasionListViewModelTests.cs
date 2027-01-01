using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Services;
using Markd.Core.Sync;
using Markd.Services;
using Markd.Services.Sync;
using Markd.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Maui.Devices;
using Xunit;

namespace Markd.Tests;

public class OccasionListViewModelTests
{
    /// <summary>
    /// The Windows CollectionView decides whether a source is grouped when it is bound, from its first element. Groups
    /// added to an already bound empty collection would show as one blank row each.
    /// </summary>
    [Fact]
    public async Task LoadAsync_BindsOccasionGroupsOnlyOnceTheyAreFilled()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(TestContext.Current.CancellationToken);
        await using var db = new MarkdDbContext(new DbContextOptionsBuilder<MarkdDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
        var occasions = new OccasionService(db);
        var viewModel = new OccasionListViewModel(occasions, new CategoryService(db), new FakeShell(), new NoProviders());

        await viewModel.LoadAsync();
        var empty = viewModel.OccasionGroups;
        Assert.Empty(empty);

        await occasions.CreateAsync(new Occasion { Title = "First", AnchorDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        var countsWhenBound = new List<int>();
        viewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(OccasionListViewModel.OccasionGroups))
                countsWhenBound.Add(viewModel.OccasionGroups.Count);
        };
        await viewModel.LoadAsync();

        Assert.Null(viewModel.ErrorMessage);
        Assert.Equal([1], countsWhenBound);
        Assert.NotSame(empty, viewModel.OccasionGroups);
        Assert.Equal("First", Assert.Single(viewModel.OccasionGroups[0]).Title);
    }

    private sealed class FakeShell : IAppShellService
    {
        public DevicePlatform Platform => DevicePlatform.WinUI;
        public Task GoToAsync(string route) => Task.CompletedTask;
        public Task<bool> DisplayAlertAsync(string title, string message, string accept, string cancel, bool destructive = false) => Task.FromResult(true);
        public Task ShowMessageAsync(string title, string message, string close) => Task.CompletedTask;
    }

    private sealed class NoProviders : ICloudProviderCatalog
    {
        public IReadOnlyList<CloudProviderOption> Available => [];
        public ICloudSyncProvider? Get(string providerId) => null;
        public string? DisplayNameOf(string providerId) => null;
        public ICloudAuthService? AuthFor(string providerId) => null;
    }
}
