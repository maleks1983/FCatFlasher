using FCatFlasher.Models;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text.Json;

namespace FCatFlasher.Services
{
/// <summary>
/// HTTP-клієнт для авторизації, реєстрацій, коробок і rework-даних у Spring Boot API.
/// </summary>
    internal class ApiService(string baseUrl, HttpMessageHandler? handler = null)
    {
        private readonly HttpClient _httpClient = new(handler ?? new HttpClientHandler())
        {
            BaseAddress = new Uri(NormalizeBaseUrl(baseUrl)),
            Timeout = TimeSpan.FromSeconds(10)
        };

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// Телефон (логін) оператора за його id. Сервер визначає оператора запису саме за телефоном:
        /// записи з офлайн-черги можуть належати іншому оператору або мати старий id.
        /// </summary>
        public Func<string, string?>? UserPhoneResolver { get; set; }

        private string PhoneOf(string userId) => UserPhoneResolver?.Invoke(userId) ?? string.Empty;

/// <summary>
/// Авторизує оператора на сервері та зберігає bearer-токен для наступних запитів.
/// </summary>
        public CurrentUser? Login(string username, string password)
        {
            var response = Post<LoginRequest, LoginResponse>(
                "api/auth/login",
                new LoginRequest(username, password));

            if (response == null)
                return null;

            if (!string.IsNullOrWhiteSpace(response.Token))
                _httpClient.DefaultRequestHeaders.Authorization =
                    new AuthenticationHeaderValue("Bearer", response.Token);

            return new CurrentUser
            {
                Id = response.Id.ToString(),
                Username = response.Username,
                FullName = response.FullName
            };
        }

/// <summary>
/// Надсилає на сервер реєстрацію протестованої або прошитої плати.
/// </summary>
        public void AddDeviceRegistration(
            string userId,
            string serialNumber,
            string mcuId,
            string mcuName,
            string firmwareName,
            string firmwarePath,
            string firmwareChecksumSha256,
            string registrationType)
        {
            Post(
                "api/device-registrations",
                new DeviceRegistrationRequest(
                    userId,
                    PhoneOf(userId),
                    serialNumber,
                    mcuId,
                    mcuName,
                    firmwareName,
                    firmwarePath,
                    firmwareChecksumSha256,
                    registrationType,
                    Environment.MachineName));
        }

/// <summary>
/// "Заміна плати": сервер записує нову плату (серійник, MCU, прошивку) замість старої
/// і сам оновлює коробку, в якій була стара плата. Повтор того самого запиту нічого не змінює.
/// </summary>
        public void ReplaceDeviceRegistration(
            string oldSerialNumber,
            string userId,
            string serialNumber,
            string mcuId,
            string mcuName,
            string firmwareName,
            string firmwarePath,
            string firmwareChecksumSha256,
            string registrationType)
        {
            Put(
                $"api/device-registrations/{Uri.EscapeDataString(oldSerialNumber)}",
                new DeviceRegistrationRequest(
                    userId,
                    PhoneOf(userId),
                    serialNumber,
                    mcuId,
                    mcuName,
                    firmwareName,
                    firmwarePath,
                    firmwareChecksumSha256,
                    registrationType,
                    Environment.MachineName));
        }

/// <summary>
/// Надсилає звіт заповненої виробничої коробки.
/// </summary>
        public void AddBoxReport(string userId, BoxReport report)
        {
            Post(
                "api/box-reports",
                new BoxReportRequest(
                    userId,
                    PhoneOf(userId),
                    report.BoxNumber,
                    report.Quantity,
                    report.FirmwareName,
                    report.SerialNumbersText,
                    report.FirstSerial,
                    report.LastSerial,
                    Environment.MachineName));
        }

/// <summary>
/// "Додати плату в коробку": сервер реєструє плату і додає її в завершену коробку
/// (кількість + 1, новий діапазон). Повтор того самого запиту нічого не змінює.
/// Старий сервер без цього API: плата реєструється як звичайна прошивка.
/// </summary>
        public void AddBoardToBox(
            string userId,
            int boxNumber,
            string boxSerial,
            string serialNumber,
            string mcuId,
            string mcuName,
            string firmwareName,
            string firmwarePath,
            string firmwareChecksumSha256)
        {
            try
            {
                Post(
                    "api/box-reports/add-board",
                    new BoxBoardAdditionRequest(
                        userId,
                        PhoneOf(userId),
                        boxNumber,
                        boxSerial,
                        serialNumber,
                        mcuId,
                        mcuName,
                        firmwareName,
                        firmwarePath,
                        firmwareChecksumSha256,
                        Environment.MachineName));
            }
            catch (HttpRequestException ex) when (
                ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed)
            {
                AddDeviceRegistration(userId, serialNumber, mcuId, mcuName, firmwareName,
                    firmwarePath, firmwareChecksumSha256, "PRODUCTION");
            }
        }

/// <summary>
/// Надсилає результат rework-прошивки для конкретного замовлення.
/// </summary>
        public void AddReworkRegistration(
            string userId,
            string orderId,
            string serialNumber,
            string productName,
            string firmwareName,
            string firmwarePath,
            string firmwareChecksumSha256,
            string mcuId,
            string mcuName,
            string result)
        {
            Post(
                "api/rework-registrations",
                new ReworkRegistrationRequest(
                    userId,
                    PhoneOf(userId),
                    orderId,
                    serialNumber,
                    productName,
                    firmwareName,
                    firmwarePath,
                    firmwareChecksumSha256,
                    mcuId,
                    mcuName,
                    Environment.MachineName,
                    result));
        }

/// <summary>
/// Завантажує з сервера історію виробничих коробок.
/// </summary>
        public IReadOnlyList<BoxReport> LoadBoxReports()
        {
            return Get<List<BoxReport>>("api/box-reports") ?? new List<BoxReport>();
        }

