using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FrameExtracting.App.Updates;

namespace FrameExtracting.App;

public partial class MainWindow
{
    private PortablePackage? _installedPackage;
    private string _installedVersion = "0.0.0";
    private ReleaseUpdate? _availableUpdate;
    private CancellationTokenSource? _updateOperation;
    private bool _preparingUpdate;

    private void InitializeUpdates(bool checkOnStartup, string? updateStatus)
    {
        if (GitHubUpdates.AssetName is null) return;
        try { _installedPackage = PortablePackage.Installed(); }
        catch (Exception error) when (IsUpdateError(error)) { Trace.WriteLine(error); }
        var assemblyVersion = typeof(MainWindow).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion.Split('+')[0];
        _installedVersion = _installedPackage?.Version ?? assemblyVersion ?? "0.0.0";
        UpdateVersion.Text = $"Version {_installedVersion}";
        UpdatesPanel.IsVisible = true;
        CheckForUpdatesOnStartupBox.IsChecked = checkOnStartup;
        CheckForUpdatesOnStartupBox.IsCheckedChanged += (_, _) =>
        {
            if (!SaveUpdatePreferences()) ShowUpdateMessage("Could not save update settings.");
        };
        Closed += (_, _) => _updateOperation?.Cancel();
        if (updateStatus is not null)
        {
            ShowUpdateMessage(updateStatus);
            // Posted so it runs after the saved collapsed sections are restored.
            Dispatcher.UIThread.Post(() => UpdatesSectionToggle.IsChecked = false);
        }
        else if (checkOnStartup)
        {
            Opened += CheckAfterOpening;
        }
    }

    private void CheckAfterOpening(object? sender, EventArgs args)
    {
        Opened -= CheckAfterOpening;
        Dispatcher.UIThread.Post(() => _ = CheckForUpdateAsync(onStartup: true), DispatcherPriority.Background);
    }

    private bool SaveUpdatePreferences()
    {
        if (_backend is not null) return SaveCapturePreferences();
        var preferences = CapturePreferences.Load(_capturePreferencesPath) with
        {
            CheckForUpdatesOnStartup = CheckForUpdatesOnStartupBox.IsChecked == true
        };
        return preferences.TrySave(_capturePreferencesPath);
    }

    private async void CheckUpdateClick(object? sender, RoutedEventArgs args) => await CheckForUpdateAsync();

    private async Task CheckForUpdateAsync(bool onStartup = false)
    {
        if (_closing || _updateOperation is not null || GitHubUpdates.AssetName is not { } asset) return;
        using var operation = new CancellationTokenSource();
        _updateOperation = operation;
        CheckUpdateButton.IsEnabled = UpdateActions.IsVisible = false;
        ShowUpdateMessage("Checking GitHub for updates…");
        try
        {
            var latest = await GitHubUpdates.CheckAsync(asset, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            _availableUpdate = latest is not null && GitHubUpdates.IsNewer(latest.Version, _installedVersion) ? latest : null;
            var replayNote = _installedPackage is not null && _replayEnabledPreference ? " Restarting clears the current replay buffer." : "";
            ShowUpdateMessage(_availableUpdate is { } update ? $"Version {update.Version} is available.{replayNote}"
                : latest is null ? "No stable release has been published yet." : "You’re up to date.");
            if (_trayIcon is not null)
                _trayIcon.ToolTipText = _availableUpdate is { } available ? $"FrameExtracting · Version {available.Version} available" : "FrameExtracting";
            if (_availableUpdate is not null) UpdatesSectionToggle.IsChecked = false;
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (IsUpdateError(error)) { ShowUpdateMessage("Could not check for updates. " + error.Message); }
        finally
        {
            _updateOperation = null;
            CheckUpdateButton.IsEnabled = true;
            UpdateActions.IsVisible = _availableUpdate is not null;
            UpdateBanner.IsVisible = _availableUpdate is not null && (onStartup || UpdateBanner.IsVisible);
            InstallUpdateButton.IsVisible = _installedPackage is not null;
            DownloadUpdateButton.IsVisible = _installedPackage is null;
            // An open window already shows the banner.
            if (onStartup && _availableUpdate is { } found && (!IsVisible || WindowState == WindowState.Minimized))
                Notify("Update available", $"FrameExtracting {found.Version} is ready to install.", open: ShowFromTray);
        }
    }

    private async void InstallUpdateClick(object? sender, RoutedEventArgs args)
    {
        if (_closing || _updateOperation is not null || _availableUpdate is not { } update || _installedPackage is not { } installed) return;
        if (CaptureWorkPending())
        {
            ShowUpdateMessage("Finish the recording or replay save before updating.");
            return;
        }

        using var operation = new CancellationTokenSource();
        _updateOperation = operation;
        _preparingUpdate = true;
        CheckUpdateButton.IsEnabled = InstallUpdateButton.IsEnabled = false;
        string? work = null;
        try
        {
            ShowUpdateMessage("Downloading update…");
            work = PortableUpdater.CreateWork(PortablePackage.Root);
            await PortableUpdater.PrepareAsync(work, installed, update, new Progress<int>(percent =>
            {
                if (ReferenceEquals(_updateOperation, operation) && !operation.IsCancellationRequested)
                    ShowUpdateMessage(percent < 100 ? $"Downloading update… {percent}%" : "Verifying and preparing the update…");
            }), operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (_closing || CaptureWorkPending()) throw new InvalidOperationException("Finish the recording or replay save before updating.");
            if (!SaveUpdatePreferences()) throw new IOException("Could not save settings before restarting.");
            PortableUpdater.Start(work);
            work = null;
            _preparingUpdate = false;
            _closing = true;
            Close();
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
        catch (Exception error) when (IsUpdateError(error)) { ShowUpdateMessage("Could not install the update. " + error.Message); }
        finally
        {
            if (work is not null) await Task.Run(() => PortableUpdater.RemoveWork(work));
            var close = _preparingUpdate && _closing;
            _preparingUpdate = false;
            _updateOperation = null;
            CheckUpdateButton.IsEnabled = InstallUpdateButton.IsEnabled = true;
            if (close) Close();
        }
    }

    private bool CancelUpdatePreparation()
    {
        if (!_preparingUpdate) return false;
        _closing = true;
        _updateOperation?.Cancel();
        return true;
    }

    private bool CaptureWorkPending() => _recordingRequested || _savingReplay || _stoppingReplay || _pickingFolder;

    // Hides the banner until the next start. The update stays available in the updates section.
    private void PostponeUpdateClick(object? sender, RoutedEventArgs args) => UpdateBanner.IsVisible = false;

    private void DownloadUpdateClick(object? sender, RoutedEventArgs args) => OpenUpdateLink(_availableUpdate?.Download);

    private void OpenUpdateNotesClick(object? sender, RoutedEventArgs args) => OpenUpdateLink(_availableUpdate?.Notes);

    private void OpenUpdateLink(Uri? uri)
    {
        if (uri is null) return;
        try { using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true }); }
        catch (Exception error) when (IsUpdateError(error)) { ShowUpdateMessage("Could not open GitHub. " + error.Message); }
    }

    private void ShowUpdateMessage(string message)
    {
        UpdateMessage.Text = message;
        UpdateMessage.IsVisible = true;
    }

    private static bool IsUpdateError(Exception error) => error is IOException or UnauthorizedAccessException or InvalidDataException or
        Win32Exception or HttpRequestException or JsonException or OperationCanceledException or InvalidOperationException or
        System.Collections.Generic.KeyNotFoundException;
}
