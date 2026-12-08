using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace FCatFlasher.Services
{
    /// <summary>Прошивка з бібліотеки на сервері (GET api/firmware).</summary>
    internal sealed record FirmwareLibraryEntry(long Id, string Name, string FileName, string Checksum);

    /// <summary>Результат перевірки файла прошивки за бібліотекою.</summary>
    internal sealed record FirmwareCheckResult(
        bool Allowed,
        string Checksum,
        string Message,
        FirmwareLibraryEntry? Match = null);

    /// <summary>
    /// Перевіряє до прошивання, що файл прошивки є в бібліотеці на сервері (за SHA-256 файла).
    /// Сервер приймає реєстрацію плати лише з прошивкою з бібліотеки (інакше 422), тож невідомою
    /// прошивкою не шиємо зовсім. Без зв'язку з сервером перевіряємо за останньою збереженою копією
    /// бібліотеки; якщо копії немає, шити не дозволяємо.
    /// Працює і зі старим сервером: GET api/firmware уже віддає dataChecksumSha256.
    /// </summary>
    internal sealed class FirmwareLibraryGuard(
        Func<IReadOnlyList<FirmwareLibraryEntry>?> loadLibrary,
        string cachePath)
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public static string DefaultCachePath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FCatFlasher",
            "firmware-library.json");

        public FirmwareCheckResult Check(string firmwarePath, bool online)
        {
            string path = firmwarePath?.Trim() ?? string.Empty;
            string fileName = Path.GetFileName(path);
            if (path.Length == 0 || !File.Exists(path))
                return new(false, string.Empty, $"Файл прошивки не знайдено: {path}");

            string checksum;
            try
            {
                checksum = ComputeChecksum(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Наприклад, файл відкрито в іншій програмі.
                return new(false, string.Empty, $"Не вдалося прочитати файл прошивки «{fileName}»: {ex.Message}");
            }

            IReadOnlyList<FirmwareLibraryEntry>? library = null;
            string source = "бібліотека на сервері";
            if (online)
            {
                try
                {
                    library = loadLibrary();
                }
                catch
                {
                    library = null;
                }
            }

            if (library != null)
            {
                SaveCache(library);
            }
            else
            {
                (library, DateTime? savedAt) = LoadCache();
                source = savedAt.HasValue
                    ? $"збережена копія бібліотеки від {savedAt.Value.ToLocalTime():dd.MM.yyyy HH:mm}"
                    : "збережена копія бібліотеки";
            }

            if (library == null)
            {
                return new(false, checksum,
                    "Не вдалося перевірити прошивку: немає зв'язку з сервером і немає збереженої копії " +
                    "бібліотеки прошивок. Підключіться до сервера і повторіть.");
            }

            if (library.Count > 0 && library.All(entry => string.IsNullOrWhiteSpace(entry.Checksum)))
            {
                return new(true, checksum,
                    "УВАГА: сервер не повідомляє контрольні суми прошивок, перевірку за бібліотекою пропущено.");
            }

            FirmwareLibraryEntry? match = library.FirstOrDefault(entry =>
                string.Equals(entry.Checksum?.Trim(), checksum, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                return new(false, checksum,
                    $"Прошивки «{fileName}» немає в бібліотеці прошивок ({source}).\n" +
                    $"SHA-256: {checksum}\n\n" +
                    "Шити нею не можна: сервер не прийме реєстрацію плати з цією прошивкою. " +
                    "Завантажте цю прошивку в бібліотеку на сервері або виберіть файл, завантажений з бібліотеки.");
            }

            string name = string.IsNullOrWhiteSpace(match.Name) ? match.FileName : match.Name;
            return new(true, checksum,
                $"Прошивку «{fileName}» знайдено в бібліотеці: {name} (id {match.Id}; {source}).",
                match);
        }

        public static string ComputeChecksum(string path)
        {
            using FileStream stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        private void SaveCache(IReadOnlyList<FirmwareLibraryEntry> library)
        {
            try
            {
                string? directory = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                string temporaryPath = cachePath + ".tmp";
                File.WriteAllText(temporaryPath,
                    JsonSerializer.Serialize(new CacheFile(DateTime.UtcNow, library.ToList()), JsonOptions));
                File.Move(temporaryPath, cachePath, overwrite: true);
            }
            catch
            {
                // Копія лише для роботи без зв'язку; помилка запису не заважає перевірці.
            }
        }

        private (IReadOnlyList<FirmwareLibraryEntry>? Library, DateTime? SavedAt) LoadCache()
        {
            try
            {
                if (!File.Exists(cachePath))
                    return (null, null);
                CacheFile? cache = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(cachePath), JsonOptions);
                return cache?.Entries == null ? (null, null) : (cache.Entries, cache.SavedAtUtc);
            }
            catch
            {
                return (null, null);
            }
        }

        private sealed record CacheFile(DateTime SavedAtUtc, List<FirmwareLibraryEntry> Entries);
    }

    /// <summary>Прошивку не перевірено за бібліотекою або файл змінився після перевірки: цикл зупиняється.</summary>
    internal sealed class FirmwareNotVerifiedException(string message) : Exception(message);
}
