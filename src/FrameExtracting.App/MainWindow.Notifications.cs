using System;
using Avalonia.Interactivity;

namespace FrameExtracting.App;

public partial class MainWindow
{
    private NotificationOverlay? _notificationOverlay;

    private void Notify(string title, string details, string? folder = null,
        NotificationKind kind = NotificationKind.Saved, Action? open = null)
    {
        if (_closing)
        {
            return;
        }

        if (ShowNotificationsToggle.IsChecked == true)
        {
            _notificationOverlay ??= new NotificationOverlay();
            _notificationOverlay.ShowNotification(title, details, folder, kind, SelectedNotificationPosition, open);
        }

        if (NotificationSoundToggle.IsChecked == true)
        {
            NotificationSound.Play(kind);
        }
    }

    // Shown even with notifications off: the person needs to know the app stopped and why.
    internal void ShowPreviousFailure(string reason)
    {
        var message = $"FrameExtracting stopped last time. {reason}";
        ShowCaptureOptionsStatus($"{message} Details are in {AppLog.FilePath}");
        ShowProblem("FrameExtracting stopped last time", reason);
    }

    internal void ShowUnexpectedError(string reason)
    {
        ShowCaptureOptionsStatus($"Something went wrong, but FrameExtracting kept running. {reason} Details are in {AppLog.FilePath}");
        ShowProblem("Something went wrong", $"{reason} FrameExtracting kept running.");
    }

    private void ShowProblem(string title, string details)
    {
        if (_closing)
        {
            return;
        }

        _notificationOverlay ??= new NotificationOverlay();
        _notificationOverlay.ShowNotification(title, details, AppLog.Folder,
            NotificationKind.Warning, SelectedNotificationPosition);
        if (NotificationSoundToggle.IsChecked == true)
        {
            NotificationSound.Play(NotificationKind.Warning);
        }
    }

    private NotificationPosition SelectedNotificationPosition =>
        NotificationPositionPicker.SelectedIndex is >= 0 and <= 3
            ? (NotificationPosition)NotificationPositionPicker.SelectedIndex
            : NotificationPosition.BottomRight;

    private void CloseNotificationOverlay()
    {
        _notificationOverlay?.Close();
        _notificationOverlay = null;
    }

    private void TestNotificationClick(object? sender, RoutedEventArgs args) =>
        Notify("Replay saved", "This is how saved clips are announced.", _outputFolder);
}
