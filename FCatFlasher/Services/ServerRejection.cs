using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FCatFlasher.Services
{
    /// <summary>
    /// Відповіді сервера, після яких повторна відправка того самого запису не допоможе без змін:
    /// 422 — прошивки немає в бібліотеці, 400 — запис відхилено (наприклад, сервер не знає оператора).
    /// Обидві причини можна виправити на сервері, тому запис лишається в черзі. Виняток — запис без
    /// серійного номера: його сервер не прийме ніколи.
    /// </summary>
    internal static class ServerRejection
    {
        public static bool IsMissingFirmware(Exception ex) =>
            ex is HttpRequestException { StatusCode: HttpStatusCode.UnprocessableEntity };

        public static bool IsInvalidRecord(Exception ex) =>
            ex is HttpRequestException { StatusCode: HttpStatusCode.BadRequest };

        /// <summary>Запис не пройде, що б не виправили на сервері: 400 і немає серійного номера.</summary>
        public static bool IsHopeless(Exception ex, string serialNumber) =>
            IsInvalidRecord(ex) && string.IsNullOrWhiteSpace(serialNumber);

        /// <summary>Зрозумілий оператору текст для 422 і 400; null для інших відповідей.</summary>
        public static string? Describe(HttpStatusCode statusCode, string? responseBody)
        {
            string serverMessage = ExtractMessage(responseBody);
            string suffix = serverMessage.Length > 0 ? $" Сервер: «{serverMessage}»." : string.Empty;

            return statusCode switch
            {
                HttpStatusCode.UnprocessableEntity =>
                    "сервер не прийняв плату: прошивки немає в бібліотеці (HTTP 422)." + suffix,
                HttpStatusCode.BadRequest =>
                    "сервер відхилив запис, наприклад через невідомого оператора або без серійного номера (HTTP 400)." + suffix,
                _ => null
            };
        }

        /// <summary>Що стало із записом черги після відмови сервера.</summary>
        public static string QueueOutcome(Exception ex, string serialNumber) =>
            IsMissingFirmware(ex)
                ? " Запис залишено в черзі: завантажте цю прошивку в бібліотеку на сервері, " +
                  "і він відправиться під час наступної синхронізації."
                : IsHopeless(ex, serialNumber)
                    ? " Запис без серійного номера прибрано з черги " +
                      "(він лишається в локальній базі з позначкою про відмову)."
                    : IsInvalidRecord(ex)
                        ? " Запис залишено в черзі: після виправлення причини на сервері він відправиться " +
                          "під час наступної синхронізації."
                        : string.Empty;

        private static string ExtractMessage(string? responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
                return string.Empty;

            try
            {
                using JsonDocument document = JsonDocument.Parse(responseBody);
                foreach (string property in new[] { "message", "detail", "error" })
                {
                    if (document.RootElement.ValueKind == JsonValueKind.Object &&
                        document.RootElement.TryGetProperty(property, out JsonElement value) &&
                        value.ValueKind == JsonValueKind.String &&
                        !string.IsNullOrWhiteSpace(value.GetString()))
                        return value.GetString()!.Trim();
                }
            }
            catch (JsonException)
            {
            }

            return string.Empty;
        }
    }
}
