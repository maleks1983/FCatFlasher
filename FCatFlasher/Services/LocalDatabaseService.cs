using FCatFlasher.Models;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Security.Cryptography;

namespace FCatFlasher.Services
{
/// <summary>
/// SQLite-сховище для офлайн-логіну, черги реєстрацій, rework і коробок.
/// </summary>
    internal class LocalDatabaseService
    {
        private readonly string _connectionString;
        private readonly object _syncLock = new();

        public void SaveFlashedBoard(string userId, string orderId, string serialNumber,
            string mcuId, string mcuName, string firmwareName, string registrationType,
            string productName, string firmwarePath,
            ProductionBoxState? boxState = null, BoxReport? completedBox = null)
        {
            string firmwareFileName = GetFileNameFromPath(firmwarePath);
            string firmwareChecksumSha256 = CalculateFirmwareChecksum(firmwarePath);
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            AddPendingDeviceRegistration(connection, transaction, userId, orderId,
                serialNumber, mcuId, mcuName, firmwareName, firmwareFileName,
                firmwareChecksumSha256, registrationType);
            if (registrationType == "REWORK")
                AddPendingReworkRegistration(connection, transaction, userId, orderId,
                    serialNumber, productName, firmwareName, firmwarePath,
                    firmwareChecksumSha256, mcuId, mcuName, "OK");
            if (boxState != null)
            {
                SaveProductionBox(connection, transaction, userId, boxState);
                if (completedBox != null)
                    AddPendingBoxReport(connection, transaction, userId, completedBox);
            }
            transaction.Commit();
        }

        public ProductionBoxState? LoadProductionBox(string userId)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT state_json FROM production_box_state WHERE user_id = $userId";
            command.Parameters.AddWithValue("$userId", userId);
            return command.ExecuteScalar() is string json
                ? System.Text.Json.JsonSerializer.Deserialize<ProductionBoxState>(json)
                : null;
        }

