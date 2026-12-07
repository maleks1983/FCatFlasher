namespace FCatFlasher.Models;

/// <summary>Виробнича плата з локальної бази цього ПК.</summary>
public sealed record ProductionBoard(string SerialNumber, string McuId, string FirmwareName, DateTime CreatedAt);

/// <summary>
/// Коробка, в якій стару плату замінено новою.
/// CurrentBoxUserId - власник незавершеної коробки; null для завершеної.
/// </summary>
public sealed record ReplacedBox(int BoxNumber, string? CurrentBoxUserId, bool IsSynced, string SerialNumbersText);
