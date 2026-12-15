using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Threading;
using Material.Icons;
using Material.Icons.Avalonia;
using VRCVideoCacher.Utils;
using VRCVideoCacher.ViewModels;

namespace VRCVideoCacher.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
#if DEBUG
        InitializeDebugPage();
#endif
        Opened += OnWindowOpened;
        Dispatcher.UIThread.UnhandledException += OnUnhandledException;
    }

#if DEBUG
    private void InitializeDebugPage()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("26, *")
        };

        var icon = new MaterialIcon
        {
            Kind = MaterialIconKind.BugOutline,
            Width = 19,
            Height = 19,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        Grid.SetColumn(icon, 0);

        var label = new TextBlock
        {
            Text = "Debug",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0)
        };
        Grid.SetColumn(label, 1);

        grid.Children.Add(icon);
        grid.Children.Add(label);

        var button = new Button
        {
            Content = grid
        };
        button.Bind(Button.CommandProperty, new Binding("NavigateToDebugCommand"));
        button.Classes.Add("nav-button");
        NavItemsPanel.Children.Add(button);

        ContentHost.DataTemplates.Add(new FuncDataTemplate<DebugViewModel>((_, _) => new DebugView()));
    }
#endif

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (e.Exception is { } ex)
            LoggerUtils.LogUnhandledException(ex, "Unhandled UI thread exception");
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        // Only run once
        Opened -= OnWindowOpened;

        // Delay slightly to let the main window fully render
        await Task.Delay(500);
        Program.InitializeUIBackend();
        await Program.CookiesReady;

        await TryShowCookieSetup();
    }

    private async void OnWindowReopened(object? sender, EventArgs e)
    {
        Opened -= OnWindowReopened;
        await TryShowCookieSetup();
    }

    private async Task TryShowCookieSetup()
    {
        await Program.CookiesReady;
        // Delay slightly to let the main window fully render
        await Task.Delay(500);

        var config = ConfigManager.Instance.Config;
        if (!config.YtdlpUseCookies ||
            config.CookieSetupCompleted ||
            Program.IsCookiesEnabledAndValid())
            return;

        // A hidden window can't own a dialog, wait until it's shown from the tray
        if (!IsVisible)
        {
            Opened += OnWindowReopened;
            return;
        }

        await ShowCookieSetupDialog();
    }

    private async Task ShowCookieSetupDialog()
    {
        var viewModel = new CookieSetupViewModel();
        var window = new CookieSetupWindow
        {
            DataContext = viewModel
        };

        viewModel.RequestClose += () => window.Close();

        await window.ShowDialog(this);
    }
}