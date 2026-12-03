using FCatFlasher.Models;
using System.Net.Http;

namespace FCatFlasher.Services
{
/// <summary>
/// Авторизує користувача через API та кешує дані для локальних звітів.
/// </summary>
    internal class AuthenticationService(
        ApiService apiService,
        LocalDatabaseService localDatabaseService)
    {
        public string? LastLoginError { get; private set; }
        public string? LastSyncError { get; private set; }

/// <summary>
/// Авторизує користувача онлайн. Якщо сервер недоступний, впускає за останнім вдалим входом
/// на цьому ПК (локальний хеш пароля), як у PCBTester: робота й черга зберігаються локально,
/// а синхронізація повторно увійде на сервер, коли він стане доступним.
/// </summary>
        public CurrentUser? Login(string username, string password)
        {
            LastLoginError = null;
            LastSyncError = null;

            CurrentUser? user;
            try
            {
                user = apiService.Login(username, password);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                // Server unreachable: offline login with the credentials remembered on this PC.
                CurrentUser? offline = localDatabaseService.LoginOffline(username, password);
                if (offline != null)
                {
                    apiService.SetCredentials(username, password);
                    return offline;
                }

                LastLoginError = "Сервер недоступний, а локальних даних цього користувача немає. " +
                                 $"Для першого входу потрібне з’єднання із сервером. ({ex.Message})";
                return null;
            }

            if (user == null)
                return null;

            localDatabaseService.CacheUser(user, password);
            return user;
        }

        public string GetLastUsername()
        {
            try
            {
                return localDatabaseService.GetLastUsername();
            }
            catch
            {
                return string.Empty;
            }
        }
    }
}
