using System.Globalization;
using System.Windows;
using FCatFlasher.Models;

namespace FCatFlasher
{
/// <summary>
/// Діалог введення виробничої назви прошивки та кількості у коробці.
/// </summary>
    public partial class ProductionStartWindow : Window
    {
        public BoardType BoardType => BoardTypeComboBox.SelectedIndex == 1 ? BoardType.Fcat2 : BoardType.Fcat;
        public void SetBoardType(BoardType type) => BoardTypeComboBox.SelectedIndex = type == BoardType.Fcat2 ? 1 : 0;
        public ProductionStartWindow(string firmwareName = "", int boxQuantity = 0)
            : this(firmwareName, boxQuantity, 0, 0)
        {
        }

        public ProductionStartWindow(
            string firmwareName,
            int boxQuantity,
            int currentBoxNumber,
            int currentBoxCount)
        {
            InitializeComponent();

            FirmwareNameTextBox.Text = firmwareName;
            BoxQuantityTextBox.Text = boxQuantity > 0
                ? boxQuantity.ToString(CultureInfo.InvariantCulture)
                : string.Empty;

            if (currentBoxCount > 0)
            {
                ExistingBoxTextBlock.Text =
                    $"Є незавершена коробка №{currentBoxNumber}: {currentBoxCount} шт.";
                ExistingBoxPanel.Visibility = Visibility.Visible;
            }

            FirmwareNameTextBox.SelectAll();
            FirmwareNameTextBox.Focus();
        }

        /// <summary>
        /// Fills the dialog from the task taken on the site: name, quantity and board type are
        /// the task's and cannot be changed; with two firmware files the flasher picks the MCU.
        /// </summary>
        public void UseTask(string taskText, IReadOnlyList<string> firmwareFiles, BoardType? boardType)
        {
            TaskTextBlock.Text = taskText;
            TaskPanel.Visibility = Visibility.Visible;
            FirmwareNameTextBox.IsReadOnly = true;
            BoxQuantityTextBox.IsReadOnly = true;
            if (boardType.HasValue)
            {
                SetBoardType(boardType.Value);
                BoardTypeComboBox.IsEnabled = false;
            }

            TaskFirmwareComboBox.ItemsSource = firmwareFiles;
            TaskFirmwareComboBox.SelectedIndex = firmwareFiles.Count > 0 ? 0 : -1;
            TaskFirmwarePanel.Visibility = firmwareFiles.Count > 1
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>Index of the firmware file chosen for the task (0 when there is one).</summary>
        public int TaskFirmwareIndex { get; private set; }

        public string FirmwareName { get; private set; } = string.Empty;

        public int BoxQuantity { get; private set; }

        public ProductionBoxStartMode StartMode { get; private set; }
            = ProductionBoxStartMode.ContinueExisting;

/// <summary>
/// Валідує стартові параметри виробництва і закриває діалог при успіху.
/// </summary>
        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            string firmwareName = FirmwareNameTextBox.Text.Trim();

            if (string.IsNullOrWhiteSpace(firmwareName))
            {
                ErrorTextBlock.Text = "Введіть назву прошивки.";
                FirmwareNameTextBox.Focus();
                return;
            }

            if (!int.TryParse(BoxQuantityTextBox.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int boxQuantity) ||
                boxQuantity <= 0)
            {
                ErrorTextBlock.Text = "Введіть кількість в коробці.";
                BoxQuantityTextBox.Focus();
                return;
            }

            FirmwareName = firmwareName;
            BoxQuantity = boxQuantity;
            TaskFirmwareIndex = Math.Max(0, TaskFirmwareComboBox.SelectedIndex);
            StartMode = StartNewBoxRadioButton.IsChecked == true
                ? ProductionBoxStartMode.StartNew
                : ProductionBoxStartMode.ContinueExisting;
            DialogResult = true;
        }

/// <summary>
/// Закриває діалог без старту виробництва.
/// </summary>
        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }

    public enum ProductionBoxStartMode
    {
        ContinueExisting,
        StartNew
    }
}
