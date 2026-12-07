using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace FCatFlasher.Services
{
    /// <summary>
    /// Відповіді сервера, після яких повторна відправка того самого запису не допоможе без змін:
    /// 422 — прошивки немає в бібліотеці, 400 — запис некоректний (наприклад, без серійного номера).
    /// </summary>
    internal static class ServerRejection
    {
        public static bool IsMissingFirmware(Exception ex) =>
            ex is HttpRequestException { StatusCode: HttpStatusCode.UnprocessableEntity };

        public static bool IsInvalidRecord(Exception ex) =>
            ex is HttpRequestException { StatusCode: HttpStatusCode.BadRequest };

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
                    "сервер відхилив запис як некоректний, наприклад без серійного номера (HTTP 400)." + suffix,
                _ => null
            };
        }

        /// <summary>Що стало із записом черги після відмови сервера.</summary>
        public static string QueueOutcome(Exception ex) =>
            IsMissingFirmware(ex)
                ? " Запис залишено в черзі: завантажте цю прошивку в бібліотеку на сервері, " +
                  "і він відправиться під час наступної синхронізації."
                : IsInvalidRecord(ex)
                    ? " Повторна відправка не допоможе, тому запис прибрано з черги " +
                      "(він лишається в локальній базі з позначкою про відмову)."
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
