using System.IO;
using System.Text;

using FCatFlasher.Helpers;
using FCatFlasher.Models;

namespace FCatFlasher.Services
{
/// <summary>
/// Вибирає тестові прошивки і делегує запис у FirmwareService.
/// </summary>
    internal class TestFirmwareService(FirmwareService firmwareService)
    {
        private const string DefaultTestFirmwareDirectory = @"D:\";
        private const string G0TestFirmwareFileName = "test.hex";
        private const string C0TestFirmwareFileName = "c011_factory_test_02_03_2026.hex";
        private const string C0NoAccelTestFirmwareFileName = "c011_factory_no_accel_plus_crc.hex";
        public string TestFirmwareDirectory { get; set; } = DefaultTestFirmwareDirectory;
        public bool UseNoAccelC0TestFirmware { get; set; }
        public BoardType BoardType { get; set; } = BoardType.Fcat;

/// <summary>
/// Автоматично визначає MCU і заливає відповідну тестову прошивку.
/// </summary>
        public async Task<string> FlashAutoTestFirmware()
        {
            string device = await firmwareService.GetDeviceType();

            return await FlashTestFirmwareForDevice(device);
        }

/// <summary>
/// Визначає MCU, знімає RDP і прошиває тестову прошивку в одному сценарії.
/// </summary>
        public async Task<(string DeviceType, string Output)> FlashAutoTestFirmwareWithUnlockSession()
        {
            var output = new StringBuilder();

            FirmwareService.RdpUnlockSessionResult unlockResult =
                await firmwareService.GetDeviceTypeAndUnlockRdp();

            output.AppendLine(unlockResult.Output);

            if (FirmwareResult.IsFailure(unlockResult.Output))
                return (unlockResult.DeviceType, output.ToString());

            string firmwarePath;

            if (unlockResult.DeviceType == "G0")
                firmwarePath = GetTestFirmwarePath(BoardType == BoardType.Fcat2 ? "fcat2_accel_c011_factory_test_20_03_2026.hex" : G0TestFirmwareFileName);
            else if (unlockResult.DeviceType == "C0")
                firmwarePath = BoardType == BoardType.Fcat2
                    ? GetTestFirmwarePath("fcat2_accel_c011_factory_test_20_03_2026.hex")
                    : GetTestFirmwarePath(UseNoAccelC0TestFirmware
                    ? C0NoAccelTestFirmwareFileName
                    : C0TestFirmwareFileName);
            else
            {
                output.AppendLine("ERROR: Unknown MCU");
                return (unlockResult.DeviceType, output.ToString());
            }

            output.AppendLine($"=== FLASH TEST FIRMWARE: {firmwarePath} ===");

            if (!File.Exists(firmwarePath))
            {
                output.AppendLine($"ERROR: Test firmware not found: {firmwarePath}");
                return (unlockResult.DeviceType, output.ToString());
            }

            output.AppendLine(await firmwareService.WriteFirmware(firmwarePath, resetAfterWrite: true));

            return (unlockResult.DeviceType, output.ToString());
        }

/// <summary>
/// Прошиває тестовий HEX для явно заданого типу MCU.
/// </summary>
        public async Task<string> FlashTestFirmwareForDevice(string device)
        {
            var output = new StringBuilder();

            output.AppendLine("=== UNLOCK RDP 0xAA ===");
            string unlockResult = await firmwareService.UnlockRdp();
            output.AppendLine(unlockResult);

            if (FirmwareResult.IsFailure(unlockResult))
                return output.ToString();

            output.AppendLine($"MCU: {device}");

            string firmwarePath;

            if (device == "G0")
                firmwarePath = GetTestFirmwarePath(BoardType == BoardType.Fcat2 ? "fcat2_accel_c011_factory_test_20_03_2026.hex" : G0TestFirmwareFileName);
            else if (device == "C0")
                firmwarePath = BoardType == BoardType.Fcat2
                    ? GetTestFirmwarePath("fcat2_accel_c011_factory_test_20_03_2026.hex")
                    : GetTestFirmwarePath(UseNoAccelC0TestFirmware
                    ? C0NoAccelTestFirmwareFileName
                    : C0TestFirmwareFileName);
            else
            {
                output.AppendLine("ERROR: Unknown MCU");
                return output.ToString();
            }

            output.AppendLine($"=== FLASH TEST FIRMWARE: {firmwarePath} ===");

            if (!File.Exists(firmwarePath))
            {
                output.AppendLine($"ERROR: Test firmware not found: {firmwarePath}");
                return output.ToString();
            }

            output.AppendLine(await firmwareService.WriteFirmware(firmwarePath, resetAfterWrite: true));

            return output.ToString();
        }

/// <summary>
/// Формує повний шлях до тестової прошивки у налаштованій папці.
/// </summary>
        private string GetTestFirmwarePath(string fileName)
        {
            string directory = string.IsNullOrWhiteSpace(TestFirmwareDirectory)
                ? DefaultTestFirmwareDirectory
                : TestFirmwareDirectory;

            return Path.Combine(directory, fileName);
        }
    }
}