        public void CompleteProductionBox(string userId, BoxReport report, ProductionBoxState nextBox)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();
            AddPendingBoxReport(connection, transaction, userId, report);
            SaveProductionBox(connection, transaction, userId, nextBox);
            transaction.Commit();
        }

        private static void SaveProductionBox(SqliteConnection connection, SqliteTransaction transaction,
            string userId, ProductionBoxState state)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO production_box_state (user_id, state_json) VALUES ($userId, $state)
                ON CONFLICT(user_id) DO UPDATE SET state_json = excluded.state_json;
                """;
            command.Parameters.AddWithValue("$userId", userId);
            command.Parameters.AddWithValue("$state", System.Text.Json.JsonSerializer.Serialize(state));
            command.ExecuteNonQuery();
        }

/// <summary>
/// Створює connection string до локальної бази у LocalApplicationData.
/// </summary>
        public LocalDatabaseService(string? databasePath = null)
        {
            databasePath ??= Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FCatFlasher",
                "offline.db");

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databasePath))!);

            _connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = databasePath
            }.ToString();
        }

/// <summary>
/// Створює таблиці та виконує легкі міграції локальної схеми.
/// </summary>
        public void Initialize()
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                CREATE TABLE IF NOT EXISTS production_box_state (
                    user_id TEXT PRIMARY KEY,
                    state_json TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS cached_users (
                    user_id TEXT PRIMARY KEY,
                    username TEXT NOT NULL UNIQUE,
                    full_name TEXT NOT NULL DEFAULT '',
                    password_hash TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS pending_device_registrations (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id TEXT NOT NULL,
                    order_id TEXT NOT NULL DEFAULT '',
                    serial_number TEXT NOT NULL,
                    mcu_id TEXT NOT NULL DEFAULT '',
                    mcu_name TEXT NOT NULL DEFAULT '',
                    firmware_name TEXT NOT NULL DEFAULT '',
                    firmware_path TEXT NOT NULL DEFAULT '',
                    firmware_checksum_sha256 TEXT NOT NULL DEFAULT '',
                    registration_type TEXT NOT NULL DEFAULT 'PRODUCTION',
                    created_at_ticks INTEGER NOT NULL,
                    is_synced INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS pending_box_reports (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id TEXT NOT NULL,
                    box_number INTEGER NOT NULL,
                    quantity INTEGER NOT NULL,
                    firmware_name TEXT NOT NULL DEFAULT '',
                    serial_numbers TEXT NOT NULL DEFAULT '',
                    first_serial TEXT NOT NULL DEFAULT '',
                    last_serial TEXT NOT NULL DEFAULT '',
                    created_at_ticks INTEGER NOT NULL,
                    is_synced INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS pending_rework_registrations (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    user_id TEXT NOT NULL,
                    order_id TEXT NOT NULL DEFAULT '',
                    serial_number TEXT NOT NULL,
                    firmware_name TEXT NOT NULL DEFAULT '',
                    firmware_path TEXT NOT NULL DEFAULT '',
                    mcu_id TEXT NOT NULL DEFAULT '',
                    mcu_name TEXT NOT NULL DEFAULT '',
                    result TEXT NOT NULL DEFAULT 'OK',
                    created_at_ticks INTEGER NOT NULL,
                    is_synced INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS diagnostic_reports (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    code TEXT NOT NULL DEFAULT '',
                    ser TEXT NOT NULL DEFAULT '',
                    out_io TEXT NOT NULL DEFAULT '',
                    out_hs TEXT NOT NULL DEFAULT '',
                    out_ls TEXT NOT NULL DEFAULT '',
                    adc TEXT NOT NULL DEFAULT '',
                    bat TEXT NOT NULL DEFAULT '',
                    led_act TEXT NOT NULL DEFAULT '',
                    led_sta TEXT NOT NULL DEFAULT '',
                    led_err TEXT NOT NULL DEFAULT '',
                    acc TEXT NOT NULL DEFAULT '',
                    buz TEXT NOT NULL DEFAULT '',
                    sig TEXT NOT NULL DEFAULT '',
                    full_pack TEXT NOT NULL DEFAULT '',
                    errors TEXT NOT NULL DEFAULT '',
                    created_at TEXT NOT NULL
                );
                """;

            command.ExecuteNonQuery();
            EnsureCachedUsersTextId(connection);
            EnsureColumn(connection, "pending_device_registrations", "order_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_device_registrations", "mcu_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_device_registrations", "registration_type", "TEXT NOT NULL DEFAULT 'PRODUCTION'");
            EnsureColumn(connection, "pending_device_registrations", "firmware_path", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_device_registrations", "firmware_checksum_sha256", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_box_reports", "serial_numbers", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_rework_registrations", "mcu_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_rework_registrations", "product_name", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_rework_registrations", "firmware_checksum_sha256", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_device_registrations", "is_synced", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(connection, "pending_box_reports", "is_synced", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(connection, "pending_rework_registrations", "is_synced", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(connection, "pending_device_registrations", "revision", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumn(connection, "pending_box_reports", "revision", "INTEGER NOT NULL DEFAULT 1");
            EnsureColumn(connection, "pending_rework_registrations", "revision", "INTEGER NOT NULL DEFAULT 1");
            // BOX_ADD: плата, додана в уже завершену коробку (box_serial - будь-яка плата цієї коробки).
            EnsureColumn(connection, "pending_device_registrations", "operation", "TEXT NOT NULL DEFAULT 'ADD'");
            EnsureColumn(connection, "pending_device_registrations", "box_number", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(connection, "pending_device_registrations", "box_serial", "TEXT NOT NULL DEFAULT ''");
            // REPLACE: плата serial_number замінила плату old_serial_number.
            EnsureColumn(connection, "pending_device_registrations", "old_serial_number", "TEXT NOT NULL DEFAULT ''");
            // is_synced = 2: запис без серійного номера, який сервер відхилив (HTTP 400); причина в sync_error.
            EnsureColumn(connection, "pending_device_registrations", "sync_error", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(connection, "pending_rework_registrations", "sync_error", "TEXT NOT NULL DEFAULT ''");
            // queued_*: дані плати, які ще мають піти на сервер, якщо плату замінили до синхронізації
            // (сам рядок уже переписано на нову плату, а заміну сервер отримає окремим REPLACE).
            foreach (string column in new[] { "queued_serial_number", "queued_mcu_id", "queued_mcu_name",
                         "queued_firmware_name", "queued_firmware_path", "queued_firmware_checksum_sha256" })
                EnsureColumn(connection, "pending_device_registrations", column, "TEXT NOT NULL DEFAULT ''");
            RequeueRejected(connection);
            EnsureUniquePendingReworkSerials(connection);
            EnsureUniqueMissingSerialMcus(connection);
        }

/// <summary>
/// Попередня версія прибирала з черги кожен запис із відповіддю 400, зокрема через невідомого
/// оператора. Записи із серійним номером повертаються в чергу.
/// </summary>
        private static void RequeueRejected(SqliteConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE pending_device_registrations SET is_synced = 0, sync_error = ''
                WHERE is_synced = 2 AND trim(serial_number) <> '';
                UPDATE pending_rework_registrations SET is_synced = 0, sync_error = ''
                WHERE is_synced = 2 AND trim(serial_number) <> '';
                """;
            command.ExecuteNonQuery();
        }

        public void SaveDiagnosticReport(string code, string report, bool passed)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in report.Split('\n'))
            {
                int separator = line.IndexOf(':');
                if (separator <= 0)
                    continue;

                values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
            }

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                INSERT INTO diagnostic_reports
                    (code, ser, out_io, out_hs, out_ls, adc, bat, led_act, led_sta,
                     led_err, acc, buz, sig, full_pack, errors, created_at)
                VALUES
                    ($code, $ser, $out_io, $out_hs, $out_ls, $adc, $bat, $led_act,
                     $led_sta, $led_err, $acc, $buz, $sig, $full_pack, $errors, $created_at);
                """;

            command.Parameters.AddWithValue("$code", code);
            foreach (string key in new[] { "ser", "out_io", "out_hs", "out_ls", "adc", "bat", "led_act", "led_sta", "led_err", "acc", "buz", "sig" })
                command.Parameters.AddWithValue("$" + key, values.GetValueOrDefault(key, ""));
            command.Parameters.AddWithValue("$full_pack", report);
            command.Parameters.AddWithValue("$errors", passed ? "" : string.Join(", ", values.Where(pair => pair.Value.Contains("ERR", StringComparison.OrdinalIgnoreCase)).Select(pair => pair.Key)));
            command.Parameters.AddWithValue("$created_at", DateTime.Now.ToString("O"));
            command.ExecuteNonQuery();
        }

/// <summary>
/// Кешує користувача для майбутнього офлайн-логіну.
/// </summary>
        public void CacheUser(CurrentUser user, string password)
        {
            using var connection = OpenConnection();
            using var transaction = connection.BeginTransaction();

            using var migrateCommand = connection.CreateCommand();
            migrateCommand.Transaction = transaction;
            migrateCommand.CommandText =
                """
                UPDATE pending_device_registrations
                SET user_id = $userId
                WHERE user_id IN (
                    SELECT user_id FROM cached_users WHERE lower(username) = lower($username)
                )
                OR NOT EXISTS (
                    SELECT 1 FROM cached_users WHERE cached_users.user_id = pending_device_registrations.user_id
                );

                UPDATE pending_box_reports
                SET user_id = $userId
                WHERE user_id IN (
                    SELECT user_id FROM cached_users WHERE lower(username) = lower($username)
                )
                OR NOT EXISTS (
                    SELECT 1 FROM cached_users WHERE cached_users.user_id = pending_box_reports.user_id
                );

                UPDATE pending_rework_registrations
                SET user_id = $userId
                WHERE user_id IN (
                    SELECT user_id FROM cached_users WHERE lower(username) = lower($username)
                )
                OR NOT EXISTS (
                    SELECT 1 FROM cached_users WHERE cached_users.user_id = pending_rework_registrations.user_id
                );

                -- The server id of the operator can change (hash of the UUID -> users.flasher_id):
                -- the current box of the same login moves to the new id.
                UPDATE production_box_state
                SET user_id = $userId
                WHERE user_id = (
                    SELECT user_id FROM cached_users
                    WHERE lower(username) = lower($username) AND user_id <> $userId
                    LIMIT 1
                )
                AND NOT EXISTS (SELECT 1 FROM production_box_state WHERE user_id = $userId);
                """;
            migrateCommand.Parameters.AddWithValue("$userId", user.Id);
            migrateCommand.Parameters.AddWithValue("$username", user.Username.Trim());
            migrateCommand.ExecuteNonQuery();

            using var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText =
                """
                INSERT INTO cached_users (user_id, username, full_name, password_hash)
                VALUES ($userId, $username, $fullName, $passwordHash)
                ON CONFLICT(username) DO UPDATE SET
                    user_id = excluded.user_id,
                    full_name = excluded.full_name,
                    password_hash = excluded.password_hash;
                """;

            command.Parameters.AddWithValue("$userId", user.Id);
            command.Parameters.AddWithValue("$username", user.Username);
            command.Parameters.AddWithValue("$fullName", user.FullName);
            command.Parameters.AddWithValue("$passwordHash", PasswordHasher.Hash(password));

            command.ExecuteNonQuery();
            transaction.Commit();
        }

/// <summary>
/// Авторизує користувача за локально збереженим хешем пароля.
/// </summary>
        public CurrentUser? LoginOffline(string username, string password)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT user_id, username, full_name, password_hash
                FROM cached_users
                WHERE lower(username) = lower($username)
                LIMIT 1;
                """;

            command.Parameters.AddWithValue("$username", username.Trim());

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
                return null;

            string passwordHash = reader.GetString(3);

            if (!PasswordHasher.Verify(password, passwordHash))
                return null;

            return new CurrentUser
            {
                Id = reader.GetString(0),
                Username = reader.GetString(1),
                FullName = reader.GetString(2),
                IsOffline = true
            };
        }

/// <summary>
/// Додає або оновлює локальну реєстрацію плати для майбутньої синхронізації.
/// </summary>
        public void AddPendingDeviceRegistration(
            string userId,
            string orderId,
            string serialNumber,
            string mcuId,
            string mcuName,
            string firmwareName,
            string registrationType)
        {
            AddPendingDeviceRegistration(userId, orderId, serialNumber, mcuId, mcuName,
                firmwareName, string.Empty, string.Empty, registrationType);
        }

        public void AddPendingDeviceRegistration(
            string userId,
            string orderId,
            string serialNumber,
            string mcuId,
            string mcuName,
            string firmwareName,
            string firmwarePath,
            string firmwareChecksumSha256,
            string registrationType)
        {
            using var connection = OpenConnection();
            AddPendingDeviceRegistration(connection, null, userId, orderId, serialNumber, mcuId, mcuName,
                firmwareName, firmwarePath, firmwareChecksumSha256, registrationType);
        }

        private static void AddPendingDeviceRegistration(
            SqliteConnection connection, SqliteTransaction? transaction,
            string userId,
            string orderId,
            string serialNumber,
            string mcuId,
            string mcuName,
            string firmwareName,
            string firmwarePath,
            string firmwareChecksumSha256,
            string registrationType)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText =
                """
                INSERT INTO pending_device_registrations
                    (user_id, order_id, serial_number, mcu_id, mcu_name, firmware_name, firmware_path, firmware_checksum_sha256, registration_type, created_at_ticks)
                VALUES
                    ($userId, $orderId, $serialNumber, $mcuId, $mcuName, $firmwareName, $firmwarePath, $firmwareChecksumSha256, $registrationType, $createdAtTicks)
                ON CONFLICT DO UPDATE SET
                    user_id = excluded.user_id,
                    order_id = excluded.order_id,
                    serial_number = excluded.serial_number,
                    mcu_id = excluded.mcu_id,
                    mcu_name = excluded.mcu_name,
                    firmware_name = excluded.firmware_name,
                    firmware_path = excluded.firmware_path,
                    firmware_checksum_sha256 = excluded.firmware_checksum_sha256,
                    registration_type = excluded.registration_type,
                    created_at_ticks = excluded.created_at_ticks,
                    is_synced = 0,
                    sync_error = '',
                    revision = revision + 1;
                """;

            command.Parameters.AddWithValue("$userId", userId);
            command.Parameters.AddWithValue("$orderId", orderId);
            command.Parameters.AddWithValue("$serialNumber", serialNumber);
            string normalizedMcuName = NormalizeMcuName(mcuName);
            string normalizedMcuId = NormalizeMcuName(mcuId);
            command.Parameters.AddWithValue("$mcuId", normalizedMcuId);
            command.Parameters.AddWithValue("$mcuName", normalizedMcuName);
            command.Parameters.AddWithValue("$firmwareName", firmwareName);
            command.Parameters.AddWithValue("$firmwarePath", GetFileNameFromPath(firmwarePath));
            command.Parameters.AddWithValue("$firmwareChecksumSha256", firmwareChecksumSha256);
            command.Parameters.AddWithValue("$registrationType", registrationType);
            command.Parameters.AddWithValue("$createdAtTicks", DateTime.Now.Ticks);

            command.ExecuteNonQuery();
        }

/// <summary>
/// "Додати плату в коробку", одна транзакція:
/// реєстрація плати (BOX_ADD, на сервер іде через api/box-reports/add-board) і новий склад
/// коробки (кількість, діапазон). Повертає true, якщо коробку вже було відправлено на сервер:
/// тоді її оновить сам сервер, а локальний звіт повторно не відправляється.
/// </summary>
        public bool AddBoardToCompletedBox(string userId, BoxReport updatedBox, string boxSerial,
            string serialNumber, string mcuId, string mcuName, string firmwareName, string firmwarePath)
        {
            string checksum = CalculateFirmwareChecksum(firmwarePath);
            lock (_syncLock)
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                bool synced;
                using (var find = connection.CreateCommand())
                {
                    find.Transaction = transaction;
                    find.CommandText = "SELECT is_synced FROM pending_box_reports WHERE id = $id;";
                    find.Parameters.AddWithValue("$id", updatedBox.LocalId);
                    object? value = find.ExecuteScalar();
                    if (value == null || value == DBNull.Value)
                        throw new InvalidOperationException($"Коробку № {updatedBox.BoxNumber} не знайдено в локальній базі.");
                    synced = Convert.ToInt64(value) != 0;
                }

                using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText =
                        """
                        INSERT INTO pending_device_registrations
                            (user_id, order_id, serial_number, mcu_id, mcu_name, firmware_name, firmware_path,
                             firmware_checksum_sha256, registration_type, created_at_ticks,
                             operation, box_number, box_serial)
                        VALUES
                            ($userId, '', $serialNumber, $mcuId, $mcuName, $firmwareName, $firmwarePath,
                             $checksum, 'PRODUCTION', $createdAtTicks, 'BOX_ADD', $boxNumber, $boxSerial);
                        """;
                    insert.Parameters.AddWithValue("$userId", userId);
                    insert.Parameters.AddWithValue("$serialNumber", serialNumber);
                    insert.Parameters.AddWithValue("$mcuId", NormalizeMcuName(mcuId));
                    insert.Parameters.AddWithValue("$mcuName", NormalizeMcuName(mcuName));
                    insert.Parameters.AddWithValue("$firmwareName", firmwareName);
                    insert.Parameters.AddWithValue("$firmwarePath", GetFileNameFromPath(firmwarePath));
                    insert.Parameters.AddWithValue("$checksum", checksum);
                    insert.Parameters.AddWithValue("$createdAtTicks", DateTime.Now.Ticks);
                    insert.Parameters.AddWithValue("$boxNumber", updatedBox.BoxNumber);
                    insert.Parameters.AddWithValue("$boxSerial", boxSerial);
                    insert.ExecuteNonQuery();
                }

                UpdateBoxContents(connection, transaction, updatedBox);
                transaction.Commit();
                return synced;
            }
        }

/// <summary>
/// Новий склад завершеної коробки. is_synced не змінюється: відправлену коробку оновлює сам сервер
/// (BOX_ADD, REPLACE), невідправлена піде на сервер уже з новим складом.
/// </summary>
        private static void UpdateBoxContents(SqliteConnection connection, SqliteTransaction transaction,
            BoxReport box)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE pending_box_reports
                SET quantity = $quantity,
                    serial_numbers = $serialNumbers,
                    first_serial = $firstSerial,
                    last_serial = $lastSerial,
                    revision = revision + 1
                WHERE id = $id;
                """;
            update.Parameters.AddWithValue("$quantity", box.Quantity);
            update.Parameters.AddWithValue("$serialNumbers", box.SerialNumbersText);
            update.Parameters.AddWithValue("$firstSerial", box.FirstSerial);
            update.Parameters.AddWithValue("$lastSerial", box.LastSerial);
            update.Parameters.AddWithValue("$id", box.LocalId);
            update.ExecuteNonQuery();
        }

/// <summary>
/// Виробнича плата за серійним номером або MCU ID (найновіший запис на цьому ПК).
/// Плати, які вже замінено, не повертаються. Null, якщо на цьому ПК такої плати немає.
/// </summary>
        public ProductionBoard? FindProductionBoard(string serialOrMcuId)
        {
            string value = serialOrMcuId.Trim();
            if (value.Length == 0)
                return null;

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT d.serial_number, d.mcu_id, d.firmware_name, d.created_at_ticks
                FROM pending_device_registrations d
                WHERE d.registration_type = 'PRODUCTION'
                  AND (d.serial_number = $value COLLATE NOCASE OR d.mcu_id = $value COLLATE NOCASE)
                  AND NOT EXISTS (
                      SELECT 1 FROM pending_device_registrations r
                      WHERE r.operation = 'REPLACE' AND r.id > d.id
                        AND r.old_serial_number = d.serial_number COLLATE NOCASE)
                ORDER BY d.id DESC
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$value", value);
            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read()
                ? new ProductionBoard(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                    new DateTime(reader.GetInt64(3)))
                : null;
        }

/// <summary>
/// Номер коробки на цьому ПК, в якій лежить плата: незавершена або найновіша завершена.
/// </summary>
        public int? FindBoxNumberOfSerial(string serialNumber)
        {
            using var connection = OpenConnection();
            foreach ((_, ProductionBoxState state) in LoadProductionBoxes(connection, null))
            {
                if (state.SerialNumbers.Contains(serialNumber, StringComparer.OrdinalIgnoreCase))
                    return state.BoxNumber;
            }

            return LoadPendingBoxReports()
                .FirstOrDefault(report => BoxReportEditor.Contains(report, serialNumber))?.BoxNumber;
        }

/// <summary>
/// "Заміна плати", одна транзакція: запис REPLACE у чергу (на сервер іде PUT за старим серійником),
/// запис прошивки плати на цьому ПК переписано на нову плату (як на сервері) і новий серійник на
/// місці старого в коробці: незавершеній (будь-якого оператора цього ПК) або завершеній.
/// Плату, прошиту на іншому ПК, змінює лише сервер. Повертає змінену коробку; null, якщо склад
/// коробок не змінився.
/// </summary>
        public ReplacedBox? ReplaceBoard(string userId, string oldSerial, string newSerial,
            string mcuId, string mcuName, string firmwareName, string firmwarePath)
        {
            string checksum = CalculateFirmwareChecksum(firmwarePath);
            lock (_syncLock)
            {
                using var connection = OpenConnection();
                using var transaction = connection.BeginTransaction();
                using (var insert = connection.CreateCommand())
                {
                    insert.Transaction = transaction;
                    insert.CommandText =
                        """
                        INSERT INTO pending_device_registrations
                            (user_id, order_id, serial_number, mcu_id, mcu_name, firmware_name, firmware_path,
                             firmware_checksum_sha256, registration_type, created_at_ticks,
                             operation, old_serial_number)
                        VALUES
                            ($userId, '', $serialNumber, $mcuId, $mcuName, $firmwareName, $firmwarePath,
                             $checksum, 'PRODUCTION', $createdAtTicks, 'REPLACE', $oldSerial);
                        """;
                    insert.Parameters.AddWithValue("$userId", userId);
                    insert.Parameters.AddWithValue("$serialNumber", newSerial);
                    insert.Parameters.AddWithValue("$mcuId", NormalizeMcuName(mcuId));
                    insert.Parameters.AddWithValue("$mcuName", NormalizeMcuName(mcuName));
                    insert.Parameters.AddWithValue("$firmwareName", firmwareName);
                    insert.Parameters.AddWithValue("$firmwarePath", GetFileNameFromPath(firmwarePath));
                    insert.Parameters.AddWithValue("$checksum", checksum);
                    insert.Parameters.AddWithValue("$createdAtTicks", DateTime.Now.Ticks);
                    insert.Parameters.AddWithValue("$oldSerial", oldSerial);
                    insert.ExecuteNonQuery();
                }

                RewriteFlashedBoard(connection, transaction, oldSerial, newSerial, mcuId, mcuName,
                    firmwareName, firmwarePath, checksum);

                ReplacedBox? box = string.Equals(oldSerial, newSerial, StringComparison.OrdinalIgnoreCase)
                    ? null
                    : ReplaceSerialInBox(connection, transaction, oldSerial, newSerial);
                transaction.Commit();
                return box;
            }
        }

/// <summary>
/// Запис прошивки плати на цьому ПК (найновіший, не REPLACE) переписується на нову плату, як це
/// робить сервер: серійник, MCU і прошивка; дата прошивки лишається. Якщо запис ще не відправлено,
/// його попередні дані зберігаються в queued_*: сервер спершу отримає стару плату, потім заміну.
/// </summary>
        private static void RewriteFlashedBoard(SqliteConnection connection, SqliteTransaction transaction,
            string oldSerial, string newSerial, string mcuId, string mcuName, string firmwareName,
            string firmwarePath, string checksum)
        {
            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText =
                """
                UPDATE pending_device_registrations
                SET queued_serial_number = CASE WHEN is_synced = 0 AND queued_serial_number = ''
                        THEN serial_number ELSE queued_serial_number END,
                    queued_mcu_id = CASE WHEN is_synced = 0 AND queued_serial_number = ''
                        THEN mcu_id ELSE queued_mcu_id END,
                    queued_mcu_name = CASE WHEN is_synced = 0 AND queued_serial_number = ''
                        THEN mcu_name ELSE queued_mcu_name END,
                    queued_firmware_name = CASE WHEN is_synced = 0 AND queued_serial_number = ''
                        THEN firmware_name ELSE queued_firmware_name END,
                    queued_firmware_path = CASE WHEN is_synced = 0 AND queued_serial_number = ''
                        THEN firmware_path ELSE queued_firmware_path END,
                    queued_firmware_checksum_sha256 = CASE WHEN is_synced = 0 AND queued_serial_number = ''
                        THEN firmware_checksum_sha256 ELSE queued_firmware_checksum_sha256 END,
                    serial_number = $newSerial,
                    mcu_id = CASE WHEN $mcuId <> '' THEN $mcuId ELSE mcu_id END,
                    mcu_name = CASE WHEN $mcuName <> '' THEN $mcuName ELSE mcu_name END,
                    firmware_name = $firmwareName,
                    firmware_path = $firmwarePath,
                    firmware_checksum_sha256 = $checksum
                WHERE id = (
                    SELECT id FROM pending_device_registrations
                    WHERE serial_number = $oldSerial COLLATE NOCASE
                      AND registration_type = 'PRODUCTION'
                      AND operation <> 'REPLACE'
                    ORDER BY id DESC
                    LIMIT 1);
                """;
            update.Parameters.AddWithValue("$oldSerial", oldSerial);
            update.Parameters.AddWithValue("$newSerial", newSerial);
            update.Parameters.AddWithValue("$mcuId", NormalizeMcuName(mcuId));
            update.Parameters.AddWithValue("$mcuName", NormalizeMcuName(mcuName));
            update.Parameters.AddWithValue("$firmwareName", firmwareName);
            update.Parameters.AddWithValue("$firmwarePath", GetFileNameFromPath(firmwarePath));
            update.Parameters.AddWithValue("$checksum", checksum);
            update.ExecuteNonQuery();
        }

        private ReplacedBox? ReplaceSerialInBox(SqliteConnection connection, SqliteTransaction transaction,
            string oldSerial, string newSerial)
        {
            foreach ((string boxUserId, ProductionBoxState state) in LoadProductionBoxes(connection, transaction))
            {
                if (!state.SerialNumbers.Contains(oldSerial, StringComparer.OrdinalIgnoreCase))
                    continue;

                state.SerialNumbers = state.SerialNumbers
                    .Select(serial => string.Equals(serial, oldSerial, StringComparison.OrdinalIgnoreCase)
                        ? newSerial
                        : serial)
                    .ToList();
                SaveProductionBox(connection, transaction, boxUserId, state);
                return new ReplacedBox(state.BoxNumber, boxUserId, IsSynced: false, string.Empty);
            }

            BoxReport? report = LoadPendingBoxReports()
                .FirstOrDefault(item => BoxReportEditor.Contains(item, oldSerial));
            if (report == null)
                return null;

            if (!BoxReportEditor.TryReplace(report, oldSerial, newSerial, out BoxReport updated, out string error))
                throw new InvalidOperationException(error);

            UpdateBoxContents(connection, transaction, updated);
            return new ReplacedBox(report.BoxNumber, null, report.IsSynced, updated.SerialNumbersText);
        }

        private static List<(string UserId, ProductionBoxState State)> LoadProductionBoxes(
            SqliteConnection connection, SqliteTransaction? transaction)
        {
            var boxes = new List<(string, ProductionBoxState)>();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT user_id, state_json FROM production_box_state;";
            using SqliteDataReader reader = command.ExecuteReader();
            while (reader.Read())
            {
                ProductionBoxState? state =
                    System.Text.Json.JsonSerializer.Deserialize<ProductionBoxState>(reader.GetString(1));
                if (state != null)
                    boxes.Add((reader.GetString(0), state));
            }
            return boxes;
        }

/// <summary>
/// Логін (телефон) закешованого користувача за його id; null, якщо такого немає.
/// </summary>
        public string? FindCachedUserPhone(string userId)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT username FROM cached_users WHERE user_id = $userId LIMIT 1;";
            command.Parameters.AddWithValue("$userId", userId);
            return command.ExecuteScalar() as string;
        }

