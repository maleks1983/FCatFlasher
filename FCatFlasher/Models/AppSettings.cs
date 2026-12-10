namespace FCatFlasher.Models
{
/// <summary>
/// Набір користувацьких налаштувань, які зберігаються в settings.json.
/// </summary>
    class AppSettings
    {
        public string SelectedComPort { get; set; } = "";
        public string FirmwarePath { get; set; } = "";
        public string FirmwareName { get; set; } = "";
        public string ReworkFirmwareName { get; set; } = "";
        public int BoxQuantity { get; set; }
        public string G0FirmwarePath { get; set; } = "";
        public string C0FirmwarePath { get; set; } = "";
        public string ReworkOrderId { get; set; } = "";
        public long ReworkTaskId { get; set; }
        public string TestFirmwareDirectory { get; set; } = @"D:\";
        public string ApiBaseUrl { get; set; } = "http://localhost:8080";
        /// <summary>Швидкий RDP 0xBB: прямий запис option bytes, без перепідключення (як у PCBTester).</summary>
        public bool FastRdp { get; set; } = true;
        /// <summary>PWM стенда: SIG (FCAT) / PWM (FCAT2) у звіті має бути в межах ±50. 0 — як раніше (SIG не нуль).</summary>
        public int FixturePwm { get; set; }
        /// <summary>«Отримати із завдань»: production data comes from the task taken on the site.</summary>
        public bool ProductionFromTasks { get; set; }
    }
}
