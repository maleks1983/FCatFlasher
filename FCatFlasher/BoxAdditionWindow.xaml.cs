using FCatFlasher.Models;
using FCatFlasher.Services;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace FCatFlasher
{
    /// <summary>
    /// Додає одну плату в уже завершену коробку (наприклад, коробку закрили «Нова коробка»
    /// без однієї плати). Оператор вибирає коробку, файл прошивки коробки і сканує серійний номер.
    /// </summary>
    public partial class BoxAdditionWindow : Window
    {
        private readonly LocalDatabaseService _database;
        private readonly IReadOnlyList<BoxReport> _boxes;
        private readonly string _currentFirmwarePath;
        private readonly Func<string, bool> _isSerialValid;
        private readonly Func<string, string> _normalizeSerial;
        private readonly string _serialFormat;
        private readonly FileDialogService _fileDialogs = new();
        private (string FileName, string Checksum)? _boxFirmware;
        private bool _selectingFromText;

        internal BoxAdditionWindow(LocalDatabaseService database, string currentFirmwarePath,
            Func<string, bool> isSerialValid, Func<string, string> normalizeSerial, string serialFormat,
            int? boxNumber = null)
        {
            InitializeComponent();
            _database = database;
            _currentFirmwarePath = currentFirmwarePath;
            _isSerialValid = isSerialValid;
            _normalizeSerial = normalizeSerial;
            _serialFormat = serialFormat;
            _boxes = database.LoadPendingBoxReports().Take(200).ToList();
            BoxesDataGrid.ItemsSource = _boxes;
            SerialLabel.Text = $"Серійний номер плати ({serialFormat})";
            ShowBox(null);

            Loaded += (_, _) =>
            {
                if (boxNumber != null)
                    BoxNumberTextBox.Text = boxNumber.Value.ToString();
                if (SelectedBox == null)
                    BoxNumberTextBox.Focus();
            };
        }

        internal BoxReport? SelectedBox => BoxesDataGrid.SelectedItem as BoxReport;
        internal string FirmwarePath => FirmwarePathTextBox.Text.Trim();
        internal string Serial => _normalizeSerial(SerialTextBox.Text.Trim());

        private void BoxNumberTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            BoxReport? box = int.TryParse(BoxNumberTextBox.Text.Trim(), out int number)
                ? _boxes.FirstOrDefault(item => item.BoxNumber == number)
                : null;
            _selectingFromText = true;
            BoxesDataGrid.SelectedItem = box;
            if (box != null)
                BoxesDataGrid.ScrollIntoView(box);
            _selectingFromText = false;
            if (box == null)
                ShowBox(null);
        }

        private void BoxesDataGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            BoxReport? box = SelectedBox;
            if (!_selectingFromText && box != null)
                BoxNumberTextBox.Text = box.BoxNumber.ToString();
            ShowBox(box);
        }

        private void ShowBox(BoxReport? box)
        {
            if (box == null)
            {
                _boxFirmware = null;
                BoxInfoTextBlock.Text = _boxes.Count == 0
                    ? "На цьому ПК немає завершених коробок."
                    : "Коробку не вибрано.";
                return;
            }

            _boxFirmware = BoxReportEditor.Expand(box.SerialNumbersText)
                .Select(_database.FindProductionFirmwareOfSerial)
                .FirstOrDefault(item => item != null);

            string text = $"Коробка № {box.BoxNumber} від {box.CreatedAt:dd.MM.yyyy HH:mm}: {box.Quantity} шт.\n" +
                          $"Продукт: {box.FirmwareName}\nДіапазон: {box.SerialNumbersText}\n" +
                          "Файл прошивки: " + (_boxFirmware != null
                              ? _boxFirmware.Value.FileName
                              : "невідомий (оберіть файл вручну)");
            if (box.IsSynced)
                text += "\n\nКоробку вже відправлено на сервер: під час синхронізації сервер оновить " +
                        "її кількість і діапазон.";
            BoxInfoTextBlock.Text = text;
            FirmwarePathTextBox.Text = FindBoxFirmware() ?? string.Empty;
            SerialTextBox.Focus();
        }

        /// <summary>
        /// Файл прошивки коробки: поточний виробничий файл або файл з іменем прошивки коробки
        /// поруч із ним, якщо його контрольна сума збігається.
        /// </summary>
        private string? FindBoxFirmware()
        {
            if (_boxFirmware == null || !File.Exists(_currentFirmwarePath))
                return null;

            var candidates = new List<string> { _currentFirmwarePath };
            string? directory = Path.GetDirectoryName(_currentFirmwarePath);
            if (directory != null)
                candidates.Add(Path.Combine(directory, _boxFirmware.Value.FileName));

            return candidates.Where(File.Exists).FirstOrDefault(MatchesBoxFirmware);
        }

        private bool MatchesBoxFirmware(string path)
        {
            if (_boxFirmware == null)
                return true;

            return _boxFirmware.Value.Checksum.Length > 0
                ? string.Equals(LocalDatabaseService.CalculateFileChecksum(path), _boxFirmware.Value.Checksum,
                    StringComparison.OrdinalIgnoreCase)
                : string.Equals(Path.GetFileName(path), _boxFirmware.Value.FileName,
                    StringComparison.OrdinalIgnoreCase);
        }

        private void BrowseFirmware_Click(object sender, RoutedEventArgs e)
        {
            string? path = _fileDialogs.BrowseFirmwareFile();
            if (path != null)
                FirmwarePathTextBox.Text = path;
        }

        private void Start_Click(object sender, RoutedEventArgs e)
        {
            string? error = Validate();
            if (error != null)
            {
                MessageBox.Show(this, error, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            DialogResult = true;
        }

        private string? Validate()
        {
            BoxReport? box = SelectedBox;
            if (box == null)
                return "Виберіть коробку.";

            if (!File.Exists(FirmwarePath))
                return "Оберіть файл прошивки коробки.";
            if (!MatchesBoxFirmware(FirmwarePath))
                return $"Обраний файл не збігається з прошивкою коробки № {box.BoxNumber} " +
                       $"({_boxFirmware?.FileName}): інша контрольна сума.";

            string serial = Serial;
            if (!_isSerialValid(SerialTextBox.Text.Trim()))
                return $"Серійний номер має бути у форматі {_serialFormat}.";

            BoxReport? existing = _database.LoadPendingBoxReports()
                .FirstOrDefault(report => BoxReportEditor.Contains(report, serial));
            if (existing != null)
                return $"Плата {serial} вже записана в коробку № {existing.BoxNumber}.";

            return null;
        }
    }
}