/// <summary>
/// Файл і SHA-256 виробничої прошивки, якою прошито плату (найновіша локальна реєстрація).
/// </summary>
        public (string FileName, string Checksum)? FindProductionFirmwareOfSerial(string serialNumber)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                SELECT firmware_path, firmware_checksum_sha256
                FROM pending_device_registrations
                WHERE serial_number = $serial COLLATE NOCASE
                  AND registration_type = 'PRODUCTION'
                  AND operation <> 'REPLACE'
                  AND firmware_path <> ''
                ORDER BY id DESC
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$serial", serialNumber);
            using SqliteDataReader reader = command.ExecuteReader();
            return reader.Read() ? (reader.GetString(0), reader.GetString(1)) : null;
        }

        public static string CalculateFileChecksum(string path) => CalculateFirmwareChecksum(path);

/// <summary>
/// Зберігає локальний звіт коробки, якщо API недоступний.
/// </summary>
        public void AddPendingBoxReport(string userId, BoxReport report)
        {
            using var connection = OpenConnection();
            AddPendingBoxReport(connection, null, userId, report);
        }

        private static void AddPendingBoxReport(SqliteConnection connection, SqliteTransaction? transaction,
            string userId, BoxReport report)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;

            command.CommandText =
                """
                INSERT INTO pending_box_reports
                    (user_id, box_number, quantity, firmware_name, serial_numbers, first_serial, last_serial, created_at_ticks)
                VALUES
                    ($userId, $boxNumber, $quantity, $firmwareName, $serialNumbers, $firstSerial, $lastSerial, $createdAtTicks);
                """;

            command.Parameters.AddWithValue("$userId", userId);
            command.Parameters.AddWithValue("$boxNumber", report.BoxNumber);
            command.Parameters.AddWithValue("$quantity", report.Quantity);
            command.Parameters.AddWithValue("$firmwareName", report.FirmwareName);
            command.Parameters.AddWithValue("$serialNumbers", report.SerialNumbersText);
            command.Parameters.AddWithValue("$firstSerial", report.FirstSerial);
            command.Parameters.AddWithValue("$lastSerial", report.LastSerial);
            command.Parameters.AddWithValue("$createdAtTicks", DateTime.Now.Ticks);

            command.ExecuteNonQuery();
        }