        public IReadOnlyList<ReworkSummary>? LoadReworkSummaries(DateTime from)
        {
            string fromText = Uri.EscapeDataString(from.Date.ToString("O"));
            List<ReworkRegistrationResponse>? registrations =
                Get<List<ReworkRegistrationResponse>>(
                    $"api/rework-registrations?from={fromText}");

            if (registrations == null)
                return null;

            return registrations
                .GroupBy(item => new { item.OrderId, item.ProductName })
                .Select(group => new ReworkSummary
                {
                    OrderId = group.Key.OrderId,
                    ProductName = group.Key.ProductName,
                    FirmwareName = group.Select(item => item.FirmwareName).FirstOrDefault() ?? string.Empty,
                    Quantity = CountUniqueReworkBoards(group),
                    FirstCreatedAt = group.Min(item => item.CreatedAt),
                    LastCreatedAt = group.Max(item => item.CreatedAt)
                })
                .OrderByDescending(item => item.LastCreatedAt)
                .ToList();
        }

/// <summary>
/// Унікальні плати замовлення: звичайна — за серійником, D111111 — за MCU.
/// D111111 без MCU (сервер його не віддав) рахується окремо кожен запис.
/// </summary>
        private static int CountUniqueReworkBoards(IEnumerable<ReworkRegistrationResponse> registrations)
        {
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int unidentified = 0;

            foreach (ReworkRegistrationResponse item in registrations)
            {
                string serial = item.SerialNumber?.Trim() ?? string.Empty;
                string mcuId = item.McuId?.Trim() ?? string.Empty;

                if (UniqueBoardCounter.IsMissingSerial(serial) || serial.Length == 0)
                {
                    if (mcuId.Length == 0)
                        unidentified++;
                    else
                        keys.Add("MCU\u001F" + mcuId);
                }
                else
                {
                    keys.Add("SN\u001F" + serial);
                }
            }

            return keys.Count + unidentified;
        }

/// <summary>
/// Рахує серверні реєстрації плат від заданої дати за типом операції.
/// </summary>
        public int CountDeviceRegistrationsFrom(DateTime from, string registrationType)
        {
            string fromText = Uri.EscapeDataString(from.Date.ToString("O"));
            string typeText = Uri.EscapeDataString(registrationType);
            var response = Get<CountResponse>($"api/device-registrations/count?from={fromText}&type={typeText}");

            return response?.Count ?? 0;
        }

/// <summary>
/// Завантажує параметри rework-замовлення для flasher-режиму.
/// </summary>
        public ReworkOrderInfo? LoadReworkOrder(string orderId)
        {
            if (string.IsNullOrWhiteSpace(orderId))
                return null;

            string orderIdText = Uri.EscapeDataString(orderId.Trim());
            var response = Get<ReworkOrderResponse>($"api/order-requests/{orderIdText}/flasher");

            if (response == null)
                return null;

            return new ReworkOrderInfo
            {
                OrderId = response.Id.ToString(),
                FirmwareName = response.FirmwareName,
                FirmwarePath = response.FirmwarePath
            };
        }

