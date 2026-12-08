using FCatFlasher.Services;
using FCatFlasher.Models;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;

namespace FCatFlasher
{
    /// <summary>
    /// Вибір отриманої задачі на перепрошивку. Оператор бачить задачу, ТТН, коментар і вигляд
    /// корпусу; прошивки й тип плати беруться з виробу без його участі.
    /// </summary>
    public partial class OrderIdWindow : Window
    {
        private readonly Func<string, byte[]?>? _caseViewLoader;
        private readonly Func<string, string>? _absoluteUrl;
        private string _caseViewUrl = string.Empty;

        internal OrderIdWindow(
            IReadOnlyList<ReworkOrderInfo> orders,
            string orderId = "",
            string firmwareName = "",
            Func<string, byte[]?>? caseViewLoader = null,
            Func<string, string>? absoluteUrl = null)
        {
            InitializeComponent();
            _caseViewLoader = caseViewLoader;
            _absoluteUrl = absoluteUrl;
            OrderComboBox.ItemsSource = orders;
            OrderComboBox.SelectedItem = orders.FirstOrDefault(order =>
                    order.RegistrationOrderId == orderId || order.OrderId == orderId)
                ?? orders.FirstOrDefault();

            OrderComboBox.Focus();
        }

        public long TaskId { get; private set; }
        public long? BoxId { get; private set; }
        public string OrderId { get; private set; } = string.Empty;
        public string FirmwareName { get; private set; } = string.Empty;
        public string ProductName { get; private set; } = string.Empty;
        public int Quantity { get; private set; }
        public string C0FirmwareName { get; private set; } = string.Empty;
        public string G0FirmwareName { get; private set; } = string.Empty;
        public long? C0FirmwareId { get; private set; }
        public long? G0FirmwareId { get; private set; }
        public BoardType BoardType { get; private set; } = BoardType.Fcat;

        private void OrderComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            ErrorTextBlock.Text = string.Empty;
            if (OrderComboBox.SelectedItem is not ReworkOrderInfo order)
            {
                TaskText.Text = string.Empty;
                TrackingText.Text = string.Empty;
                ProductText.Text = string.Empty;
                CommentPanel.Visibility = Visibility.Collapsed;
                ShowCaseView(string.Empty);
                return;
            }

            TaskText.Text = order.BoxId.HasValue && order.BoxId != order.TaskId
                ? $"#{order.TaskId} (коробка {order.BoxId})"
                : $"#{order.TaskId}";
            TrackingText.Text = string.IsNullOrWhiteSpace(order.TrackingNumber)
                ? $"немає (заявка {order.OrderId})"
                : order.TrackingNumber;
            ProductText.Text = order.Quantity > 0
                ? $"{order.ProductName} · {order.Quantity} шт."
                : order.ProductName;

            CommentText.Text = order.Comment;
            CommentPanel.Visibility = string.IsNullOrWhiteSpace(order.Comment)
                ? Visibility.Collapsed
                : Visibility.Visible;

            ShowCaseView(order.CaseViewUrl);
        }

        private async void ShowCaseView(string url)
        {
            _caseViewUrl = url;
            CaseViewImage.Source = null;
            CaseViewImage.Visibility = Visibility.Collapsed;
            CaseViewLinkText.Visibility = Visibility.Collapsed;
            if (string.IsNullOrWhiteSpace(url))
            {
                CaseViewPanel.Visibility = Visibility.Collapsed;
                return;
            }

            CaseViewPanel.Visibility = Visibility.Visible;
            CaseViewStatusText.Text = "Завантаження...";
            CaseViewStatusText.Visibility = Visibility.Visible;

            byte[]? data = null;
            if (_caseViewLoader != null)
            {
                Func<string, byte[]?> loader = _caseViewLoader;
                data = await Task.Run(() => loader(url));
            }
            // Another task was selected while this one was loading.
            if (_caseViewUrl != url)
                return;

            BitmapImage? image = Decode(data);
            if (image != null)
            {
                CaseViewImage.Source = image;
                CaseViewImage.Visibility = Visibility.Visible;
                CaseViewStatusText.Visibility = Visibility.Collapsed;
                return;
            }

            // Not a picture (PDF, drawing) or not loaded: the operator can still open it.
            CaseViewStatusText.Text = data == null ? "Не вдалося завантажити фото корпусу." : string.Empty;
            CaseViewStatusText.Visibility = data == null ? Visibility.Visible : Visibility.Collapsed;
            CaseViewLinkText.Visibility = _absoluteUrl != null ? Visibility.Visible : Visibility.Collapsed;
        }

        private static BitmapImage? Decode(byte[]? data)
        {
            if (data == null || data.Length == 0)
                return null;
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = new MemoryStream(data);
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex) when (ex is NotSupportedException or FileFormatException or IOException or InvalidOperationException)
            {
                return null;
            }
        }

        private void CaseViewLink_Click(object sender, RoutedEventArgs e)
        {
            if (_absoluteUrl == null || string.IsNullOrWhiteSpace(_caseViewUrl))
                return;
            try
            {
                Process.Start(new ProcessStartInfo(_absoluteUrl(_caseViewUrl)) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or UriFormatException)
            {
                ErrorTextBlock.Text = "Не вдалося відкрити файл корпусу: " + ex.Message;
            }
        }

        private void OkButton_Click(object sender, RoutedEventArgs e)
        {
            if (OrderComboBox.SelectedItem is not ReworkOrderInfo order)
            {
                ErrorTextBlock.Text = "Оберіть задачу на перепрошивку.";
                OrderComboBox.Focus();
                return;
            }

            TaskId = order.TaskId;
            BoxId = order.BoxId;
            OrderId = order.RegistrationOrderId;
            ProductName = order.ProductName;
            Quantity = order.Quantity;
            FirmwareName = order.FirmwareName;
            C0FirmwareName = order.C0FirmwareName;
            G0FirmwareName = order.G0FirmwareName;
            C0FirmwareId = order.C0FirmwareId;
            G0FirmwareId = order.G0FirmwareId;
            BoardType = order.BoardType;
            DialogResult = true;
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;
    }
}
