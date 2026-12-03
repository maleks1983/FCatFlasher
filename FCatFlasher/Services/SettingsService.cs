using FCatFlasher.Models;
using System.IO;
using System.Text;
using System.Text.Json;

namespace FCatFlasher.Services
{
/// <summary>
/// Читає і записує користувацькі налаштування у профілі поточного користувача.
/// Файл пишеться атомарно (тимчасовий файл + заміна, копія .bak), тож обрив запису не лишає
/// обрізаний JSON; якщо файл не читається, береться резервна копія або останні прочитані
/// налаштування, а не мовчазні значення за замовчуванням, які потім перезаписали б файл.
/// </summary>
    internal class SettingsService
    {
        private const string FileName = "settings.json";
        private static readonly string SettingsDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FCatFlasher");
        private static readonly string SettingsPath = Path.Combine(SettingsDirectory, FileName);
        private static readonly string BackupPath = SettingsPath + ".bak";
        private static readonly string TempPath = SettingsPath + ".tmp";
        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

        private readonly object _lock = new();
        private AppSettings? _lastGood;

        /// <summary>Причина, якщо останнє читання settings.json не вдалося (інакше null).</summary>
        public string? LastLoadError { get; private set; }

        public AppSettings Load()
        {
            lock (_lock)
            {
                LastLoadError = null;
                try
                {
                    MigrateLegacySettings();
                }
                catch
                {
                    // A legacy file that cannot be copied is not a reason to lose the settings.
                }

                if (!File.Exists(SettingsPath))
                    return TryRead(BackupPath, out AppSettings? fromBackupOnly, out _)
                        ? fromBackupOnly!
                        : new AppSettings();

                if (TryRead(SettingsPath, out AppSettings? settings, out string? error))
                    return settings!;

                LastLoadError = error;
                if (TryRead(BackupPath, out AppSettings? fromBackup, out _))
                    return fromBackup!;

                return _lastGood != null ? Clone(_lastGood) : new AppSettings();
            }
        }

/// <summary>
/// Зберігає налаштування у JSON-файл у локальному профілі користувача.
/// </summary>
        public void Save(AppSettings settings)
        {
            lock (_lock)
            {
                try
                {
                    string json = JsonSerializer.Serialize(settings, WriteOptions);
                    Directory.CreateDirectory(SettingsDirectory);

                    for (int attempt = 1; ; attempt++)
                    {
                        try
                        {
                            using (var stream = new FileStream(TempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                                stream.Write(bytes, 0, bytes.Length);
                                stream.Flush(flushToDisk: true);
                            }

                            if (File.Exists(SettingsPath) && TryRead(SettingsPath, out _, out _))
                                File.Replace(TempPath, SettingsPath, BackupPath, ignoreMetadataErrors: true);
                            else
                                File.Move(TempPath, SettingsPath, overwrite: true);
                            break;
                        }
                        catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
                        {
                            // Antivirus or indexing may hold the file for a moment.
                            Thread.Sleep(50 * attempt);
                        }
                    }

                    _lastGood = Clone(settings);
                }
                catch (Exception ex)
                {
                    // Saving settings must not stop production; the reason is kept for the log.
                    LastSaveError = ex.Message;
                }
            }
        }

        /// <summary>Причина, якщо останнє збереження не вдалося (інакше null).</summary>
        public string? LastSaveError { get; private set; }

        private bool TryRead(string path, out AppSettings? settings, out string? error)
        {
            settings = null;
            error = null;
            try
            {
                if (!File.Exists(path))
                {
                    error = "file not found";
                    return false;
                }

                string json = File.ReadAllText(path);
                settings = string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<AppSettings>(json);
                if (settings == null)
                {
                    error = "invalid JSON";
                    return false;
                }

                _lastGood = Clone(settings);
                return true;
            }
            catch (Exception ex)
            {
                settings = null;
                error = ex.Message;
                return false;
            }
        }

        private static AppSettings Clone(AppSettings settings) =>
            JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;

        private static void MigrateLegacySettings()
        {
            if (File.Exists(SettingsPath) || !File.Exists(FileName))
                return;

            Directory.CreateDirectory(SettingsDirectory);
            File.Copy(FileName, SettingsPath, overwrite: false);
        }
    }
}