        public IReadOnlyList<ReworkOrderInfo> LoadActiveReworkTasks()
        {
            List<DatePlanResponse>? tasks =
                Get<List<DatePlanResponse>>("api/date-plans/my-active");

            if (tasks == null)
                return Array.Empty<ReworkOrderInfo>();

            List<ProductResponse>? products =
                Get<List<ProductResponse>>("api/products");
            Dictionary<long, ProductResponse> productsById = products?
                .ToDictionary(product => product.Id)
                ?? new Dictionary<long, ProductResponse>();

            return tasks
                .Where(task => task.Rework == true
                    && task.Completed != true
                    && string.Equals(
                    task.Status,
                    "AWAITING_FLASH",
                    StringComparison.OrdinalIgnoreCase))
                .Select(task =>
                {
                    productsById.TryGetValue(
                        task.ProductId ?? 0,
                        out ProductResponse? product);

                    return new ReworkOrderInfo
                    {
                        TaskId = task.Id,
                        BoxId = task.BoxId,
                        OrderId = task.OrderRequestId?.ToString() ?? string.Empty,
                        TrackingNumber = task.TrackingNumberIn?.ToString() ?? string.Empty,
                        Quantity = task.Quantity ?? 0,
                        ProductName = product?.Name?.Trim()
                            ?? task.ProductName?.Trim()
                            ?? string.Empty,
                        FirmwareName = product?.FirmwareName?.Trim()
                            ?? task.FirmwareName?.Trim()
                            ?? string.Empty,
                        C0FirmwareName = product?.C0FirmwareName?.Trim()
                            ?? task.C0FirmwareName?.Trim()
                            ?? string.Empty,
                        G0FirmwareName = product?.G0FirmwareName?.Trim()
                            ?? task.G0FirmwareName?.Trim()
                            ?? string.Empty,
                        C0FirmwareId = product?.C0FirmwareId ?? task.C0FirmwareId,
                        G0FirmwareId = product?.G0FirmwareId ?? task.G0FirmwareId
                    };
                })
                .Where(task => !string.IsNullOrWhiteSpace(task.OrderId))
                .ToList();
        }

        /// <summary>
        /// Production task the flasher has taken on the site (Головна → Моя зміна): the
        /// product, its firmware and the quantity of the box. Null when none is taken.
        /// </summary>
        public ProductionTaskInfo? LoadActiveProductionTask()
        {
            List<DatePlanResponse>? tasks =
                Get<List<DatePlanResponse>>("api/date-plans/my-active");

            DatePlanResponse? task = tasks?
                .Where(item => item.Rework != true && item.Completed != true)
                .OrderByDescending(item => item.Id)
                .FirstOrDefault();
            if (task == null)
                return null;

            List<ProductResponse>? products =
                Get<List<ProductResponse>>("api/products");
            ProductResponse? product = products?
                .FirstOrDefault(item => item.Id == (task.ProductId ?? 0));

            return new ProductionTaskInfo
            {
                TaskId = task.Id,
                BoxId = task.BoxId,
                ProductionTaskId = task.ProductionTaskId,
                OperationName = task.OperationName?.Trim() ?? string.Empty,
                Quantity = task.Quantity ?? 0,
                ProductName = product?.Name?.Trim()
                    ?? task.ProductName?.Trim()
                    ?? string.Empty,
                BoardTypeName = product?.BoardTypeName?.Trim() ?? string.Empty,
                C0FirmwareName = product?.C0FirmwareName?.Trim()
                    ?? task.C0FirmwareName?.Trim()
                    ?? string.Empty,
                G0FirmwareName = product?.G0FirmwareName?.Trim()
                    ?? task.G0FirmwareName?.Trim()
                    ?? string.Empty,
                C0FirmwareId = product?.C0FirmwareId ?? task.C0FirmwareId,
                G0FirmwareId = product?.G0FirmwareId ?? task.G0FirmwareId
            };
        }

