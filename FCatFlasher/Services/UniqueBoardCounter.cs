namespace FCatFlasher.Services
{
/// <summary>
/// Рахує унікальні плати в межах поточного запуску режиму.
/// Звичайна плата унікальна за серійником і MCU; плата із серійником-заглушкою
/// D111111 — лише за MCU. Заглушка без MCU рахується щоразу: відрізнити плати нема чим.
/// </summary>
    internal class UniqueBoardCounter
    {
        internal const string MissingSerialPlaceholder = "D111111";
        private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);
        private int _unidentifiedCount;

        public int Count => _keys.Count + _unidentifiedCount;

/// <summary>
/// Очищає набір уже врахованих плат.
/// </summary>
        public void Reset()
        {
            _keys.Clear();
            _unidentifiedCount = 0;
        }

        public bool Register(string serial, string mcuId)
        {
            if (string.IsNullOrWhiteSpace(serial))
                return false;

            string normalizedSerial = serial.Trim();
            string normalizedMcuId = mcuId?.Trim() ?? string.Empty;

            if (IsMissingSerial(normalizedSerial))
            {
                if (normalizedMcuId.Length == 0)
                {
                    _unidentifiedCount++;
                    return true;
                }

                return _keys.Add($"MCU\u001F{normalizedMcuId}");
            }

            return _keys.Add($"SN\u001F{normalizedSerial}\u001F{normalizedMcuId}");
        }

        public static bool IsMissingSerial(string? serial)
        {
            return serial != null
                && serial.Trim().Equals(MissingSerialPlaceholder, StringComparison.OrdinalIgnoreCase);
        }
    }
}
