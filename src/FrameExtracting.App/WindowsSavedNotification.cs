using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Microsoft.Toolkit.Uwp.Notifications;

namespace FrameExtracting.App;

internal static class WindowsSavedNotification
{
    private const string OpenFolderArgument = "openFolder";

    public static bool RegisterActivation()
    {
        bool activated = false;
        try
        {
            activated = ToastNotificationManagerCompat.WasCurrentProcessToastActivated();
            var finished = activated ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            ToastNotificationManagerCompat.OnActivated += args =>
            {
                try
                {
                    var arguments = ToastArguments.Parse(args.Argument);
                    if (arguments.TryGetValue(OpenFolderArgument, out var folder) &&
                        Path.IsPathFullyQualified(folder) && Directory.Exists(folder))
                    {
                        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
                        using var process = Process.Start(new ProcessStartInfo(explorer) { ArgumentList = { folder } });
                    }
                }
                catch (Exception error)
                {
                    Trace.WriteLine(error);
                }
                finally
                {
                    finished?.TrySetResult();
                }
            };
            finished?.Task.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
        }

        return activated;
    }

    // A notification with no Open folder button.
    public static void ShowMessage(string title, string details)
    {
        try
        {
            new ToastContentBuilder().AddText(title).AddText(details).Show();
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
        }
    }

    public static void Show(string title, string details, string? folder = null)
    {
        try
        {
            var toast = new ToastContentBuilder().AddText(title).AddText(details);
            folder ??= Path.GetDirectoryName(details);
            if (folder is not null)
            {
                toast.AddButton(new ToastButton().SetContent("Open folder").AddArgument(OpenFolderArgument, folder));
            }

            toast.Show();
        }
        catch (Exception error)
        {
            Trace.WriteLine(error);
        }
    }
}