        public string DownloadFirmware(long firmwareId, string fileName)
        {
            FirmwareMetadataResponse? metadata = LoadFirmwareMetadata(firmwareId);
            string expectedChecksum = metadata?.DataChecksumSha256?.Trim() ?? string.Empty;
            // FCAT2 firmware with its parameters is named from them, as the site names it:
            // the download header may carry a name made from the firmware title instead.
            string? fcat2FileName = metadata == null ? null : BuildFcat2FileName(metadata);

            using HttpResponseMessage response = _httpClient
                .GetAsync($"api/firmware/{firmwareId}/download")
                .GetAwaiter().GetResult();
            response.EnsureSuccessStatusCode();

            string downloadFileName = fcat2FileName
                ?? response.Content.Headers.ContentDisposition?.FileNameStar
                ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                ?? fileName;
            downloadFileName = Path.GetFileName(downloadFileName);

            string safeFileName = string.Join("_", (downloadFileName ?? string.Empty)
                .Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
            if (string.IsNullOrWhiteSpace(safeFileName))
                safeFileName = $"firmware-{firmwareId}.hex";
            // Flashing checks the file name (c0_/g0_/fcat2_ … .hex): a name taken from the
            // product or firmware title when the header is missing has no extension.
            if (!safeFileName.EndsWith(".hex", StringComparison.OrdinalIgnoreCase))
                safeFileName += ".hex";

            string cacheDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FCatFlasher",
                "FirmwareCache");
            Directory.CreateDirectory(cacheDirectory);
            string localPath = Path.Combine(cacheDirectory, safeFileName);
            string temporaryPath = localPath + ".download";
            byte[] firmwareData = response.Content
                .ReadAsByteArrayAsync()
                .GetAwaiter()
                .GetResult();

            if (firmwareData.Length == 0)
                throw new InvalidDataException("Сервер повернув порожній файл прошивки.");

            if (response.Headers.TryGetValues(
                "X-Firmware-SHA256",
                out IEnumerable<string>? checksumValues))
            {
                expectedChecksum = checksumValues.FirstOrDefault()?.Trim()
                    ?? expectedChecksum;
            }

            string actualChecksum = Convert.ToHexString(SHA256.HashData(firmwareData)).ToLowerInvariant();
            if (expectedChecksum.Length == 64
                && !string.Equals(expectedChecksum, actualChecksum, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"Контрольна сума прошивки не збігається. Очікується {expectedChecksum}, отримано {actualChecksum}.");
            }

            File.WriteAllBytes(temporaryPath, firmwareData);
            string writtenChecksum = Convert.ToHexString(
                SHA256.HashData(File.ReadAllBytes(temporaryPath)))
                .ToLowerInvariant();
            if (!string.Equals(actualChecksum, writtenChecksum, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(temporaryPath);
                throw new InvalidDataException("Контрольна сума записаного файла прошивки не збігається.");
            }

            File.Move(temporaryPath, localPath, overwrite: true);
            File.WriteAllText(localPath + ".sha256", actualChecksum);
            return localPath;
        }

/// <summary>
/// Бібліотека прошивок на сервері з контрольними сумами файлів. null, якщо сервер недоступний
/// або відмовив (тоді перевірка йде за збереженою копією).
/// </summary>
        public IReadOnlyList<FirmwareLibraryEntry>? LoadFirmwareLibrary()
        {
            List<FirmwareMetadataResponse>? firmwares =
                Get<List<FirmwareMetadataResponse>>("api/firmware");
            return firmwares?
                .Select(firmware => new FirmwareLibraryEntry(
                    firmware.Id,
                    firmware.Name?.Trim() ?? string.Empty,
                    firmware.FileName?.Trim() ?? string.Empty,
                    firmware.DataChecksumSha256?.Trim().ToLowerInvariant() ?? string.Empty))
                .ToList();
        }

        private FirmwareMetadataResponse? LoadFirmwareMetadata(long firmwareId)
        {
            List<FirmwareMetadataResponse>? firmwares =
                Get<List<FirmwareMetadataResponse>>("api/firmware");
            return firmwares?.FirstOrDefault(firmware => firmware.Id == firmwareId);
        }

        /// <summary>
        /// FCAT2 file name from the firmware parameters, the way the site builds it:
        /// fcat2_ + the flags that are on (em1, ac1, ns1, dr1, es1, sl1) + it, pb, st, si, ad, pa.
        /// Null when the firmware is not FCAT2 or has no FCAT2 parameters (older firmware).
        /// </summary>
        internal static string? BuildFcat2FileName(FirmwareMetadataResponse firmware)
        {
            if (firmware.ImpactActivationThresholdMilliG is not int threshold ||
                firmware.PowerButtonHoldTimeSeconds is not int powerButton ||
                firmware.SafetyTimerSeconds is not int safetyTimer ||
                firmware.ActivatorSelfInitiationTimerSeconds is not int selfInitiation ||
                firmware.ActivationDelaySeconds is not int activationDelay ||
                firmware.PreArmMinDurationSeconds is not int preArm)
                return null;

            var parts = new List<string>();
            if (firmware.ExtendedModeOnly == true) parts.Add("em1");
            if (firmware.AccelerometerEnabled == true) parts.Add("ac1");
            if (firmware.NoSelfInitiation == true) parts.Add("ns1");
            if (firmware.DisarmResetsSelfInitiation == true) parts.Add("dr1");
            if (firmware.UseExternalSwitch == true) parts.Add("es1");
            if (firmware.SignalLastSeenTimeoutEnabled == true) parts.Add("sl1");
            parts.Add("it" + (threshold % 1000 == 0
                ? (threshold / 1000).ToString(CultureInfo.InvariantCulture)
                : $"{threshold / 1000}.{threshold % 1000 / 100}"));
            parts.Add("pb" + FormatFcat2Duration(powerButton));
            parts.Add("st" + FormatFcat2Duration(safetyTimer));
            parts.Add("si" + FormatFcat2Duration(selfInitiation));
            parts.Add("ad" + FormatFcat2Duration(activationDelay));
            parts.Add("pa" + FormatFcat2Duration(preArm));
            return "fcat2_" + string.Join("-", parts) + ".hex";
        }

        private static string FormatFcat2Duration(int seconds)
        {
            if (seconds == 0) return "0s";
            if (seconds % 3600 == 0) return seconds / 3600 + "h";
            if (seconds % 60 == 0) return seconds / 60 + "m";
            return seconds + "s";
        }

/// <summary>
/// Виконує синхронний GET і десеріалізує JSON-відповідь.
/// </summary>
        private TResponse? Get<TResponse>(string url)
        {
            using HttpResponseMessage response = _httpClient
                .GetAsync(url)
                .GetAwaiter()
                .GetResult();

            if (!response.IsSuccessStatusCode)
                return default;

            return response.Content
                .ReadFromJsonAsync<TResponse>(JsonOptions)
                .GetAwaiter()
                .GetResult();
        }

/// <summary>
/// Виконує POST і кидає виняток, якщо сервер повернув помилку.
/// </summary>
        private void Post<TRequest>(string url, TRequest request)
        {
            using HttpResponseMessage response = _httpClient
                .PostAsJsonAsync(url, request, JsonOptions)
                .GetAwaiter()
                .GetResult();

            EnsureSuccess("POST", url, response);
        }

/// <summary>
/// Виконує PUT і кидає виняток, якщо сервер повернув помилку.
/// </summary>
        private void Put<TRequest>(string url, TRequest request)
        {
            using HttpResponseMessage response = _httpClient
                .PutAsJsonAsync(url, request, JsonOptions)
                .GetAwaiter()
                .GetResult();

            EnsureSuccess("PUT", url, response);
        }

        private static void EnsureSuccess(string method, string url, HttpResponseMessage response)
        {
            if (response.IsSuccessStatusCode)
                return;

            string responseBody = response.Content
                .ReadAsStringAsync()
                .GetAwaiter()
                .GetResult();

            string details = string.IsNullOrWhiteSpace(responseBody)
                ? "відповідь без тексту"
                : responseBody.Trim();

            string? rejection = ServerRejection.Describe(response.StatusCode, responseBody);
            if (rejection != null)
                throw new HttpRequestException(
                    $"{char.ToUpperInvariant(rejection[0])}{rejection[1..]} ({method} {url}. {details})",
                    inner: null,
                    response.StatusCode);

            throw new HttpRequestException(
                $"{method} {url}: HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). {details}",
                inner: null,
                response.StatusCode);
        }

/// <summary>
/// Виконує POST із JSON-відповіддю.
/// </summary>
        private TResponse? Post<TRequest, TResponse>(string url, TRequest request)
        {
            using HttpResponseMessage response = _httpClient
                .PostAsJsonAsync(url, request, JsonOptions)
                .GetAwaiter()
                .GetResult();

            if (!response.IsSuccessStatusCode)
                return default;

            return response.Content
                .ReadFromJsonAsync<TResponse>(JsonOptions)
                .GetAwaiter()
                .GetResult();
        }

/// <summary>
/// Нормалізує базову адресу API та додає завершальний slash.
/// </summary>
        private static string NormalizeBaseUrl(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                return "http://localhost:8080/";

            return baseUrl.EndsWith("/")
                ? baseUrl
                : baseUrl + "/";
        }

        private sealed record LoginRequest(string Username, string Password);

        private sealed record LoginResponse(
            JsonElement Id,
            string Username,
            string FullName,
            string? Token);

        private sealed record DeviceRegistrationRequest(
            string UserId,
            string UserPhone,
            string SerialNumber,
            string McuId,
            string McuName,
            string FirmwareName,
            string FirmwarePath,
            string FirmwareChecksumSha256,
            string RegistrationType,
            string StationName);

        private sealed record BoxReportRequest(
            string UserId,
            string UserPhone,
            int BoxNumber,
            int Quantity,
            string FirmwareName,
            string SerialNumbersText,
            string FirstSerial,
            string LastSerial,
            string StationName);

        private sealed record BoxBoardAdditionRequest(
            string UserId,
            string UserPhone,
            int BoxNumber,
            string BoxSerial,
            string SerialNumber,
            string McuId,
            string McuName,
            string FirmwareName,
            string FirmwarePath,
            string FirmwareChecksumSha256,
            string StationName);

        private sealed record ReworkRegistrationRequest(
            string UserId,
            string UserPhone,
            string OrderId,
            string SerialNumber,
            string ProductName,
            string FirmwareName,
            string FirmwarePath,
            string FirmwareChecksumSha256,
            string McuId,
            string McuName,
            string StationName,
            string Result);

        private sealed record CountResponse(int Count);

        private sealed record ReworkOrderResponse(
            long Id,
            string FirmwareName,
            string FirmwarePath);

        private sealed record DatePlanResponse(
            long Id,
            [property: JsonPropertyName("box_id")] long? BoxId,
            long? ProductId,
            long? OrderRequestId,
            long? TrackingNumberIn,
            string? Status,
            string? ProductName,
            string? FirmwareName,
            bool? Rework,
            bool? Completed,
            int? Quantity,
            string? C0FirmwareName,
            string? G0FirmwareName,
            long? C0FirmwareId,
            long? G0FirmwareId,
            long? ProductionTaskId = null,
            string? OperationName = null);

        private sealed record ProductResponse(
            long Id,
            string? Name,
            string? FirmwareName,
            string? C0FirmwareName,
            string? G0FirmwareName,
            long? C0FirmwareId,
            long? G0FirmwareId,
            string? BoardTypeName = null);

        internal sealed record FirmwareMetadataResponse(
            long Id,
            string? Name,
            string? FileName,
            string? DataChecksumSha256,
            bool? ExtendedModeOnly = null,
            bool? AccelerometerEnabled = null,
            bool? NoSelfInitiation = null,
            bool? DisarmResetsSelfInitiation = null,
            bool? UseExternalSwitch = null,
            bool? SignalLastSeenTimeoutEnabled = null,
            int? ImpactActivationThresholdMilliG = null,
            int? PowerButtonHoldTimeSeconds = null,
            int? SafetyTimerSeconds = null,
            int? ActivatorSelfInitiationTimerSeconds = null,
            int? ActivationDelaySeconds = null,
            int? PreArmMinDurationSeconds = null);

        private sealed record ReworkRegistrationResponse(
            string OrderId,
            string SerialNumber,
            string ProductName,
            string FirmwareName,
            string McuName,
            string Result,
            DateTime CreatedAt,
            string? McuId = null);
    }

/// <summary>
/// Дані rework-замовлення, які потрібні flasher-додатку.
/// </summary>
    /// <summary>
    /// Production box the flasher took on the site: what to flash and how many.
    /// </summary>
    internal class ProductionTaskInfo
    {
        public long TaskId { get; set; }
        public long? BoxId { get; set; }
        public long? ProductionTaskId { get; set; }
        public string OperationName { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string BoardTypeName { get; set; } = string.Empty;
        public string C0FirmwareName { get; set; } = string.Empty;
        public string G0FirmwareName { get; set; } = string.Empty;
        public long? C0FirmwareId { get; set; }
        public long? G0FirmwareId { get; set; }

        public string DisplayName
        {
            get
            {
                string task = ProductionTaskId.HasValue ? $"Завдання №{ProductionTaskId}" : $"Завдання {TaskId}";
                string box = BoxId.HasValue ? $" · коробка {BoxId}" : string.Empty;
                string operation = string.IsNullOrWhiteSpace(OperationName) ? string.Empty : $" · {OperationName}";
                return $"{task}{box}{operation} · {ProductName} · {Quantity} шт";
            }
        }
    }

