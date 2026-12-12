using FCatFlasher.Models;
using FCatFlasher.Services;
using FCatFlasher.ViewModels;
using Microsoft.Data.Sqlite;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using System.Windows.Threading;

internal static class Program
{
    private static readonly string TestRoot = Path.Combine(Path.GetTempPath(), "FCatFlasher-tests-" + Guid.NewGuid());
    private static int _passed;

    [STAThread]
    private static int Main()
    {
        Directory.CreateDirectory(TestRoot);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        int exitCode = 0;
        app.Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await Test("diagnostics framing and duplicate END", TestDiagnostics);
                await Test("FCAT2 diagnostics profile", TestFcat2Diagnostics);
                await Test("fixture PWM from settings is checked within +-50", TestFixturePwm);
                await Test("firmware filename compatibility in both directions", TestCompatibility);
                await Test("missing rework serial is unique by MCU", TestMissingReworkSerialCounter);
                await Test("missing rework serial keeps one database row per MCU", TestMissingReworkSerialDatabaseRows);
                await Test("old D111111 duplicates of one MCU are cleaned up", TestMissingReworkSerialDuplicatesCleanup);
                await Test("rework serial format follows the board type", TestReworkSerialFormat);
                await Test("revision migration preserves pending data", TestMigration);
                await Test("device update during HTTP remains pending", () => TestRevision(false));
                await Test("rework update during HTTP remains pending", () => TestRevision(true));
                await Test("concurrent sync sends a pending row once", TestConcurrentSync);
                await Test("rework save is atomic", TestAtomicSave);
                await Test("production box survives restart and completes atomically", TestProductionBoxRecovery);
                await Test("completed box boards can be replaced and appended", TestCompletedBoxEditing);
                await Test("board replacement updates boxes and is sent as PUT", TestBoardReplacementDatabase);
                await Test("board replacement flashes one board and stops", TestBoardReplacementCycle);
                await Test("replacement rewrites the local flash record of a board flashed on this PC", TestReplacementRewritesFlashRecord);
                await Test("cancelled native operation is not started", TestCancelledFirmware);
                await Test("initial API loading leaves the dispatcher responsive", TestAsyncInitialization);
                await Test("idle window closes after asynchronous shutdown", TestWindowClose);
                await Test("Stop waits for detection and prevents flashing", TestStopDuringDetection);
                await Test("multiple test-firmware boards stop and restart cleanly", TestRepeatedBoards);
                await Test("duplicate UART report completes test only once", TestUartCompletion);
                await Test("Stop cancels serial-number wait", TestStopWaitingSerial);
                await Test("Stop cancels diagnostics wait", TestStopDuringDiagnostics);
                await Test("Stop waits for a production flash", TestStopDuringFlash);
                await Test("production success records once and starts next board", () => TestSuccessfulFlash(false));
                await Test("rework success records both rows and starts next board", () => TestSuccessfulFlash(true));
                await Test("firmware mismatch shows a dialog and resumes after OK", TestWrongFirmware);
                await Test("registration failure stops without counting a board", TestRegistrationFailure);
                await Test("firmware is checked against the server library before flashing", TestFirmwareLibraryGuard);
                await Test("server 422 and 400 keep a registration queued, 400 without a serial takes it out", TestServerRejections);
                await Test("production task taken on the site gives product, firmware and quantity", TestActiveProductionTask);
                await Test("only a valid serial locks the serial field during the test", TestSerialFieldLock);
                await Test("firmware selected during a cycle is checked and flashed", () => TestFirmwareChangedDuringCycle(true));
                await Test("unknown firmware selected during a cycle is not flashed", () => TestFirmwareChangedDuringCycle(false));
                await Test("single flash does not need the firmware library", () => TestTrialFlashWithoutLibrary(false));
                await Test("test reflash does not need the firmware library", () => TestTrialFlashWithoutLibrary(true));
                await Test("start commands are blocked while firmware is being verified", TestStartDuringVerification);
                await Test("background sync shows a server rejection until it succeeds", TestSyncRejectionWarning);
                Console.WriteLine($"PASS: {_passed} regression checks");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                exitCode = 1;
            }
            finally
            {
                SqliteConnection.ClearAllPools();
                // This directory is created exclusively by this test process.
                Directory.Delete(TestRoot, recursive: true);
                app.Shutdown();
            }
        });
        app.Run();
        return exitCode;
    }

    private static async Task Test(string name, Func<Task> test)
    {
        await test().WaitAsync(TimeSpan.FromSeconds(20));
        _passed++;
        Console.WriteLine("PASS " + name);
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static readonly string[] Report =
    [
        "DIAGNOSTICS REPORT BEGIN", "SIG: 1", "SER: ABC123",
        "OUT_IO: OK", "OUT_HS: OK", "OUT_LS: OK", "ADC: OK",
        "ACC: OK", "BUZ: OK", "BAT: 3254", "LED_ACT: 1692",
        "LED_STA: 1996", "LED_ERR: 2020", "DIAGNOSTICS REPORT END"
    ];

    private static Task TestDiagnostics()
    {
        var parser = new DiagnosticsParser();
        Check(parser.ProcessLine("DIAGNOSTICS REPORT END") == null, "END without BEGIN was accepted");
        foreach (string line in Report[..^1]) Check(parser.ProcessLine(line) == null, "Premature result");
        Check(parser.ProcessLine(Report[^1]) == true, "Valid report rejected");
        Check(parser.ProcessLine(Report[^1]) == null, "Old report reused");
        parser.ProcessLine(Report[0]);
        Check(parser.ProcessLine(Report[^1]) == false, "Incomplete report accepted");
        return Task.CompletedTask;
    }

    private static Task TestFcat2Diagnostics()
    {
        var parser = new DiagnosticsParser();
        string[] report =
        [
            "DIAGNOSTICS REPORT BEGIN", "CRC: OK", "SER: fcat2-001",
            "I2C_IO: OK", "ACC_IC: OK", "SW: OK", "BUZ: OK",
            "OUT_HS: OK", "OUT_LS: OK", "OUT_TV: OK", "EXT: OK",
            "BAT: 3250", "LED_R: 2000", "LED_G: 1764",
            "LED_Y: 1745", "PWM: 1565", "DIAGNOSTICS REPORT END"
        ];

        foreach (string line in report[..^1])
            Check(parser.ProcessLine(line) == null, "FCAT2 report completed too early");

        Check(parser.ProcessLine(report[^1]) == true, "Valid FCAT2 report rejected");
        Check(parser.LastMcuSerial == "FCAT2001", "FCAT2 MCU serial was not normalized");
        Check(parser.LastSig == 1, "FCAT2 OK CRC was not accepted");

        parser.Reset();
        parser.BoardType = "FCAT2";
        parser.ProcessLine("DIAGNOSTICS REPORT BEGIN");
        Check(parser.ProcessLine("SER: fcat2-001") == null, "Invalid FCAT2 report completed early");
        Check(parser.ProcessLine("DIAGNOSTICS REPORT END") == false, "Incomplete FCAT2 report accepted");
        Check(parser.LastInvalidField == "CRC", "FCAT2 invalid field was not reported");
        return Task.CompletedTask;
    }

    private static Task TestFixturePwm()
    {
        bool? Run(int fixturePwm, string sig)
        {
            var parser = new DiagnosticsParser { FixturePwm = fixturePwm };
            bool? result = null;
            foreach (string line in Report)
                result = parser.ProcessLine(line.StartsWith("SIG:") ? "SIG: " + sig : line);
            return result;
        }

        Check(Run(0, "1") == true, "Without a fixture PWM a non-zero SIG must pass");
        Check(Run(1500, "1540") == true, "SIG within +50 rejected");
        Check(Run(1500, "1450") == true, "SIG within -50 rejected");
        Check(Run(1500, "1551") == false, "SIG above +50 accepted");
        Check(Run(1500, "1") == false, "SIG far from the fixture PWM accepted");

        var fcat2 = new DiagnosticsParser { BoardType = "FCAT2", FixturePwm = 1600 };
        string[] report =
        [
            "DIAGNOSTICS REPORT BEGIN", "CRC: OK", "SER: fcat2-001",
            "I2C_IO: OK", "ACC_IC: OK", "SW: OK", "BUZ: OK",
            "OUT_HS: OK", "OUT_LS: OK", "OUT_TV: OK", "EXT: OK",
            "BAT: 3250", "LED_R: 2000", "LED_G: 1764",
            "LED_Y: 1745", "PWM: 1700", "DIAGNOSTICS REPORT END"
        ];
        bool? fcat2Result = null;
        foreach (string line in report) fcat2Result = fcat2.ProcessLine(line);
        Check(fcat2Result == false && fcat2.LastInvalidField == "PWM", "FCAT2 PWM outside +-50 accepted");
        return Task.CompletedTask;
    }

    private static Task TestCompatibility()
    {
        string c0 = Path.Combine(TestRoot, "firmware-C0.hex");
        string g0 = Path.Combine(TestRoot, "firmware.hex");
        string fcat2 = Path.Combine(TestRoot, "fcat2_ac1-dr1-es1-it12-pb3s-st2m-si30m-ad0s-pa0s.hex");
        File.WriteAllText(c0, "test");
        File.WriteAllText(g0, "test");
        File.WriteAllText(fcat2, "test");
        Check(FirmwareCompatibility.Validate("C0", c0) == "", "C0 file rejected");
        Check(FirmwareCompatibility.Validate("C0", fcat2) == "", "FCAT2 production file rejected as C0 firmware");
        Check(FirmwareCompatibility.Validate("G0", g0) == "", "Legacy G0 file rejected");
        Check(FirmwareCompatibility.Validate("G0", c0).Contains("ERROR"), "C0 file accepted for G0");
        Check(FirmwareCompatibility.Validate("C0", g0).Contains("ERROR"), "G0 file accepted for C0");
        Check(FirmwareCompatibility.Validate("UNKNOWN", g0).Contains("ERROR"), "Unknown MCU accepted");
        Check(FirmwareCompatibility.Validate("G0", g0 + ".missing").Contains("ERROR"), "Missing file accepted");
        Check(FirmwareCompatibility.ValidateBoard("FCAT2", fcat2) == "", "FCAT2 firmware filename rejected");
        Check(FirmwareCompatibility.ValidateBoard("FCAT2", Path.Combine(TestRoot, "fcat20_test.hex")).Contains("ERROR"), "Invalid FCAT2 prefix accepted");

        var withParameters = new ApiService.FirmwareMetadataResponse(1, "FCAT2 Базова", "fcat2_bazova.hex", null,
            AccelerometerEnabled: true, NoSelfInitiation: true, UseExternalSwitch: true,
            ImpactActivationThresholdMilliG: 12000, PowerButtonHoldTimeSeconds: 3, SafetyTimerSeconds: 120,
            ActivatorSelfInitiationTimerSeconds: 1800, ActivationDelaySeconds: 0, PreArmMinDurationSeconds: 3);
        Check(ApiService.BuildFcat2FileName(withParameters) == "fcat2_ac1-ns1-es1-it12-pb3s-st2m-si30m-ad0s-pa3s.hex",
            "FCAT2 file name not built from parameters: " + ApiService.BuildFcat2FileName(withParameters));
        Check(ApiService.BuildFcat2FileName(withParameters with { ImpactActivationThresholdMilliG = 8500, SafetyTimerSeconds = 3600 })
            == "fcat2_ac1-ns1-es1-it8.5-pb3s-st1h-si30m-ad0s-pa3s.hex", "FCAT2 fractional threshold or hours misformatted");
        Check(ApiService.BuildFcat2FileName(new ApiService.FirmwareMetadataResponse(2, "FCAT2 Єдрон", "fcat2_yedron.hex", null)) == null,
            "Firmware without FCAT2 parameters got a generated name");
        return Task.CompletedTask;
    }

    private static Task TestMissingReworkSerialCounter()
    {
        var counter = new UniqueBoardCounter();

        Check(counter.Register("D111111", "MCU-1"), "First missing serial was not counted");
        Check(!counter.Register("d111111", "mcu-1"), "The same MCU with D111111 was counted twice");
        Check(counter.Register("D111111", "MCU-2"), "Another MCU with D111111 was not counted");
        Check(counter.Count == 2, "Missing serial count is incorrect");

        Check(counter.Register("D111111", ""), "D111111 without MCU was not counted");
        Check(counter.Register("D111111", ""), "Second D111111 without MCU was not counted");
        Check(counter.Count == 4, "D111111 without MCU must count every board");

        Check(counter.Register("D123456", "MCU-2"), "Regular serial was not counted");
        Check(!counter.Register("D123456", "MCU-2"), "Regular serial duplicate was counted");
        Check(counter.Count == 5, "Regular serial uniqueness changed");
        return Task.CompletedTask;
    }

    private static Task TestMissingReworkSerialDatabaseRows()
    {
        var (db, path) = Database();

        foreach (string mcuId in new[] { "MCU-1", "MCU-1", "MCU-2", "", "" })
        {
            db.SaveFlashedBoard(
                "1", "order", "D111111", mcuId, "STM32G0", "firmware", "REWORK",
                "product", string.Empty);
        }

        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE serial_number = 'D111111'") == 4,
            "D111111 device registrations are not unique by MCU");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_rework_registrations WHERE serial_number = 'D111111'") == 4,
            "D111111 rework registrations are not unique by MCU");
        Check(db.LoadPendingReworkSummariesFrom(DateTime.Today).Single().Quantity == 4,
            "Local data quantity does not match unique boards");
        return Task.CompletedTask;
    }

    private static Task TestMissingReworkSerialDuplicatesCleanup()
    {
        var (db, path) = Database();
        // Дублікати D111111 з тим самим MCU, записані попередньою версією.
        Sql(path, "DROP INDEX ux_pending_rework_missing_serial_mcu");
        Sql(path, "DROP INDEX ux_pending_device_rework_missing_serial_mcu");
        for (int index = 0; index < 3; index++)
        {
            Sql(path, $"""
                INSERT INTO pending_rework_registrations
                    (user_id, order_id, serial_number, product_name, firmware_name, firmware_path,
                     firmware_checksum_sha256, mcu_id, mcu_name, result, created_at_ticks)
                VALUES ('1', 'order', 'D111111', 'product', 'fw', '', '', 'MCU-1', 'STM32G0', 'OK', {index + 1})
                """);
            Sql(path, $"""
                INSERT INTO pending_device_registrations
                    (user_id, order_id, serial_number, mcu_id, mcu_name, firmware_name, firmware_path,
                     firmware_checksum_sha256, registration_type, created_at_ticks)
                VALUES ('1', 'order', 'D111111', 'MCU-1', 'STM32G0', 'fw', '', '', 'REWORK', {index + 1})
                """);
        }

        db.Initialize();

        Check(Sql(path, "SELECT COUNT(*) FROM pending_rework_registrations WHERE mcu_id = 'MCU-1'") == 1,
            "Old D111111 rework duplicates were not removed");
        Check(Sql(path, "SELECT created_at_ticks FROM pending_rework_registrations WHERE mcu_id = 'MCU-1'") == 3,
            "The newest D111111 rework row was not kept");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE mcu_id = 'MCU-1'") == 1,
            "Old D111111 device duplicates were not removed");
        return Task.CompletedTask;
    }

    private static async Task TestReworkSerialFormat()
    {
        var (vm, _, _, _) = ViewModel();
        Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, "Reflash"));
        bool Accepts(string serial) => (bool)Invoke(vm, "IsSerialReadyForCurrentMode", serial)!;

        Set(vm, "_boardType", BoardType.Fcat2);
        Check(Accepts("V 1234567") && Accepts("V1234567"), "FCAT2 serial rejected");
        Check(!Accepts("D1234567") && !Accepts("D123456") && !Accepts("V 123456") && !Accepts(""),
            "Wrong serial accepted for FCAT2 rework");

        Set(vm, "_boardType", BoardType.Fcat);
        Check(Accepts("D1234567") && Accepts("D123456") && !Accepts("V 1234567"), "FCAT rework serial check changed");
        await vm.ShutdownAsync();
    }

    private static (LocalDatabaseService Db, string Path) Database()
    {
        string path = Path.Combine(TestRoot, Guid.NewGuid() + ".db");
        var db = new LocalDatabaseService(path);
        db.Initialize();
        return (db, path);
    }

    private static Task TestProductionBoxRecovery()
    {
        var (db, path) = Database();
        var tracker = new BoxTrackingService();
        tracker.RegisterFlashedBoard(2, "D001", "firmware");
        db.SaveFlashedBoard("1", "", "D001", "mcu1", "G0", "firmware", "PRODUCTION", "", "",
            tracker.GetState(2, "firmware"));
        db = new LocalDatabaseService(path);
        db.Initialize();
        var saved = db.LoadProductionBox("1")!;
        Check(saved.SerialNumbers.SequenceEqual(new[] { "D001" }) && saved.BoxQuantity == 2 &&
            saved.FirmwareName == "firmware", "Partial box was lost");
        Check(db.LoadProductionBox("2") == null, "Another user's box was restored");
        tracker = new BoxTrackingService();
        tracker.Restore(saved);
        tracker.LoadReports(new[] { new BoxReport { BoxNumber = 99 } });
        Check(tracker.CurrentBoxNumber == 1, "API refresh renumbered the active box");
        var completed = tracker.RegisterFlashedBoard(2, "D002", "firmware")!;
        tracker.NextBox();
        Sql(path, "CREATE TRIGGER fail_box BEFORE INSERT ON pending_box_reports BEGIN SELECT RAISE(ABORT, 'test'); END;");
        bool failed = false;
        try
        {
            db.SaveFlashedBoard("1", "", "D002", "mcu2", "G0", "firmware", "PRODUCTION", "", "",
                tracker.GetState(2, "firmware"), completed);
        }
        catch (SqliteException) { failed = true; }
        Check(failed && db.LoadProductionBox("1")!.SerialNumbers.Count == 1 &&
            Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 1, "Failed completion was not rolled back");
        Sql(path, "DROP TRIGGER fail_box;");
        db.SaveFlashedBoard("1", "", "D002", "mcu2", "G0", "firmware", "PRODUCTION", "", "",
            tracker.GetState(2, "firmware"), completed);
        saved = new LocalDatabaseService(path).LoadProductionBox("1")!;
        Check(saved.BoxNumber == 2 && saved.SerialNumbers.Count == 0, "Completed box reopened");
        Check(db.LoadPendingBoxReports().Single().SerialNumbersText == "D001-D002", "Serial numbers were lost");
        tracker.RegisterFlashedBoard(2, "D003", "firmware");
        var partial = tracker.CompleteCurrentBox("firmware")!;
        tracker.NextBox();
        db.CompleteProductionBox("1", partial, tracker.GetState(2, "firmware"));
        Check(db.LoadProductionBox("1")!.BoxNumber == 3 && db.LoadPendingBoxReports().Count == 2,
            "Manual completion was not persisted");

        var repeat = new BoxTrackingService();
        Check(repeat.RegisterFlashedBoard(2, "V 1234567", "firmware") == null &&
              repeat.RegisterFlashedBoard(2, "v 1234567 ", "firmware") == null &&
              repeat.CurrentBoxCount == 1, "A board flashed twice was counted twice in the box");
        repeat.Restore(new ProductionBoxState { BoxNumber = 449, SerialNumbers = { "D0000001", "D0000001" } });
        Check(repeat.CurrentBoxCount == 1, "A saved box kept a board twice");
        return Task.CompletedTask;
    }

    private static Task TestCompletedBoxEditing()
    {
        var (db, path) = Database();
        db.AddPendingBoxReport("1", new BoxReport
        {
            BoxNumber = 99,
            Quantity = 3,
            FirmwareName = "firmware.hex",
            SerialNumbersText = "D0001-D0003",
            FirstSerial = "D0001",
            LastSerial = "D0003"
        });

        BoxReport source = db.LoadPendingBoxReports().Single();
        Check(source.LocalId > 0 && !source.IsSynced, "Editable local box identity was not loaded");
        Check(BoxReportEditor.TryReplace(source, "D0002", "D0100", out BoxReport replaced, out string replaceError),
            "Replacement failed: " + replaceError);
        Check(replaced.Quantity == 3 && replaced.SerialNumbersText == "D0001, D0003, D0100",
            "Replacement did not rebuild the box range");
        Check(db.UpdatePendingBoxReport(source.LocalId, replaced), "Replacement was not saved");

        source = db.LoadPendingBoxReports().Single();
        Check(BoxReportEditor.TryAdd(source, "D0101", out BoxReport appended, out string addError),
            "Append failed: " + addError);
        Check(appended.Quantity == 4 && appended.SerialNumbersText == "D0001, D0003, D0100-D0101",
            "Append did not update quantity and ranges");
        Check(db.UpdatePendingBoxReport(source.LocalId, appended), "Append was not saved");
        Check(!BoxReportEditor.TryAdd(appended, "d0101", out _, out _), "Duplicate serial was accepted");
        Check(!BoxReportEditor.TryReplace(appended, "D9999", "D0200", out _, out _),
            "Missing serial was replaced");

        Sql(path, "UPDATE pending_box_reports SET is_synced = 1");
        BoxReport synced = db.LoadPendingBoxReports().Single();
        Check(synced.IsSynced && !db.UpdatePendingBoxReport(synced.LocalId, appended),
            "Synchronized box remained editable");
        return Task.CompletedTask;
    }

    private static async Task TestBoardReplacementDatabase()
    {
        var (db, path) = Database();
        db.SaveFlashedBoard("1", "", "D0000002", "MCU2", "STM32G0", "fw", "PRODUCTION", "", "fw.hex");
        db.AddPendingBoxReport("1", new BoxReport
        {
            BoxNumber = 5, Quantity = 3, FirmwareName = "fw", SerialNumbersText = "D0000001-D0000003",
            FirstSerial = "D0000001", LastSerial = "D0000003"
        });
        Sql(path, "UPDATE pending_box_reports SET is_synced = 1");
        Sql(path, "UPDATE pending_device_registrations SET is_synced = 1");
        Check(db.FindProductionBoard("mcu2")?.SerialNumber == "D0000002", "Board was not found by MCU");
        Check(db.FindBoxNumberOfSerial("D0000002") == 5, "Box of the board was not found");

        ReplacedBox? box = db.ReplaceBoard("1", "D0000002", "D0000009", "MCU9", "G0", "fw", "fw.hex");
        BoxReport report = db.LoadPendingBoxReports().Single();
        Check(box is { BoxNumber: 5, IsSynced: true, CurrentBoxUserId: null }, "Wrong replaced box");
        Check(report.Quantity == 3 && report.SerialNumbersText == "D0000001, D0000003, D0000009",
            "Completed box was not updated");
        Check(report.IsSynced, "A sent box would be sent again as a second box");
        Check(db.FindProductionBoard("D0000002") == null && db.FindProductionBoard("MCU2") == null,
            "The replaced board is still found");
        Check(db.FindProductionBoard("D0000009")?.McuId == "MCU9", "The new board is not found");
        Check(db.CountPendingDeviceRegistrationsFrom(DateTime.Now, "PRODUCTION") == 1 &&
              db.LoadProductionFirmwareReport(DateTime.Today, DateTime.Today).Single().Quantity == 1,
            "A replacement was counted as one more board");

        // MCU only: the serial and the box stay.
        Check(db.ReplaceBoard("1", "D0000009", "D0000009", "MCU10", "G0", "fw", "fw.hex") == null,
            "An MCU replacement changed a box");
        Check(db.FindProductionBoard("D0000009")?.McuId == "MCU10", "New MCU was not stored");

        // Rejected by the box: nothing is queued.
        bool failed = false;
        try { db.ReplaceBoard("1", "D0000001", "D0000003", "X", "G0", "fw", "fw.hex"); }
        catch (InvalidOperationException) { failed = true; }
        Check(failed && Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 3,
            "A rejected replacement was partly saved");

        var requests = new List<string>();
        var api = new ApiService("http://test.invalid/", new Handler(async request =>
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {await request.Content!.ReadAsStringAsync()}")));
        await Task.Run(() => db.SyncPending(api));
        Check(requests.Count == 2 &&
              requests[0].StartsWith("PUT /api/device-registrations/D0000002 ") &&
              requests[0].Contains("\"serialNumber\":\"D0000009\"") && requests[0].Contains("\"mcuId\":\"MCU9\"") &&
              requests[1].StartsWith("PUT /api/device-registrations/D0000009 "),
            "Replacements were not sent as PUT by the old serial: " + string.Join("; ", requests));
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE is_synced = 0") == 0,
            "Sent replacements stayed in the queue");
    }

    private static async Task TestReplacementRewritesFlashRecord()
    {
        var (db, path) = Database();
        db.SaveFlashedBoard("1", "", "D0000001", "OLD1", "STM32G0", "fw-old", "PRODUCTION", "", "old.hex");
        db.SaveFlashedBoard("1", "", "D0000005", "OLD5", "STM32G0", "fw-old", "PRODUCTION", "", "old.hex");
        Sql(path, "UPDATE pending_device_registrations SET is_synced = 1 WHERE serial_number = 'D0000005'");

        // Not sent yet, replaced twice: the row holds the newest board, the server first gets the old one.
        db.ReplaceBoard("1", "D0000001", "D0000002", "NEW2", "G0", "fw-new", "new.hex");
        db.ReplaceBoard("1", "D0000002", "D0000003", "NEW3", "G0", "fw-new", "new.hex");
        // Already sent: rewritten in place, sent only as a replacement.
        db.ReplaceBoard("1", "D0000005", "D0000006", "NEW6", "G0", "fw-new", "new.hex");
        // Flashed on another PC: only the replacement is queued for the server.
        db.ReplaceBoard("1", "D0000009", "D0000010", "NEW10", "G0", "fw-new", "new.hex");

        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE operation <> 'REPLACE' " +
                        "AND serial_number = 'D0000003' AND mcu_id = 'NEW3' AND firmware_path = 'new.hex'") == 1 &&
              Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE operation <> 'REPLACE' " +
                        "AND serial_number = 'D0000006' AND mcu_id = 'NEW6' AND firmware_name = 'fw-new'") == 1,
            "The local flash record was not rewritten to the new board");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE operation <> 'REPLACE'") == 2,
            "A board flashed on another PC was added to the local flash records");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE operation <> 'REPLACE' " +
                        "AND serial_number IN ('D0000001', 'D0000002', 'D0000005')") == 0,
            "An old serial is still in the local flash records");
        Check(db.FindProductionBoard("D0000003")?.McuId == "NEW3" && db.FindProductionBoard("D0000001") == null,
            "The replaced board is found by its old serial");
        Check(db.FindProductionFirmwareOfSerial("D0000006")?.FileName == "new.hex",
            "The firmware of the new board is not found");
        Check(db.CountPendingDeviceRegistrationsFrom(DateTime.Now, "PRODUCTION") == 2,
            "A replacement changed the number of flashed boards");

        var requests = new List<string>();
        var api = new ApiService("http://test.invalid/", new Handler(async request =>
            requests.Add($"{request.Method} {request.RequestUri!.AbsolutePath} {await request.Content!.ReadAsStringAsync()}")));
        await Task.Run(() => db.SyncPending(api));
        Check(requests.Count == 5 &&
              requests[0].StartsWith("POST /api/device-registrations ") &&
              requests[0].Contains("\"serialNumber\":\"D0000001\"") && requests[0].Contains("\"mcuId\":\"OLD1\"") &&
              requests[0].Contains("\"firmwarePath\":\"old.hex\"") &&
              requests[1].StartsWith("PUT /api/device-registrations/D0000001 ") &&
              requests[2].StartsWith("PUT /api/device-registrations/D0000002 ") &&
              requests[3].StartsWith("PUT /api/device-registrations/D0000005 ") &&
              requests[4].StartsWith("PUT /api/device-registrations/D0000009 "),
            "Unexpected requests: " + string.Join("; ", requests));
    }

    private static async Task TestBoardReplacementCycle()
    {
        var (vm, firmware, serial, path) = ViewModel();
        var db = new LocalDatabaseService(path);
        db.SaveFlashedBoard("1", "", "D0000001", "OLD", "STM32G0", "fw", "PRODUCTION", "", "fw.hex",
            new ProductionBoxState { BoxNumber = 4, BoxQuantity = 2, FirmwareName = "fw", SerialNumbers = ["D0000001"] });
        var tracking = (BoxTrackingService)Field(vm, "_boxTracking").GetValue(vm)!;
        tracking.Restore(db.LoadProductionBox("1")!);

        Task run = (Task)Invoke(vm, "RunBoardReplacement", "D0000001", "D0000002")!;
        await Until(() => vm.Status == "Testing");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 1, "Old data changed before the test");
        EmitReport(vm);
        await run;

        Check(firmware.ProductionWrites == 1 && !vm.IsBusy && vm.Status == "Board replaced",
            "Replacement did not flash exactly one board and stop: " + vm.Status);
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE operation = 'REPLACE' " +
            "AND old_serial_number = 'D0000001' AND serial_number = 'D0000002' AND mcu_id = 'ABC123'") == 1,
            "Replacement was not queued");
        Check(tracking.GetState(2, "fw").SerialNumbers.Single() == "D0000002" &&
              db.LoadProductionBox("1")!.SerialNumbers.Single() == "D0000002", "Current box was not updated");
        Check(serial.Commands[^1] == "POWER_OFF", "Power stayed on after the replacement");
        Check(Field(vm, "_pendingReplacement").GetValue(vm) == null, "Replacement stayed active");
        await vm.ShutdownAsync();
    }

    private static long Sql(string path, string sql)
    {
        using var connection = new SqliteConnection("Data Source=" + path);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar() ?? 0);
    }

    private static void Add(LocalDatabaseService db, bool rework, string firmware)
    {
        if (rework)
            db.AddPendingReworkRegistration("1", "order", "D1234567", "product", firmware, firmware, "ABC123", "STM32G0", "OK");
        else
            db.AddPendingDeviceRegistration("1", "order", "D1234567", "ABC123", "STM32G0", firmware, "REWORK");
    }

    private static Task TestMigration()
    {
        var (db, path) = Database();
        Add(db, false, "old");
        foreach (string table in new[] { "pending_device_registrations", "pending_rework_registrations", "pending_box_reports" })
            Sql(path, $"ALTER TABLE {table} DROP COLUMN revision;");
        db.Initialize();
        Check(Sql(path, "SELECT revision FROM pending_device_registrations") == 1, "Migration lost the row or revision");
        return Task.CompletedTask;
    }

    private static async Task TestRevision(bool rework)
    {
        var (db, path) = Database();
        Add(db, rework, "old");
        int requests = 0;
        var handler = new Handler(_ =>
        {
            if (Interlocked.Increment(ref requests) == 1) Add(db, rework, "new");
            return Task.CompletedTask;
        });
        var api = new ApiService("http://test.invalid/", handler);
        await Task.Run(() => db.SyncPending(api));
        string table = rework ? "pending_rework_registrations" : "pending_device_registrations";
        Check(Sql(path, $"SELECT is_synced FROM {table}") == 0, "An unsent update was marked synced");
        Check(Sql(path, $"SELECT revision FROM {table}") == 2, "Revision was not incremented");
        await Task.Run(() => db.SyncPending(api));
        Check(Sql(path, $"SELECT is_synced FROM {table}") == 1, "New version was not synced");
        Check(requests == 2, "Unexpected request count");
    }

    private static async Task TestConcurrentSync()
    {
        var (db, _) = Database();
        Add(db, false, "firmware");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int requests = 0;
        var api = new ApiService("http://test.invalid/", new Handler(async _ =>
        {
            Interlocked.Increment(ref requests);
            entered.TrySetResult();
            await release.Task;
        }));
        Task first = Task.Run(() => db.SyncPending(api));
        await entered.Task;
        Task second = Task.Run(() => db.SyncPending(api));
        release.SetResult();
        await Task.WhenAll(first, second);
        Check(requests == 1, "Concurrent sync duplicated a POST");
    }

    private static async Task TestActiveProductionTask()
    {
        var api = new ApiService("http://test.invalid/", new Handler(_ => Task.CompletedTask, request =>
            request.RequestUri!.AbsolutePath switch
            {
                "/api/date-plans/my-active" =>
                    "[{\"id\":5,\"rework\":true,\"status\":\"AWAITING_FLASH\",\"productId\":1,\"quantity\":10}," +
                    "{\"id\":7,\"rework\":false,\"productionTaskId\":4,\"operationName\":\"Прошивка\",\"productId\":2,\"quantity\":100}]",
                "/api/products" =>
                    "[{\"id\":2,\"name\":\"FCAT2 Єдрон\",\"boardTypeName\":\"FCAT2\",\"g0FirmwareId\":9,\"g0FirmwareName\":\"fcat2_edron\"}]",
                _ => "[]"
            }));

        ProductionTaskInfo? task = await Task.Run(api.LoadActiveProductionTask);

        Check(task != null && task.TaskId == 7 && task.ProductionTaskId == 4 && task.Quantity == 100 &&
              task.ProductName == "FCAT2 Єдрон" && task.BoardTypeName == "FCAT2" &&
              task.G0FirmwareId == 9 && task.G0FirmwareName == "fcat2_edron" && task.C0FirmwareId == null,
            "The production task was not read from the site");
        Check(task!.DisplayName.Contains("Завдання №4") && task.DisplayName.Contains("100 шт"),
            "The task is not described for the flasher: " + task.DisplayName);

        var none = new ApiService("http://test.invalid/", new Handler(_ => Task.CompletedTask, _ => "[]"));
        Check(await Task.Run(none.LoadActiveProductionTask) == null, "A task was found where none is taken");
    }

    private static Task TestAtomicSave()
    {
        var (db, path) = Database();
        Sql(path, "CREATE TRIGGER reject_rework BEFORE INSERT ON pending_rework_registrations BEGIN SELECT RAISE(ABORT, 'test failure'); END;");
        bool failed = false;
        try { db.SaveFlashedBoard("1", "order", "D1234567", "ABC123", "STM32G0", "fw", "REWORK", "product", "fw.hex"); }
        catch (SqliteException) { failed = true; }
        Check(failed, "Expected save failure");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 0, "Half of the rework registration was committed");
        return Task.CompletedTask;
    }

    private static async Task TestCancelledFirmware()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var firmware = new FirmwareService { RunCancellationToken = cts.Token };
        bool cancelled = false;
        try { await firmware.GetDeviceType(); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled, "Cancellation was converted into a native API error");
    }

    private static async Task TestAsyncInitialization()
    {
        var (db, _) = Database();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = new ApiService("http://test.invalid/", new Handler(async _ =>
        {
            entered.TrySetResult();
            await release.Task;
        }, request => request.RequestUri!.AbsolutePath.EndsWith("/count") ? "{\"count\":3}" : "[]"));
        var vm = new MainViewModel(api, db, new CurrentUser { Id = "1", Username = "test" },
            new FakeFirmware(), new FakeSerial());
        Task initialization = vm.InitializeAsync();
        await entered.Task;
        Check(vm.IsBusy && !initialization.IsCompleted, "Initialization did not yield to the dispatcher");
        await vm.StopAll();
        Check(vm.IsBusy, "Stop incorrectly enabled a run during data loading");
        release.SetResult();
        await initialization;
        Check(!vm.IsBusy && vm.FlashedToday == 3, "API snapshot was not applied");
        await Until(() => !(bool)Field(vm, "_backgroundSyncRunning").GetValue(vm)!);
        await vm.ShutdownAsync();
    }

    private static async Task TestWindowClose()
    {
        var (db, _) = Database();
        var window = new FCatFlasher.MainWindow(
            new ApiService("http://test.invalid/", new Handler(_ => throw new Exception("Unexpected HTTP"))),
            db, new CurrentUser { Id = "1", Username = "test", IsOffline = true });
        bool closed = false;
        window.Closed += (_, _) => closed = true;
        window.Close();
        await Until(() => closed);
    }

    private static (MainViewModel Vm, FakeFirmware Firmware, FakeSerial Serial, string DbPath) ViewModel(Action<string, string>? showFirmwareErrorDialog = null)
    {
        var (db, path) = Database();
        var firmware = new FakeFirmware();
        var serial = new FakeSerial();
        var vm = new MainViewModel(new ApiService("http://test.invalid/", new Handler(_ => throw new Exception("Unexpected HTTP"))),
            db, new CurrentUser { Id = "1", Username = "test", IsOffline = true }, firmware, serial,
            showFirmwareErrorDialog ?? ((_, message) => throw new Exception("Unexpected dialog: " + message)));
        Set(vm, "_settingsLoaded", false);
        vm.BoardTypeSelector = () => BoardType.Fcat;
        string directory = Path.Combine(TestRoot, Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "test.hex"), "fake");
        vm.TestFirmwareDirectory = directory;
        vm.FirmwarePath = Path.Combine(directory, "production.hex");
        File.WriteAllText(vm.FirmwarePath, "fake");
        vm.G0FirmwarePath = vm.FirmwarePath;
        vm.BoxQuantity = 2;
        // The operator's settings of this PC must not affect the fake report (SIG: 1).
        vm.FixturePwm = 0;
        return (vm, firmware, serial, path);
    }

    private static async Task Until(Func<bool> predicate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!predicate()) await Task.Delay(10, timeout.Token);
    }

    private static async Task TestStopDuringDetection()
    {
        var (vm, firmware, serial, _) = ViewModel();
        firmware.ConnectionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TestFirmwareCommand.Execute(null);
        await Until(() => firmware.ConnectionCalls > 0);
        Task stop = vm.StopAll();
        Check(vm.IsBusy && !stop.IsCompleted, "New run was enabled before the native operation finished");
        firmware.ConnectionGate.SetResult(true);
        await stop;
        Check(firmware.Writes == 0 && firmware.Unlocks == 0, "Stop allowed flashing to start");
        Check(!vm.IsBusy && serial.Commands[^1] == "POWER_OFF", "Stop did not finish safely");
        await vm.ShutdownAsync();
    }

    private static async Task TestRepeatedBoards()
    {
        var (vm, firmware, serial, _) = ViewModel();
        firmware.PauseWriteAt = 3;
        vm.TestFirmwareCommand.Execute(null);
        await Until(() => firmware.Writes == 3);
        Task stop = vm.StopAll();
        firmware.WriteGate.SetResult("OK");
        await stop;
        Check(!vm.IsBusy && firmware.Writes == 3, "Board loop did not stop");
        firmware.PauseWriteAt = 4;
        firmware.WriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TestFirmwareCommand.Execute(null);
        await Until(() => firmware.Writes == 4);
        stop = vm.StopAll();
        firmware.WriteGate.SetResult("OK");
        await stop;
        Check(serial.Commands[^1] == "POWER_OFF", "Restart retained stale run state");
        await vm.ShutdownAsync();
    }

    private static void EmitReport(MainViewModel vm)
    {
        foreach (string line in Report) Invoke(vm, "OnDataReceived", line);
        Invoke(vm, "OnDataReceived", Report[^1]);
    }

    private static async Task TestUartCompletion()
    {
        var (vm, _, serial, _) = ViewModel();
        vm.TestOnlyCommand.Execute(null);
        await Until(() => vm.Status == "Testing");
        EmitReport(vm);
        // Test-only now runs in a loop: after a result it waits for the board to be removed.
        await Until(() => serial.Commands.Contains("BUZZ_OK"));
        await Task.Delay(100);
        Check(serial.Commands.Count(x => x == "BUZZ_OK") == 1, "Duplicate UART result repeated completion");
        Check(vm.IsBusy, "Test-only stopped after one board instead of waiting for the next");
        await vm.StopAll();
        Check(!vm.IsBusy, "Stop did not end the test-only loop");
        await vm.ShutdownAsync();
    }

    private static async Task TestStopWaitingSerial()
    {
        var (vm, firmware, _, _) = ViewModel();
        Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, "Production"));
        Task run = (Task)Invoke(vm, "StartFullCycle")!;
        await Until(() => vm.Status == "Testing");
        EmitReport(vm);
        await Until(() => vm.Status == "Waiting serial");
        await vm.StopAll();
        await run;
        vm.ScannedSerial = "D1234567";
        await Task.Delay(300);
        Check(firmware.ProductionWrites == 0 && !vm.IsBusy, "Serial input revived a cancelled run");
        await vm.ShutdownAsync();
    }

    private static async Task TestRegistrationFailure()
    {
        var (vm, firmware, _, path) = ViewModel();
        Sql(path, "DROP TABLE pending_device_registrations;");
        Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, "Production"));
        Task run = (Task)Invoke(vm, "StartFullCycle")!;
        await Until(() => vm.Status == "Testing");
        EmitReport(vm);
        await Until(() => vm.Status == "Waiting serial");
        vm.ScannedSerial = "D1234567";
        await run;
        var box = (BoxTrackingService)Field(vm, "_boxTracking").GetValue(vm)!;
        Check(firmware.ProductionWrites == 1 && box.CurrentBoxCount == 0, "Unregistered board was counted or flashed again");
        Check(vm.Log.Contains("не зареєстровано"), "Missing registration failure message");
        await vm.ShutdownAsync();
    }

    private static async Task TestStopDuringDiagnostics()
    {
        var (vm, _, serial, _) = ViewModel();
        vm.TestOnlyCommand.Execute(null);
        await Until(() => vm.Status == "Testing");
        Task first = vm.StopAll();
        Task second = vm.StopAll();
        Check(ReferenceEquals(first, second), "Repeated Stop started a second shutdown");
        await first;
        EmitReport(vm);
        await Task.Delay(50);
        Check(!vm.IsBusy && !serial.Commands.Contains("BUZZ_OK"), "Cancelled diagnostics still completed");
        await vm.ShutdownAsync();
    }

    private static async Task TestStopDuringFlash()
    {
        var (vm, firmware, serial, path) = ViewModel();
        firmware.PauseProduction = true;
        Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, "Production"));
        Task run = (Task)Invoke(vm, "StartFullCycle")!;
        await Until(() => vm.Status == "Testing");
        EmitReport(vm);
        await Until(() => vm.Status == "Waiting serial");
        vm.ScannedSerial = "D1234567";
        await Until(() => firmware.ProductionWrites == 1);
        int commandsBeforeStop = serial.Commands.Count;
        Task stop = vm.StopAll();
        Check(vm.IsBusy && !stop.IsCompleted, "Stop abandoned the active native call");
        Check(serial.Commands.Count == commandsBeforeStop, "Power was switched during the native call");
        firmware.ProductionGate.SetResult();
        await stop;
        await run;
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 0, "Cancelled operation was registered");
        Check(serial.Commands[^1] == "POWER_OFF", "Stop did not power off after the native call");
        await vm.ShutdownAsync();
    }

    private static async Task TestSuccessfulFlash(bool rework)
    {
        var (vm, firmware, _, path) = ViewModel();
        Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, rework ? "Reflash" : "Production"));
        Task run = (Task)Invoke(vm, "StartFullCycle")!;
        await Until(() => vm.Status == "Testing");
        EmitReport(vm);
        await Until(() => Field(vm, "_cycleState").GetValue(vm)!.ToString() == "WaitingSerial");
        vm.ScannedSerial = "D1234567";
        await Until(() => firmware.ProductionWrites == 1 && vm.Status == "Testing");
        await vm.StopAll();
        await run;
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 1, "Wrong device registration count");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_rework_registrations") == (rework ? 1 : 0), "Wrong rework registration count");
        var restarted = new MainViewModel(
            new ApiService("http://test.invalid/", new Handler(_ => throw new Exception("Unexpected HTTP"))),
            new LocalDatabaseService(path), new CurrentUser { Id = "1", Username = "test", IsOffline = true },
            new FakeFirmware(), new FakeSerial());
        var restoredBox = (BoxTrackingService)Field(restarted, "_boxTracking").GetValue(restarted)!;
        Check(restoredBox.CurrentBoxCount == (rework ? 0 : 1), "Restart restored an incorrect board count");
        if (!rework)
        {
            Check(restarted.BoxQuantity == 2 &&
                restoredBox.GetState(2, "").SerialNumbers.Single() == "D1234567", "Restart lost box details");
        }
        await restarted.ShutdownAsync();
        await vm.ShutdownAsync();
    }

    private static async Task TestWrongFirmware()
    {
        int dialogs = 0;
        string message = "";
        var (vm, firmware, _, path) = ViewModel((_, details) =>
        {
            dialogs++;
            message = details;
        });
        vm.FirmwarePath = Path.Combine(TestRoot, "firmware-C0.hex");
        Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, "Production"));
        Task run = (Task)Invoke(vm, "StartFullCycle")!;
        await Until(() => vm.Status == "Testing");
        EmitReport(vm);
        await Until(() => vm.Status == "Waiting serial");
        vm.ScannedSerial = "D1234567";
        await Until(() => dialogs == 1 && vm.Status == "Testing");
        Check(vm.IsBusy && !run.IsCompleted, "Cycle stopped after acknowledging the dialog");
        Check(message.Contains("C0 firmware cannot be written to G0") && message.Contains("ОК"),
            "Dialog is missing the mismatch details or continuation instruction");
        Check(firmware.ProductionWrites == 0, "Incompatible firmware was written");
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 0, "Rejected board was registered");
        await vm.StopAll();
        await run;
        await vm.ShutdownAsync();
    }

    private static Task TestFirmwareLibraryGuard()
    {
        string directory = Path.Combine(TestRoot, Guid.NewGuid().ToString());
        Directory.CreateDirectory(directory);
        string known = Path.Combine(directory, "known.hex");
        string unknown = Path.Combine(directory, "unknown.hex");
        File.WriteAllText(known, "library firmware");
        File.WriteAllText(unknown, "local build");
        string cache = Path.Combine(directory, "cache", "firmware-library.json");
        string knownChecksum = FirmwareLibraryGuard.ComputeChecksum(known);

        IReadOnlyList<FirmwareLibraryEntry>? library =
            [new FirmwareLibraryEntry(7, "Production 1.2", "known.hex", knownChecksum.ToUpperInvariant())];
        var guard = new FirmwareLibraryGuard(() => library, cache);

        FirmwareCheckResult ok = guard.Check(known, online: true);
        Check(ok.Allowed && ok.Match?.Id == 7 && ok.Checksum == knownChecksum, "Library firmware was rejected: " + ok.Message);
        FirmwareCheckResult rejected = guard.Check(unknown, online: true);
        Check(!rejected.Allowed && rejected.Message.Contains("немає в бібліотеці"), "Unknown firmware was allowed");
        Check(!guard.Check(Path.Combine(directory, "missing.hex"), online: true).Allowed, "Missing file was allowed");
        using (new FileStream(known, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            FirmwareCheckResult locked = guard.Check(known, online: true);
            Check(!locked.Allowed && locked.Message.Contains("Не вдалося прочитати"), "Locked file was not refused: " + locked.Message);
        }

        // No connection: the last library copy is used.
        library = null;
        Check(guard.Check(known, online: true).Allowed && !guard.Check(unknown, online: false).Allowed,
            "Saved library copy was not used without a connection");
        Check(new FirmwareLibraryGuard(() => throw new HttpRequestException("down"), cache).Check(known, true).Allowed,
            "Network error did not fall back to the saved copy");

        // No connection and no copy: nothing can be flashed.
        var empty = new FirmwareLibraryGuard(() => null, Path.Combine(directory, "none.json"));
        FirmwareCheckResult unverified = empty.Check(known, online: false);
        Check(!unverified.Allowed && unverified.Message.Contains("Не вдалося перевірити"),
            "Firmware was allowed without any library");
        return Task.CompletedTask;
    }

    private static async Task TestServerRejections()
    {
        var (db, path) = Database();
        db.AddPendingDeviceRegistration("1", "", "D1234567", "ABC", "STM32G0", "fw", "PRODUCTION");
        db.AddPendingDeviceRegistration("1", "", "D7654321", "DEF", "STM32G0", "fw", "PRODUCTION");
        db.AddPendingDeviceRegistration("1", "", "D1111111", "GHI", "STM32G0", "fw", "PRODUCTION");
        Sql(path, "UPDATE pending_device_registrations SET serial_number = '' WHERE serial_number = 'D1111111'");
        var api = new ApiService("http://test.invalid/", new StatusHandler(request =>
            request.Content!.ReadAsStringAsync().Result.Contains("D1234567")
                ? HttpStatusCode.UnprocessableEntity
                : HttpStatusCode.BadRequest));
        string message = "";
        try { await Task.Run(() => db.SyncPending(api)); }
        catch (InvalidOperationException ex) { message = ex.Message; }

        Check(message.Contains("прошивки немає в бібліотеці") && message.Contains("залишено в черзі") &&
              message.Contains("після виправлення причини на сервері") && message.Contains("прибрано з черги"),
            "Rejections were not explained: " + message);
        Check(Sql(path, "SELECT is_synced FROM pending_device_registrations WHERE serial_number = 'D1234567'") == 0,
            "A 422 registration left the queue");
        Check(Sql(path, "SELECT is_synced FROM pending_device_registrations WHERE serial_number = 'D7654321'") == 0,
            "A 400 registration left the queue");
        Check(Sql(path, "SELECT is_synced FROM pending_device_registrations WHERE serial_number = ''") == 2 &&
              Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE sync_error LIKE '%HTTP 400%'") == 1,
            "A 400 registration without a serial stayed in the queue");

        // The previous version took every 400 out of the queue: those with a serial come back.
        Sql(path, "UPDATE pending_device_registrations SET is_synced = 2, sync_error = 'HTTP 400' WHERE serial_number = 'D7654321'");
        db.Initialize();
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE is_synced = 0 AND sync_error = ''") == 2 &&
              Sql(path, "SELECT is_synced FROM pending_device_registrations WHERE serial_number = ''") == 2,
            "Rejected registrations were not put back correctly");

        var accepting = new ApiService("http://test.invalid/", new StatusHandler(_ => HttpStatusCode.OK));
        await Task.Run(() => db.SyncPending(accepting));
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations WHERE is_synced = 1") == 2,
            "Queued registrations were not sent after the server accepted them");
    }

    private static async Task TestFirmwareChangedDuringCycle(bool inLibrary)
    {
        var (vm, firmware, _, _) = ViewModel();
        ((CurrentUser)Field(vm, "_currentUser").GetValue(vm)!).IsOffline = false;
        string other = Path.Combine(Path.GetDirectoryName(vm.G0FirmwarePath)!, "other.hex");
        File.WriteAllText(other, "other firmware");
        var library = new List<FirmwareLibraryEntry>
        {
            new(1, "fw", "production.hex", FirmwareLibraryGuard.ComputeChecksum(vm.G0FirmwarePath))
        };
        if (inLibrary)
            library.Add(new(2, "other", "other.hex", FirmwareLibraryGuard.ComputeChecksum(other)));
        Set(vm, "_firmwareLibraryGuard", new FirmwareLibraryGuard(() => library,
            Path.Combine(TestRoot, Guid.NewGuid() + ".json")));
        vm.C0FirmwarePath = "";

        // The same steps as ReflashCommand, without its order dialog.
        Check(await (Task<bool>)Invoke(vm, "VerifyFirmwareInLibrary", "test", new[] { vm.G0FirmwarePath })!,
            "Library firmware was rejected at the start");
        Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, "Reflash"));
        Task run = (Task)Invoke(vm, "StartFullCycle")!;
        await Until(() => vm.Status == "Testing");
        vm.G0FirmwarePath = other;
        EmitReport(vm);
        await Until(() => Field(vm, "_cycleState").GetValue(vm)!.ToString() == "WaitingSerial");
        vm.ScannedSerial = "D1234567";
        await Until(() => firmware.ProductionWrites > 0 || !vm.IsBusy);
        Check(firmware.ProductionWrites == (inLibrary ? 1 : 0), "Wrong flash decision: " + vm.Log);
        if (!inLibrary)
            Check(vm.Status == "Firmware error" && vm.Log.Contains("немає в бібліотеці"), "The reason is not explained: " + vm.Log);
        await vm.StopAll();
        await run;
        await vm.ShutdownAsync();
    }

    private static async Task TestSerialFieldLock()
    {
        foreach (var (serial, enabled) in new[] { ("", true), ("D123", true), ("X1234567", true), ("D1234567", false) })
        {
            var (vm, _, _, _) = ViewModel();
            Set(vm, "_workMode", Enum.Parse(Field(vm, "_workMode").FieldType, "Production"));
            vm.ScannedSerial = serial;
            Task run = (Task)Invoke(vm, "StartFullCycle")!;
            await Until(() => vm.Status == "Testing");
            Check(vm.IsSerialInputEnabled == enabled, $"Wrong serial field state during the test for '{serial}'");
            await vm.StopAll();
            await run;
            await vm.ShutdownAsync();
        }
    }

    private static async Task TestStartDuringVerification()
    {
        var (vm, _, _, _) = ViewModel();
        ((CurrentUser)Field(vm, "_currentUser").GetValue(vm)!).IsOffline = false;
        string checksum = FirmwareLibraryGuard.ComputeChecksum(vm.FirmwarePath);
        int loads = 0;
        using var gate = new SemaphoreSlim(0);
        // Own cache path: the real library copy of this PC must stay untouched.
        Set(vm, "_firmwareLibraryGuard", new FirmwareLibraryGuard(() =>
        {
            Interlocked.Increment(ref loads);
            gate.Wait(TimeSpan.FromSeconds(10));
            return [new FirmwareLibraryEntry(1, "fw", "production.hex", checksum)];
        }, Path.Combine(TestRoot, Guid.NewGuid() + ".json")));

        Task<bool> Verify() => (Task<bool>)Invoke(vm, "VerifyFirmwareInLibrary", "test", new[] { vm.FirmwarePath })!;

        // Stop during the verification cancels the start.
        Task<bool> stopped = Verify();
        await Until(() => Volatile.Read(ref loads) == 1);
        Check(vm.IsBusy && !vm.SingleFlashCommand.CanExecute(null) && !vm.FlashCommand.CanExecute(null) &&
              !vm.ReflashCommand.CanExecute(null), "Start commands stayed enabled during the verification");
        await vm.StopAll();
        gate.Release();
        Check(!await stopped && !vm.IsBusy && vm.Status == "Stopped",
            "Stop during the verification did not cancel the start");

        // A second start during the verification is refused, the first one goes on.
        Task<bool> first = Verify();
        await Until(() => Volatile.Read(ref loads) == 2);
        Check(!await Verify(), "A second start was accepted during the verification");
        gate.Release();
        Check(await first && loads == 2 && !vm.IsBusy, "The first start was lost");
        await vm.ShutdownAsync();
    }

    private static async Task TestTrialFlashWithoutLibrary(bool reflash)
    {
        var (vm, firmware, _, path) = ViewModel();
        ((CurrentUser)Field(vm, "_currentUser").GetValue(vm)!).IsOffline = false;
        int loads = 0;
        Set(vm, "_firmwareLibraryGuard", new FirmwareLibraryGuard(() =>
        {
            Interlocked.Increment(ref loads);
            return [];
        }, Path.Combine(TestRoot, Guid.NewGuid() + ".json")));
        // Left over from an earlier production run with another file.
        ((Dictionary<string, string>)Field(vm, "_verifiedFirmware").GetValue(vm)!)[Path.Combine(TestRoot, "old.hex")] = "00";

        (reflash ? vm.ReflashTestFirmwareCommand : vm.SingleFlashCommand).Execute(null);
        if (!reflash)
        {
            await Until(() => vm.Status == "Testing");
            EmitReport(vm);
        }
        await Until(() => firmware.ProductionWrites > 0 || !vm.IsBusy);
        Check(firmware.ProductionWrites == 1 && loads == 0, "A trial firmware was checked or not flashed: " + vm.Log);
        await vm.StopAll();
        Check(Sql(path, "SELECT COUNT(*) FROM pending_device_registrations") == 0, "A trial flash was registered");
        await vm.ShutdownAsync();
    }

    private static async Task TestSyncRejectionWarning()
    {
        var (db, _) = Database();
        db.AddPendingDeviceRegistration("1", "", "D7654321", "DEF", "STM32G0", "fw", "PRODUCTION");
        HttpStatusCode status = HttpStatusCode.UnprocessableEntity;
        var vm = new MainViewModel(
            new ApiService("http://test.invalid/", new StatusHandler(_ => status)),
            db, new CurrentUser { Id = "1", Username = "test" }, new FakeFirmware(), new FakeSerial());
        Check(vm.SyncRejectionText == "", "Warning before any sync");
        Invoke(vm, "ScheduleBackgroundSync");
        await Until(() => vm.SyncRejectionText != "");
        Check(vm.SyncRejectionText.Contains("D7654321") && vm.SyncRejectionText.Contains("HTTP 422"),
            "Warning does not name the board and the reason: " + vm.SyncRejectionText);

        status = HttpStatusCode.OK;
        Invoke(vm, "ScheduleBackgroundSync");
        await Until(() => vm.SyncRejectionText == "");
        await Until(() => !(bool)Field(vm, "_backgroundSyncRunning").GetValue(vm)!);
        await vm.ShutdownAsync();
    }

    private sealed class StatusHandler(Func<HttpRequestMessage, HttpStatusCode> status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(status(request))
            {
                Content = new StringContent("{\"status\":422,\"message\":\"Firmware is not in the library\"}")
            });
    }

    private static FieldInfo Field(object target, string name) => target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static void Set(object target, string name, object value) => Field(target, name).SetValue(target, value);
    private static object? Invoke(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);

    private sealed class Handler(Func<HttpRequestMessage, Task> onRequest, Func<HttpRequestMessage, string>? body = null) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await onRequest(request);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body?.Invoke(request) ?? "{}") };
        }
    }

    private sealed class FakeSerial : SerialService
    {
        public List<string> Commands { get; } = [];
        public override bool IsOpen => true;
        public override void Send(string command) => Commands.Add(command);
        public override void Open(string portName, int baud = 115200) { }
        public override void ClearBuffers() { }
        public override void Close() { }
    }

    private sealed class FakeFirmware : FirmwareService
    {
        public int ConnectionCalls, Writes, Unlocks, ProductionWrites, PauseWriteAt;
        public bool PauseProduction;
        public TaskCompletionSource ProductionGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool>? ConnectionGate;
        public TaskCompletionSource<string> WriteGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async Task<bool> CheckConnection()
        {
            ConnectionCalls++;
            return ConnectionGate == null || await ConnectionGate.Task;
        }
        public override Task<bool> CheckBoardPresence() => Task.FromResult(false);
        public override Task<string> GetDeviceType() => Task.FromResult("G0");
        public override Task<RdpUnlockSessionResult> GetDeviceTypeAndUnlockRdp() =>
            Task.FromResult(new RdpUnlockSessionResult("G0", "OK"));
        public override Task<string> UnlockRdp()
        {
            Unlocks++;
            return Task.FromResult("OK");
        }
        public override async Task<string> WriteFirmware(string firmwarePath, bool resetAfterWrite)
        {
            Writes++;
            if (Writes == PauseWriteAt) await WriteGate.Task;
            RunCancellationToken.ThrowIfCancellationRequested();
            return "OK";
        }
        public override async Task<string> FlashProductionFirmware(string firmwarePath)
        {
            ProductionWrites++;
            if (PauseProduction) await ProductionGate.Task;
            RunCancellationToken.ThrowIfCancellationRequested();
            return "OK";
        }
        public override async Task<ProductionFlashSessionResult> FlashProductionFirmwareSession(string firmwarePath, Func<string, string> validateDeviceType)
        {
            string error = validateDeviceType("G0");
            if (error.Length > 0)
                return new ProductionFlashSessionResult("G0", error);
            await FlashProductionFirmware(firmwarePath);
            return new ProductionFlashSessionResult("G0", "OK");
        }
    }
}
