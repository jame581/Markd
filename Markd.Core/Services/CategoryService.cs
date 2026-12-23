using Markd.Core.Data;
using Markd.Core.Domain;
using Markd.Core.Localization;
using Microsoft.EntityFrameworkCore;

namespace Markd.Core.Services
{
    /// <param name="contextGate">Shared with the sync refresh in the app. Defaults to a gate of its own.</param>
    public class CategoryService(MarkdDbContext db, UiContextGate? contextGate = null) : ICategoryService
    {
        private readonly UiContextGate gate = contextGate ?? new();

        public async Task<List<Category>> GetAllAsync()
        {
            using var entered = await gate.EnterAsync();
            return await db.Categories
                .OrderBy(c => c.Name)
                .ToListAsync();
        }

        public async Task<Category?> GetByIdAsync(int id)
        {
            using var entered = await gate.EnterAsync();
            return await db.Categories.FirstOrDefaultAsync(c => c.Id == id);
        }

        public async Task<Category> CreateAsync(Category category)
        {
            using var entered = await gate.EnterAsync();
            return await AddAsync(category);
        }

        private async Task<Category> AddAsync(Category category)
        {
            db.Categories.Add(category);
            await db.SaveChangesAsync();
            return category;
        }

        public async Task<Category> UpdateAsync(Category category)
        {
            using var entered = await gate.EnterAsync();
            var existing = await db.Categories.FirstOrDefaultAsync(c => c.Id == category.Id)
                ?? throw new InvalidOperationException(string.Format(LocalizationManager.Instance.Culture, Strings.Category_NotFoundById, category.Id));

            existing.Name = category.Name;
            existing.Emoji = category.Emoji;
            existing.ColorHex = category.ColorHex;

            await db.SaveChangesAsync();
            return existing;
        }

        public async Task DeleteAsync(int id)
        {
            using var entered = await gate.EnterAsync();
            var category = await db.Categories.FirstOrDefaultAsync(c => c.Id == id);
            if (category == null)
                return;

            var occasions = await db.Occasions.Where(o => o.CategoryId == id).ToListAsync();
            foreach (var occasion in occasions)
                occasion.CategoryId = null;

            category.DeletedAt = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }

        public async Task<Category> RestoreAsync(Category snapshot)
        {
            using var entered = await gate.EnterAsync();
            // Already live again (undo pressed twice, or a sync brought it back): never a copy.
            var live = await db.Categories.FirstOrDefaultAsync(c => c.SyncId == snapshot.SyncId);
            if (live is not null)
                return live;

            var tombstone = await db.Categories.IgnoreQueryFilters()
                .FirstOrDefaultAsync(c => c.SyncId == snapshot.SyncId && c.DeletedAt != null);
            if (tombstone is not null)
            {
                tombstone.DeletedAt = null;
                await db.SaveChangesAsync();
                return tombstone;
            }

            return await AddAsync(new Category
            {
                Name = snapshot.Name,
                Emoji = snapshot.Emoji,
                ColorHex = snapshot.ColorHex
            });
        }
    }
}