/// <summary>
/// Зберігає локальний rework-запис для подальшої синхронізації.
/// </summary>
        public void AddPendingReworkRegistration(
            string userId,
            string orderId,
            string serialNumber,
            string productName,
            string firmwareName,
            string firmwarePath,
            string mcuId,
            string mcuName,
            string result)
        {
            AddPendingReworkRegistration(userId, orderId, serialNumber, productName,
                firmwareName, firmwarePath, CalculateFirmwareChecksum(firmwarePath),
                mcuId, mcuName, result);
        }

        public void AddPendingReworkRegistration(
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
            using var connection = OpenConnection();
            AddPendingReworkRegistration(connection, null, userId, orderId, serialNumber, productName,
                firmwareName, firmwarePath, firmwareChecksumSha256, mcuId, mcuName, result);
        }

        private static void AddPendingReworkRegistration(
            SqliteConnection connection, SqliteTransaction? transaction,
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
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            string firmwareFileName = GetFileNameFromPath(firmwarePath);

            command.CommandText =
                """
                INSERT INTO pending_rework_registrations
                    (user_id, order_id, serial_number, product_name, firmware_name, firmware_path, firmware_checksum_sha256, mcu_id, mcu_name, result, created_at_ticks)
                VALUES
                    ($userId, $orderId, $serialNumber, $productName, $firmwareName, $firmwarePath, $firmwareChecksumSha256, $mcuId, $mcuName, $result, $createdAtTicks)
                ON CONFLICT DO UPDATE SET
                    user_id = excluded.user_id,
                    order_id = excluded.order_id,
                    serial_number = excluded.serial_number,
                    product_name = excluded.product_name,
                    firmware_name = excluded.firmware_name,
                    firmware_path = excluded.firmware_path,
                    firmware_checksum_sha256 = excluded.firmware_checksum_sha256,
                    mcu_id = excluded.mcu_id,
                    mcu_name = excluded.mcu_name,
                    result = excluded.result,
                    created_at_ticks = excluded.created_at_ticks,
                    is_synced = 0,
                    sync_error = '',
                    revision = revision + 1;
                """;

            command.Parameters.AddWithValue("$userId", userId);
            command.Parameters.AddWithValue("$orderId", orderId);
            command.Parameters.AddWithValue("$serialNumber", serialNumber);
            command.Parameters.AddWithValue("$productName", productName);
            command.Parameters.AddWithValue("$firmwareName", firmwareName);
            command.Parameters.AddWithValue("$firmwarePath", firmwareFileName);
            command.Parameters.AddWithValue("$firmwareChecksumSha256", firmwareChecksumSha256);
            string normalizedMcuName = NormalizeMcuName(mcuName);
            string normalizedMcuId = NormalizeMcuName(mcuId);
            command.Parameters.AddWithValue("$mcuId", normalizedMcuId);
            command.Parameters.AddWithValue("$mcuName", normalizedMcuName);
            command.Parameters.AddWithValue("$result", result);
            command.Parameters.AddWithValue("$createdAtTicks", DateTime.Now.Ticks);

            command.ExecuteNonQuery();
        }

