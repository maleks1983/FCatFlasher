using System.IO;

namespace FCatFlasher.Services;

internal static class FirmwareCompatibility
{
    // Legacy HEX files have no trusted target metadata; enforce the existing C0 filename convention.
    public static string Validate(string deviceType, string firmwarePath)
    {
        if (deviceType is not ("C0" or "G0"))
            return $"ERROR: MCU not detected: {deviceType}\n";
        if (!File.Exists(firmwarePath))
            return $"ERROR: Firmware not found: {firmwarePath}\n";

        string fileName = Path.GetFileName(firmwarePath);
        bool markedC0 = fileName.Contains("c0", StringComparison.OrdinalIgnoreCase);
        bool markedFcat2 = fileName.StartsWith("fcat2_", StringComparison.OrdinalIgnoreCase);
        if (deviceType == "C0" && !markedC0)
        {
            if (!markedFcat2)
                return $"ERROR: C0 firmware filename must contain c0 or start with fcat2_: {firmwarePath}\n";
        }
        if (deviceType == "G0" && markedC0)
            return $"ERROR: C0 firmware cannot be written to G0: {firmwarePath}\n";
        return string.Empty;
    }

    public static string ValidateBoard(string boardType, string firmwarePath)
    {
        if (string.IsNullOrWhiteSpace(firmwarePath) || !File.Exists(firmwarePath))
            return $"ERROR: Firmware not found: {firmwarePath}\n";
        if (!boardType.Equals("FCAT2", StringComparison.OrdinalIgnoreCase))
            return string.Empty;
        string fileName = Path.GetFileName(firmwarePath);
        const string prefix = "fcat2_";
        if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !fileName.EndsWith(".hex", StringComparison.OrdinalIgnoreCase))
            return $"ERROR: {boardType} firmware filename must start with {prefix} and end with .hex: {firmwarePath}\n";
        return string.Empty;
    }
}