    internal class ReworkOrderInfo
    {
        public long TaskId { get; set; }
        public long? BoxId { get; set; }
        public string OrderId { get; set; } = string.Empty;
        public string TrackingNumber { get; set; } = string.Empty;
        public int Quantity { get; set; }
        public string ProductName { get; set; } = string.Empty;
        public string FirmwareName { get; set; } = string.Empty;
        public string FirmwarePath { get; set; } = string.Empty;
        public IReadOnlyList<string> FirmwareNames { get; set; } = Array.Empty<string>();
        public string C0FirmwareName { get; set; } = string.Empty;
        public string G0FirmwareName { get; set; } = string.Empty;
        public long? C0FirmwareId { get; set; }
        public long? G0FirmwareId { get; set; }
        public string RegistrationOrderId => string.IsNullOrWhiteSpace(TrackingNumber)
            ? OrderId
            : TrackingNumber;
        public string DisplayName
        {
            get
            {
                string parcelNumber = string.IsNullOrWhiteSpace(TrackingNumber)
                    ? OrderId
                    : TrackingNumber;

                string description = string.IsNullOrWhiteSpace(ProductName)
                    ? parcelNumber
                    : $"{parcelNumber} — {ProductName}";
                return TaskId > 0 ? $"Задача #{TaskId}: {description}" : description;
            }
        }
    }
}