/// <summary>
/// Завантажує всі локальні звіти коробок.
/// </summary>
        public IReadOnlyList<BoxReport> LoadPendingBoxReports()
        {
            return LoadPendingBoxReportsFrom(null);
        }

/// <summary>
/// Завантажує локальні коробки, створені від заданої дати.
/// </summary>
        public IReadOnlyList<BoxReport> LoadPendingBoxReportsFrom(DateTime from)
        {
            return LoadPendingBoxReportsFrom(from.Date.Ticks);
        }

/// <summary>
/// Виконує SQL-запит локальних коробок із необовязковою нижньою межею часу.
/// </summary>
        private IReadOnlyList<BoxReport> LoadPendingBoxReportsFrom(long? fromTicks)
        {
            var reports = new List<BoxReport>();

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT id, box_number, quantity, firmware_name, serial_numbers, first_serial, last_serial,
                       created_at_ticks, is_synced
                FROM pending_box_reports
                WHERE $fromTicks IS NULL OR created_at_ticks >= $fromTicks
                ORDER BY id DESC;
                """;

            command.Parameters.AddWithValue("$fromTicks", fromTicks.HasValue ? fromTicks.Value : DBNull.Value);

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
            {
                reports.Add(new BoxReport
                {
                    LocalId = reader.GetInt32(0),
                    BoxNumber = reader.GetInt32(1),
                    Quantity = reader.GetInt32(2),
                    FirmwareName = reader.GetString(3),
                    SerialNumbersText = reader.GetString(4),
                    FirstSerial = reader.GetString(5),
                    LastSerial = reader.GetString(6),
                    CreatedAt = new DateTime(reader.GetInt64(7)),
                    IsSynced = reader.GetInt32(8) != 0
                });
            }

            return reports;
        }

        /// <summary>
        /// Оновлює склад завершеної коробки, яка ще не була синхронізована.
        /// </summary>
        public bool UpdatePendingBoxReport(int localId, BoxReport report)
        {
            if (localId <= 0)
                return false;

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE pending_box_reports
                SET quantity = $quantity,
                    serial_numbers = $serialNumbers,
                    first_serial = $firstSerial,
                    last_serial = $lastSerial,
                    is_synced = 0,
                    revision = revision + 1
                WHERE id = $id AND is_synced = 0;
                """;
            command.Parameters.AddWithValue("$quantity", report.Quantity);
            command.Parameters.AddWithValue("$serialNumbers", report.SerialNumbersText);
            command.Parameters.AddWithValue("$firstSerial", report.FirstSerial);
            command.Parameters.AddWithValue("$lastSerial", report.LastSerial);
            command.Parameters.AddWithValue("$id", localId);
            return command.ExecuteNonQuery() == 1;
        }

/// <summary>
/// Повертає агреговані локальні rework-записи за замовленням і прошивкою.
/// </summary>
        public IReadOnlyList<ReworkSummary> LoadPendingReworkSummaries()
        {
            return LoadPendingReworkSummariesFrom(null);
        }

/// <summary>
/// Формує локальний звіт виробничих прошивок за період.
/// </summary>
        public IReadOnlyList<FirmwareReportRow> LoadProductionFirmwareReport(DateTime from, DateTime to)
        {
            var rows = new List<FirmwareReportRow>();
            (long fromTicks, long toTicks) = GetInclusiveDateRangeTicks(from, to);

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    firmware_name,
                    COUNT(*),
                    MIN(created_at_ticks),
                    MAX(created_at_ticks)
                FROM pending_device_registrations
                WHERE registration_type = 'PRODUCTION'
                  AND operation <> 'REPLACE'
                  AND created_at_ticks >= $fromTicks
                  AND created_at_ticks < $toTicks
                GROUP BY firmware_name
                ORDER BY MAX(created_at_ticks) DESC;
                """;

            command.Parameters.AddWithValue("$fromTicks", fromTicks);
            command.Parameters.AddWithValue("$toTicks", toTicks);

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
            {
                rows.Add(new FirmwareReportRow
                {
                    FirmwareName = reader.GetString(0),
                    Quantity = reader.GetInt32(1),
                    FirstCreatedAt = new DateTime(reader.GetInt64(2)),
                    LastCreatedAt = new DateTime(reader.GetInt64(3))
                });
            }

            return rows;
        }

/// <summary>
/// Формує локальний звіт rework-прошивок за період.
/// </summary>
        public IReadOnlyList<FirmwareReportRow> LoadReworkFirmwareReport(DateTime from, DateTime to)
        {
            var rows = new List<FirmwareReportRow>();
            (long fromTicks, long toTicks) = GetInclusiveDateRangeTicks(from, to);

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    order_id,
                    product_name,
                    MIN(firmware_name),
                    COUNT(*),
                    MIN(created_at_ticks),
                    MAX(created_at_ticks)
                FROM pending_rework_registrations
                WHERE created_at_ticks >= $fromTicks
                  AND created_at_ticks < $toTicks
                GROUP BY order_id, product_name
                ORDER BY MAX(created_at_ticks) DESC;
                """;

            command.Parameters.AddWithValue("$fromTicks", fromTicks);
            command.Parameters.AddWithValue("$toTicks", toTicks);

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
            {
                rows.Add(new FirmwareReportRow
                {
                    OrderId = reader.GetString(0),
                    ProductName = reader.GetString(1),
                    FirmwareName = reader.GetString(2),
                    Quantity = reader.GetInt32(3),
                    FirstCreatedAt = new DateTime(reader.GetInt64(4)),
                    LastCreatedAt = new DateTime(reader.GetInt64(5))
                });
            }

            return rows;
        }

