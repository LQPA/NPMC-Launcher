using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NPMC.Launcher.Infrastructure.Accounts;

namespace NPMC.Launcher.App;

public partial class OfflineNoticeWindow : Window
{
    public OfflineNoticeWindow() => InitializeComponent();

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnOpenStore(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(OfflineNotice.StoreUrl) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            BrowserFallback.IsVisible = true;
        }
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(OfflineNoticeChoice.Cancel);
    private void OnContinue(object? sender, RoutedEventArgs e) =>
        Close(SuppressReminder.IsChecked == true
            ? OfflineNoticeChoice.ContinueAndSuppress
            : OfflineNoticeChoice.ContinueOnce);
}
