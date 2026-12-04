using FCatFlasher.Models;
using System.Windows;

namespace FCatFlasher;

public partial class BoardTypeWindow : Window
{
    public BoardType SelectedBoardType => BoardCombo.SelectedIndex == 1 ? BoardType.Fcat2 : BoardType.Fcat;
    public BoardTypeWindow(BoardType current)
    {
        InitializeComponent();
        BoardCombo.SelectedIndex = current == BoardType.Fcat2 ? 1 : 0;
    }
    private void Ok_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
