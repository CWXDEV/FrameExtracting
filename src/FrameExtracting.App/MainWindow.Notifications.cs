using Avalonia.Interactivity;

namespace FrameExtracting.App;

public partial class MainWindow
{
    private NotificationOverlay? _notificationOverlay;

    private void Notify(string title, string details, string? folder = null,
        NotificationKind kind = NotificationKind.Saved)
    {
        if (_closing)
        {
            return;
        }

        if (ShowNotificationsToggle.IsChecked == true)
        {
            _notificationOverlay ??= new NotificationOverlay();
            _notificationOverlay.ShowNotification(title, details, folder, kind, SelectedNotificationPosition);
        }

        if (NotificationSoundToggle.IsChecked == true)
        {
            NotificationSound.Play(kind);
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