/// <summary>
/// Повертає агреговані rework-записи від заданої дати.
/// </summary>
        public IReadOnlyList<ReworkSummary> LoadPendingReworkSummariesFrom(DateTime from)
        {
            return LoadPendingReworkSummariesFrom(from.Date.Ticks);
        }

/// <summary>
/// Виконує SQL-агрегацію rework-записів із необовязковою датою старту.
/// </summary>
        private IReadOnlyList<ReworkSummary> LoadPendingReworkSummariesFrom(long? fromTicks)
        {
            var summaries = new List<ReworkSummary>();

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    order_id,
                    product_name,
                    MIN(firmware_name),
                    COUNT(*),
                    MIN(created_at_ticks),
                    MAX(created_at_ticks)
                FROM pending_rework_registrations
                WHERE $fromTicks IS NULL OR created_at_ticks >= $fromTicks
                GROUP BY order_id, product_name
                ORDER BY MAX(created_at_ticks) DESC;
                """;

            command.Parameters.AddWithValue("$fromTicks", fromTicks.HasValue ? fromTicks.Value : DBNull.Value);

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
            {
                summaries.Add(new ReworkSummary
                {
                    OrderId = reader.GetString(0),
                    ProductName = reader.GetString(1),
                    FirmwareName = reader.GetString(2),
                    Quantity = reader.GetInt32(3),
                    FirstCreatedAt = new DateTime(reader.GetInt64(4)),
                    LastCreatedAt = new DateTime(reader.GetInt64(5))
                });
            }

            return summaries;
        }

/// <summary>
/// Повертає локально відомі дані rework-замовлення.
/// </summary>
        public ReworkOrderInfo? LoadPendingReworkOrder(string orderId)
        {
            if (string.IsNullOrWhiteSpace(orderId))
                return null;

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT order_id, firmware_name, firmware_path
                FROM pending_rework_registrations
                WHERE lower(order_id) = lower($orderId)
                ORDER BY created_at_ticks DESC
                LIMIT 1;
                """;

            command.Parameters.AddWithValue("$orderId", orderId.Trim());

            using SqliteDataReader reader = command.ExecuteReader();

            if (!reader.Read())
                return null;

            return new ReworkOrderInfo
            {
                OrderId = reader.GetString(0),
                FirmwareName = reader.GetString(1),
                FirmwarePath = reader.GetString(2)
            };
        }

/// <summary>
/// Видаляє локальні rework-записи для вибраного замовлення і продукту.
/// </summary>
        public void DeletePendingReworks(string orderId, string productName)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                DELETE FROM pending_rework_registrations
                WHERE order_id = $orderId
                  AND product_name = $productName;
                """;

            command.Parameters.AddWithValue("$orderId", orderId);
            command.Parameters.AddWithValue("$productName", productName);

            command.ExecuteNonQuery();
        }

/// <summary>
/// Завантажує локальну чергу реєстрацій плат для показу оператору.
/// </summary>
        public IReadOnlyList<PendingRegistration> LoadPendingRegistrations()
        {
            var registrations = new List<PendingRegistration>();

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT
                    d.order_id,
                    d.serial_number,
                    d.firmware_name,
                    d.created_at_ticks,
                    d.mcu_name
                FROM pending_device_registrations d
                WHERE NOT EXISTS (
                    SELECT 1
                    FROM pending_rework_registrations r
                    WHERE r.serial_number = d.serial_number
                )

                UNION ALL

                SELECT
                    r.order_id,
                    r.serial_number,
                    r.firmware_name,
                    r.created_at_ticks,
                    r.mcu_name
                FROM pending_rework_registrations r

                ORDER BY 4 DESC;
                """;

            using SqliteDataReader reader = command.ExecuteReader();

            while (reader.Read())
            {
                registrations.Add(new PendingRegistration
                {
                    OrderId = reader.GetString(0),
                    SerialNumber = reader.GetString(1),
                    FirmwareName = reader.GetString(2),
                    CreatedAt = new DateTime(reader.GetInt64(3)),
                    McuName = reader.GetString(4)
                });
            }

            return registrations;
        }

