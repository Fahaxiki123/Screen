using System.ComponentModel;
using System.Windows;
using System.Windows.Input;

namespace Screen.App;

public partial class UpdateDialog : Window
{
    private readonly UpdateDialogViewModel _viewModel;

    internal UpdateDialog(UpdateDialogViewModel viewModel)
    {
        _viewModel = viewModel;
        InitializeComponent();
        DesktopWindowChrome.Attach(this);
        DataContext = viewModel;
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    private void OnLoaded(object sender, RoutedEventArgs e) =>
        _ = _viewModel.InitializeAsync();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        _viewModel.CancelActiveOperation();
        _viewModel.Dispose();
    }

    private void DragTitleBar(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
