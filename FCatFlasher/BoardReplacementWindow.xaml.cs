using FCatFlasher.Models;
using FCatFlasher.Services;
using System.Windows;
using System.Windows.Controls;

namespace FCatFlasher
{
    /// <summary>
    /// "Заміна плати": оператор знаходить стару плату (за серійником або MCU) і вводить
    /// серійник нової; якщо замінено лише MCU, серійник залишається старим.
    /// </summary>
    public partial class BoardReplacementWindow : Window
    {
        private const string NotSearchedText = "Плату ще не знайдено.";

        private readonly LocalDatabaseService _database;
        private readonly Func<string, bool> _isSerialValid;
        private readonly Func<string, string> _normalizeSerial;
        private readonly string _serialFormat;

        internal BoardReplacementWindow(LocalDatabaseService database, Func<string, bool> isSerialValid,
            Func<string, string> normalizeSerial, string serialFormat, string firmwareFileName)
        {
            InitializeComponent();
            _database = database;
            _isSerialValid = isSerialValid;
            _normalizeSerial = normalizeSerial;
            _serialFormat = serialFormat;
            SearchResultTextBlock.Text = NotSearchedText;
            FirmwareTextBlock.Text = $"Нову плату буде прошито файлом: {firmwareFileName}";
            Loaded += (_, _) => OldSerialTextBox.Focus();
        }

        internal string OldSerial { get; private set; } = string.Empty;
        internal string NewSerial => _normalizeSerial(NewSerialTextBox.Text);

        // The found board must match the text: after an edit the operator searches again.
        private void OldSerialTextBox_TextChanged(object sender, TextChangedEventArgs e)
            => SelectBoard(string.Empty, NotSearchedText);

        private void Search_Click(object sender, RoutedEventArgs e)
        {
            string serial = _normalizeSerial(OldSerialTextBox.Text);
            ProductionBoard? board = _database.FindProductionBoard(serial);
            if (board != null)
            {
                SelectBoard(board.SerialNumber,
                    $"Знайдено: {board.SerialNumber}\nMCU: {board.McuId}\n" +
                    $"Продукт: {board.FirmwareName}\nДата прошивки: {board.CreatedAt:dd.MM.yyyy HH:mm}\n" +
                    DescribeBox(board.SerialNumber));
                return;
            }

            if (_isSerialValid(serial))
            {
                // Flashed on another PC: the server record is still replaced by the old serial.
                SelectBoard(serial,
                    $"Плату {serial} не знайдено в базі цього ПК (можливо, її прошивали на іншому стенді).\n" +
                    "Заміну буде записано на сервер за старим серійним номером.\n" + DescribeBox(serial));
                return;
            }

            SelectBoard(string.Empty,
                $"Плату {serial} не знайдено в локальній базі. Для плати з іншого ПК " +
                $"введіть серійний номер плати ({_serialFormat}), а не MCU.");
        }

        private string DescribeBox(string serial)
        {
            int? boxNumber = _database.FindBoxNumberOfSerial(serial);
            return boxNumber == null ? "Коробка: на цьому ПК немає" : $"Коробка: № {boxNumber}";
        }

        private void SelectBoard(string oldSerial, string description)
        {
            bool found = oldSerial.Length > 0;
            OldSerial = oldSerial;
            SearchResultTextBlock.Text = description;
            NewSerialTextBox.Text = oldSerial;
            NewSerialPanel.IsEnabled = found;
            StartTestButton.IsEnabled = found;
            // Enter (also sent by the scanner) searches first, then starts.
            SearchButton.IsDefault = !found;
            StartTestButton.IsDefault = found;
            if (!found)
                return;

            NewSerialTextBox.Focus();
            NewSerialTextBox.SelectAll();
        }

        private void StartTest_Click(object sender, RoutedEventArgs e)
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
            string newSerial = NewSerial;
            if (OldSerial.Length == 0)
                return "Спочатку знайдіть плату, яку потрібно замінити.";
            if (!_isSerialValid(newSerial))
                return $"Серійний номер має бути у форматі {_serialFormat}.";
            if (string.Equals(OldSerial, newSerial, StringComparison.OrdinalIgnoreCase))
                return null;

            // The server refuses such a replacement too.
            int? boxNumber = _database.FindBoxNumberOfSerial(newSerial);
            if (boxNumber != null)
                return $"Плата {newSerial} вже записана в коробку № {boxNumber}.";
            return string.Equals(_database.FindProductionBoard(newSerial)?.SerialNumber, newSerial,
                StringComparison.OrdinalIgnoreCase)
                ? $"Плату {newSerial} вже зареєстровано."
                : null;
        }
    }
}