/// <summary>
/// Рахує локальні реєстрації плат від дати за типом операції.
/// </summary>
        public int CountPendingDeviceRegistrationsFrom(DateTime from, string registrationType)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT COUNT(*)
                FROM pending_device_registrations
                WHERE created_at_ticks >= $fromTicks
                  AND operation <> 'REPLACE'
                  AND registration_type = $registrationType;
                """;

            command.Parameters.AddWithValue("$fromTicks", from.Date.Ticks);
            command.Parameters.AddWithValue("$registrationType", registrationType);

            return Convert.ToInt32(command.ExecuteScalar());
        }

/// <summary>
/// Рахує локальні rework-записи від заданої дати.
/// </summary>
        public int CountPendingReworksFrom(DateTime from)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText =
                """
                SELECT COUNT(*)
                FROM pending_rework_registrations
                WHERE created_at_ticks >= $fromTicks;
                """;

            command.Parameters.AddWithValue("$fromTicks", from.Date.Ticks);

            return Convert.ToInt32(command.ExecuteScalar());
        }

/// <summary>
/// Синхронізує всі локальні черги з API.
/// </summary>
        public void SyncPending(ApiService apiService)
        {
            lock (_syncLock)
                SyncPendingCore(apiService);
        }

        private void SyncPendingCore(ApiService apiService)
        {
            var errors = new List<string>();

            SyncPendingDevices(apiService, errors);
            SyncPendingBoxes(apiService, errors);
            SyncPendingReworks(apiService, errors);

            if (errors.Count > 0)
                throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        }

/// <summary>
/// Відправляє локальні реєстрації плат і видаляє успішно синхронізовані.
/// </summary>
        private void SyncPendingDevices(ApiService apiService, List<string> errors)
        {
            var pending = new List<(int Id, string UserId, string SerialNumber, string McuId,
                string McuName, string FirmwareName, string FirmwarePath,
                string FirmwareChecksumSha256, string RegistrationType, long Revision,
                string Operation, int BoxNumber, string BoxSerial, string OldSerial)>();

            using var connection = OpenConnection();
            using var selectCommand = connection.CreateCommand();

            selectCommand.CommandText =
                """
                SELECT id, user_id,
                       CASE WHEN q THEN queued_serial_number ELSE serial_number END,
                       CASE WHEN q THEN queued_mcu_id ELSE mcu_id END,
                       CASE WHEN q THEN queued_mcu_name ELSE mcu_name END,
                       CASE WHEN q THEN queued_firmware_name ELSE firmware_name END,
                       CASE WHEN q THEN queued_firmware_path ELSE firmware_path END,
                       CASE WHEN q THEN queued_firmware_checksum_sha256 ELSE firmware_checksum_sha256 END,
                       registration_type, revision,
                       operation, box_number, box_serial, old_serial_number
                FROM (SELECT *, queued_serial_number <> '' AS q FROM pending_device_registrations)
                WHERE is_synced = 0
                ORDER BY id;
                """;

            {
                using SqliteDataReader reader = selectCommand.ExecuteReader();

                while (reader.Read())
                {
                    pending.Add((
                        reader.GetInt32(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetString(6),
                        reader.GetString(7),
                        reader.GetString(8),
                        reader.GetInt64(9),
                        reader.GetString(10),
                        reader.GetInt32(11),
                        reader.GetString(12),
                        reader.GetString(13)));
                }
            }

            foreach (var item in pending)
            {
                try
                {
                    if (item.Operation == "REPLACE")
                        apiService.ReplaceDeviceRegistration(
                            item.OldSerial,
                            item.UserId,
                            item.SerialNumber,
                            item.McuId,
                            item.McuName,
                            item.FirmwareName,
                            item.FirmwarePath,
                            item.FirmwareChecksumSha256,
                            item.RegistrationType);
                    else if (item.Operation == "BOX_ADD")
                        apiService.AddBoardToBox(
                            item.UserId,
                            item.BoxNumber,
                            item.BoxSerial,
                            item.SerialNumber,
                            item.McuId,
                            item.McuName,
                            item.FirmwareName,
                            item.FirmwarePath,
                            item.FirmwareChecksumSha256);
                    else
                        apiService.AddDeviceRegistration(
                            item.UserId,
                            item.SerialNumber,
                            item.McuId,
                            item.McuName,
                            item.FirmwareName,
                            item.FirmwarePath,
                            item.FirmwareChecksumSha256,
                            item.RegistrationType);

                    MarkSynced("pending_device_registrations", item.Id, item.Revision);
                }
                catch (Exception ex)
                {
                    if (ServerRejection.IsHopeless(ex, item.SerialNumber))
                        MarkRejected("pending_device_registrations", item.Id, item.Revision, ex.Message);
                    errors.Add($"Плата #{item.Id} ({item.SerialNumber}): {ex.Message}{ServerRejection.QueueOutcome(ex, item.SerialNumber)}");
                }
            }
        }

/// <summary>
/// Відправляє локальні коробки і видаляє успішно синхронізовані.
/// </summary>
        private void SyncPendingBoxes(ApiService apiService, List<string> errors)
        {
            var pending = new List<(int Id, string UserId, int BoxNumber, int Quantity,
                string FirmwareName, string SerialNumbers, string FirstSerial, string LastSerial, long Revision)>();

            using var connection = OpenConnection();
            using var selectCommand = connection.CreateCommand();

            selectCommand.CommandText =
                """
                SELECT id, user_id, box_number, quantity, firmware_name, serial_numbers, first_serial, last_serial, revision
                FROM pending_box_reports
                WHERE is_synced = 0
                ORDER BY id;
                """;

            {
                using SqliteDataReader reader = selectCommand.ExecuteReader();

                while (reader.Read())
                {
                    pending.Add((
                        reader.GetInt32(0),
                        reader.GetString(1),
                        reader.GetInt32(2),
                        reader.GetInt32(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetString(6),
                        reader.GetString(7),
                        reader.GetInt64(8)));
                }
            }

            foreach (var item in pending)
            {
                try
                {
                    apiService.AddBoxReport(
                        item.UserId,
                        new BoxReport
                        {
                            BoxNumber = item.BoxNumber,
                            Quantity = item.Quantity,
                            FirmwareName = item.FirmwareName,
                            SerialNumbersText = item.SerialNumbers,
                            FirstSerial = item.FirstSerial,
                            LastSerial = item.LastSerial
                        });

                    MarkSynced("pending_box_reports", item.Id, item.Revision);
                }
                catch (Exception ex)
                {
                    errors.Add($"Коробка #{item.Id} ({item.BoxNumber}): {ex.Message}");
                }
            }
        }

/// <summary>
/// Відправляє локальні rework-записи і видаляє успішно синхронізовані.
/// </summary>
        private void SyncPendingReworks(ApiService apiService, List<string> errors)
        {
            var pending = new List<(int Id, string UserId, string OrderId, string SerialNumber,
                string ProductName, string FirmwareName, string FirmwarePath, string FirmwareChecksumSha256,
                string McuId, string McuName, string Result, long Revision)>();

            using var connection = OpenConnection();
            using var selectCommand = connection.CreateCommand();

            selectCommand.CommandText =
                """
                SELECT id, user_id, order_id, serial_number, product_name, firmware_name, firmware_path,
                       firmware_checksum_sha256, mcu_id, mcu_name, result, revision
                FROM pending_rework_registrations
                WHERE is_synced = 0
                ORDER BY id;
                """;

            {
                using SqliteDataReader reader = selectCommand.ExecuteReader();

                while (reader.Read())
                {
                    pending.Add((
                        reader.GetInt32(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.GetString(4),
                        reader.GetString(5),
                        reader.GetString(6),
                        reader.GetString(7),
                        reader.GetString(8),
                        reader.GetString(9),
                        reader.GetString(10),
                        reader.GetInt64(11)));
                }
            }

            foreach (var item in pending)
            {
                try
                {
                    apiService.AddReworkRegistration(
                        item.UserId,
                        item.OrderId,
                        item.SerialNumber,
                        item.ProductName,
                        item.FirmwareName,
                        item.FirmwarePath,
                        item.FirmwareChecksumSha256,
                        item.McuId,
                        item.McuName,
                        item.Result);

                    MarkSynced("pending_rework_registrations", item.Id, item.Revision);
                }
                catch (Exception ex)
                {
                    if (ServerRejection.IsHopeless(ex, item.SerialNumber))
                        MarkRejected("pending_rework_registrations", item.Id, item.Revision, ex.Message);
                    errors.Add($"Rework #{item.Id} ({item.SerialNumber}): {ex.Message}{ServerRejection.QueueOutcome(ex, item.SerialNumber)}");
                }
            }
        }

/// <summary>
/// Прибирає з черги запис без серійного номера, який сервер відхилив (HTTP 400): запис лишається
/// в локальній базі з причиною відмови, але більше не відправляється.
/// </summary>
        private void MarkRejected(string tableName, int id, long revision, string error)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
                $"UPDATE {tableName} SET is_synced = 2, sync_error = $error WHERE id = $id AND revision = $revision;";
            command.Parameters.AddWithValue("$error", error);
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$revision", revision);
            command.ExecuteNonQuery();
        }

/// <summary>
/// Видаляє запис із локальної таблиці за id.
/// </summary>
        private void MarkSynced(string tableName, int id, long revision)
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();

            command.CommandText = $"UPDATE {tableName} SET is_synced = 1 WHERE id = $id AND revision = $revision;";
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$revision", revision);
            command.ExecuteNonQuery();
        }

/// <summary>
/// Додає колонку в існуючу таблицю, якщо її ще немає.
/// </summary>
        private static void EnsureColumn(
            SqliteConnection connection,
            string tableName,
            string columnName,
            string columnDefinition)
        {
            using var checkCommand = connection.CreateCommand();
            checkCommand.CommandText = $"PRAGMA table_info({tableName});";

            using SqliteDataReader reader = checkCommand.ExecuteReader();

            while (reader.Read())
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                    return;
            }

            reader.Close();

            using var alterCommand = connection.CreateCommand();
            alterCommand.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
            alterCommand.ExecuteNonQuery();
        }

/// <summary>
/// Мігрує cached_users до текстового user_id без втрати кешу.
/// </summary>
        private static void EnsureCachedUsersTextId(SqliteConnection connection)
        {
            using var checkCommand = connection.CreateCommand();
            checkCommand.CommandText = "PRAGMA table_info(cached_users);";

            using SqliteDataReader reader = checkCommand.ExecuteReader();

            while (reader.Read())
            {
                if (!string.Equals(reader.GetString(1), "user_id", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isTextId = string.Equals(reader.GetString(2), "TEXT", StringComparison.OrdinalIgnoreCase);

                if (isTextId)
                    return;

                break;
            }

            reader.Close();

            using var migrateCommand = connection.CreateCommand();
            migrateCommand.CommandText =
                """
                ALTER TABLE cached_users RENAME TO cached_users_old;

                CREATE TABLE cached_users (
                    user_id TEXT PRIMARY KEY,
                    username TEXT NOT NULL UNIQUE,
                    full_name TEXT NOT NULL DEFAULT '',
                    password_hash TEXT NOT NULL
                );

                INSERT OR IGNORE INTO cached_users (user_id, username, full_name, password_hash)
                SELECT CAST(user_id AS TEXT), username, full_name, password_hash
                FROM cached_users_old;

                DROP TABLE cached_users_old;
                """;
            migrateCommand.ExecuteNonQuery();
        }

/// <summary>
/// Прибирає дублікати rework-серійників і створює унікальний індекс.
/// </summary>
        private static void EnsureUniquePendingReworkSerials(SqliteConnection connection)
        {
            bool regularIndexesReady =
                IndexExists(connection, "ux_pending_rework_serial_regular")
                && IndexExists(connection, "ux_pending_device_rework_serial_regular");

            // The old MCU-based indexes are replaced by ux_*_missing_serial_mcu
            // (EnsureUniqueMissingSerialMcus). Do not rerun the expensive
            // duplicate-cleanup queries below on every application start.
            using (var obsoleteIndexCommand = connection.CreateCommand())
            {
                obsoleteIndexCommand.CommandText =
                    """
                    DROP INDEX IF EXISTS ux_pending_rework_mcu_without_serial;
                    DROP INDEX IF EXISTS ux_pending_device_rework_mcu_without_serial;
                    """;
                obsoleteIndexCommand.ExecuteNonQuery();
            }

            if (regularIndexesReady)
                return;

            using var command = connection.CreateCommand();
            command.CommandText =
                """
                UPDATE pending_rework_registrations
                SET mcu_id = mcu_name
                WHERE mcu_id = ''
                  AND mcu_name <> '';

                UPDATE pending_device_registrations
                SET mcu_id = mcu_name
                WHERE mcu_id = ''
                  AND mcu_name <> '';

                UPDATE pending_device_registrations
                SET mcu_name = 'STM32G0',
                    mcu_id = ''
                WHERE mcu_name = 'G0'
                   OR mcu_id IN ('G0', 'STM32G0');

                UPDATE pending_device_registrations
                SET mcu_name = 'STM32C0',
                    mcu_id = ''
                WHERE mcu_name = 'C0'
                   OR mcu_id IN ('C0', 'STM32C0');

                UPDATE pending_rework_registrations
                SET mcu_name = 'STM32G0',
                    mcu_id = ''
                WHERE mcu_name = 'G0'
                   OR mcu_id IN ('G0', 'STM32G0');

                UPDATE pending_rework_registrations
                SET mcu_name = 'STM32C0',
                    mcu_id = ''
                WHERE mcu_name = 'C0'
                   OR mcu_id IN ('C0', 'STM32C0');

                DELETE FROM pending_rework_registrations
                WHERE upper(serial_number) <> 'D111111'
                  AND id NOT IN (
                    SELECT existing.id
                    FROM pending_rework_registrations existing
                    WHERE NOT EXISTS (
                        SELECT 1
                        FROM pending_rework_registrations newer
                        WHERE lower(newer.serial_number) = lower(existing.serial_number)
                          AND (
                              newer.created_at_ticks > existing.created_at_ticks
                              OR (
                                  newer.created_at_ticks = existing.created_at_ticks
                                  AND newer.id > existing.id
                              )
                          )
                    )
                );

                DELETE FROM pending_device_registrations
                WHERE registration_type = 'REWORK'
                  AND upper(serial_number) <> 'D111111'
                  AND id NOT IN (
                      SELECT existing.id
                      FROM pending_device_registrations existing
                      WHERE existing.registration_type = 'REWORK'
                        AND NOT EXISTS (
                            SELECT 1
                            FROM pending_device_registrations newer
                            WHERE newer.registration_type = 'REWORK'
                              AND lower(newer.serial_number) = lower(existing.serial_number)
                              AND (
                                  newer.created_at_ticks > existing.created_at_ticks
                                  OR (
                                      newer.created_at_ticks = existing.created_at_ticks
                                      AND newer.id > existing.id
                                  )
                              )
                        )
                  );

                DROP INDEX IF EXISTS ux_pending_rework_registrations_serial_number;
                DROP INDEX IF EXISTS ux_pending_device_rework_serial_number;
                DROP INDEX IF EXISTS ux_pending_rework_mcu_without_serial;
                DROP INDEX IF EXISTS ux_pending_device_rework_mcu_without_serial;

                CREATE UNIQUE INDEX IF NOT EXISTS ux_pending_rework_serial_regular
                ON pending_rework_registrations (serial_number COLLATE NOCASE)
                WHERE upper(serial_number) <> 'D111111';

                CREATE UNIQUE INDEX IF NOT EXISTS ux_pending_device_rework_serial_regular
                ON pending_device_registrations (serial_number COLLATE NOCASE)
                WHERE registration_type = 'REWORK'
                  AND upper(serial_number) <> 'D111111';

                """;

            command.ExecuteNonQuery();
        }

/// <summary>
/// Плата з серійником-заглушкою D111111 унікальна за MCU: повторна перепрошивка тієї ж плати
/// оновлює її рядок, а не додає новий. Старі дублікати прибираються (лишається найновіший).
/// Заглушка без MCU лишається окремим рядком на кожну плату.
/// </summary>
        private static void EnsureUniqueMissingSerialMcus(SqliteConnection connection)
        {
            if (IndexExists(connection, "ux_pending_rework_missing_serial_mcu")
                && IndexExists(connection, "ux_pending_device_rework_missing_serial_mcu"))
                return;

            using var transaction = connection.BeginTransaction();
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText =
                """
                DELETE FROM pending_rework_registrations
                WHERE upper(serial_number) = 'D111111'
                  AND mcu_id <> ''
                  AND EXISTS (
                      SELECT 1
                      FROM pending_rework_registrations newer
                      WHERE upper(newer.serial_number) = 'D111111'
                        AND lower(newer.mcu_id) = lower(pending_rework_registrations.mcu_id)
                        AND (
                            newer.created_at_ticks > pending_rework_registrations.created_at_ticks
                            OR (
                                newer.created_at_ticks = pending_rework_registrations.created_at_ticks
                                AND newer.id > pending_rework_registrations.id
                            )
                        )
                  );

                DELETE FROM pending_device_registrations
                WHERE registration_type = 'REWORK'
                  AND upper(serial_number) = 'D111111'
                  AND mcu_id <> ''
                  AND EXISTS (
                      SELECT 1
                      FROM pending_device_registrations newer
                      WHERE newer.registration_type = 'REWORK'
                        AND upper(newer.serial_number) = 'D111111'
                        AND lower(newer.mcu_id) = lower(pending_device_registrations.mcu_id)
                        AND (
                            newer.created_at_ticks > pending_device_registrations.created_at_ticks
                            OR (
                                newer.created_at_ticks = pending_device_registrations.created_at_ticks
                                AND newer.id > pending_device_registrations.id
                            )
                        )
                  );

                CREATE UNIQUE INDEX IF NOT EXISTS ux_pending_rework_missing_serial_mcu
                ON pending_rework_registrations (mcu_id COLLATE NOCASE)
                WHERE upper(serial_number) = 'D111111'
                  AND mcu_id <> '';

                CREATE UNIQUE INDEX IF NOT EXISTS ux_pending_device_rework_missing_serial_mcu
                ON pending_device_registrations (mcu_id COLLATE NOCASE)
                WHERE registration_type = 'REWORK'
                  AND upper(serial_number) = 'D111111'
                  AND mcu_id <> '';
                """;
            command.ExecuteNonQuery();
            transaction.Commit();
        }

        private static bool IndexExists(SqliteConnection connection, string indexName)
        {
            using var command = connection.CreateCommand();
            command.CommandText =
                "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = $name LIMIT 1;";
            command.Parameters.AddWithValue("$name", indexName);

            return command.ExecuteScalar() != null;
        }

/// <summary>
/// Повертає назву файлу з повного шляху без залежності від типу slash.
/// </summary>
        private static string GetFileNameFromPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string trimmedPath = path.Trim();
            int slashIndex = trimmedPath.LastIndexOf('/');
            int backslashIndex = trimmedPath.LastIndexOf('\\');
            int separatorIndex = Math.Max(slashIndex, backslashIndex);

            return separatorIndex >= 0 && separatorIndex < trimmedPath.Length - 1
                ? trimmedPath[(separatorIndex + 1)..]
                : trimmedPath;
        }

        private static string CalculateFirmwareChecksum(string firmwarePath)
        {
            if (string.IsNullOrWhiteSpace(firmwarePath) || !File.Exists(firmwarePath))
                return string.Empty;

            using FileStream stream = File.OpenRead(firmwarePath);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

/// <summary>
/// Будує inclusive ticks-діапазон для дат звіту.
/// </summary>
        private static (long FromTicks, long ToTicks) GetInclusiveDateRangeTicks(DateTime from, DateTime to)
        {
            DateTime fromDate = from.Date;
            DateTime toExclusive = to.Date.AddDays(1);

            if (toExclusive <= fromDate)
                toExclusive = fromDate.AddDays(1);

            return (fromDate.Ticks, toExclusive.Ticks);
        }

/// <summary>
/// Нормалізує назву MCU до коротких значень G0/C0, коли можливо.
/// </summary>
        private static string NormalizeMcuName(string mcuName)
        {
            return mcuName switch
            {
                "G0" => "STM32G0",
                "C0" => "STM32C0",
                _ => mcuName
            };
        }

/// <summary>
/// Відкриває SQLite-зєднання для локальних операцій.
/// </summary>
        private SqliteConnection OpenConnection()
        {
            var connection = new SqliteConnection(_connectionString);
            connection.Open();

            return connection;
        }
    }
}
