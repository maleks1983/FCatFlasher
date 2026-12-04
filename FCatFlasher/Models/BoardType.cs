namespace FCatFlasher.Models;

public enum BoardType
{
    Fcat,
    Fcat2
}

public static class BoardTypeExtensions
{
    public static string DisplayName(this BoardType type) => type == BoardType.Fcat2 ? "FCAT2" : "FCAT";
    public static string FirmwarePrefix(this BoardType type) => type == BoardType.Fcat2 ? "fcat2" : "fcat";
    public static int SerialBaudRate(this BoardType type) => type == BoardType.Fcat2 ? 115200 : 115200;
}
