using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Markd.Core.Data;

namespace Markd.Core.Services
{
    public class ExportService : IExportService
    {
        private readonly MarkdDbContext _db;
        private readonly TimeZoneInfo? _zone;
        private readonly UiContextGate _gate;

        /// <param name="zone">The time zone whose calendar days the export writes. Defaults to local.</param>
        /// <param name="gate">Shared with the sync refresh in the app. Defaults to a gate of its own.</param>
        public ExportService(MarkdDbContext db, TimeZoneInfo? zone = null, UiContextGate? gate = null)
        {
            _db = db;
            _gate = gate ?? new();
            _zone = zone;   // null: the device's zone at export time, which may have changed since
        }

        public async Task<byte[]> CreateExportJsonAsync()
        {
            var model = await BuildExportModelAsync();
            return Encoding.UTF8.GetBytes(ExportModelJson.Serialize(model, indented: true));
        }

        public async Task<byte[]> CreateExportPackageAsync(string? passphrase = null)
        {
            var plain = await CreateExportJsonAsync();
            if (string.IsNullOrEmpty(passphrase))
                return plain;

            try
            {
                // Key derivation takes about a second on a slow phone; keep it off the UI thread.
                return await Task.Run(() => MarkdPackage.Encrypt(plain, passphrase));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }

        private async Task<ExportModel> BuildExportModelAsync()
        {
            using var entered = await _gate.EnterAsync();
            var model = await SnapshotReader.ReadAsync(_db, includeTombstones: false, includeNotified: true, _zone ?? TimeZoneInfo.Local);
            model.AppVersion = ""; // populate from app if available

            var settings = await _db.AppSettings.AsNoTracking().FirstOrDefaultAsync();
            if (settings != null)
            {
                model.Settings = new AppSettingsDto
                {
                    Theme = settings.Theme,
                    Language = settings.Language,
                    NotificationsEnabled = settings.NotificationsEnabled
                };
            }

            return model;
        }
    }
}
