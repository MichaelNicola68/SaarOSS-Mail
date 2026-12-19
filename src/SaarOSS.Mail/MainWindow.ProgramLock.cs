// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using SaarOSS.Mail.Platform;
using SaarOSS.Mail.Services;
using SaarOSS.Mail.Views;

namespace SaarOSS.Mail;

public partial class MainWindow
{
    private readonly IUserVerification _userVerification = new WindowsHelloVerification();
    private readonly DispatcherTimer _idleLock = new() { Interval = TimeSpan.FromSeconds(5) };
    private long _lastProgramInput = Stopwatch.GetTimestamp();
    private object? _unlockedContent;
    private bool _checkingLockAvailability;
    private bool _profileRestoreQueued;
    internal bool IsProgramLocked => _unlockedContent is not null;

    private void InitializeProgramLock()
    {
        InputManager.Current.PreProcessInput += TrackInput;
        _idleLock.Tick += async (_, _) =>
        {
            if (!IsProgramLocked && _mailPreferences.IdleLockMinutes is 1 or 5 or 10 or 15 or 30 &&
                Stopwatch.GetElapsedTime(_lastProgramInput) >= TimeSpan.FromMinutes(_mailPreferences.IdleLockMinutes))
                await LockProgramAsync(notifyUnavailable: false);
        };
        _idleLock.Start();
        Closed += (_, _) =>
        {
            _idleLock.Stop();
            InputManager.Current.PreProcessInput -= TrackInput;
        };
    }

    private void TrackInput(object sender, PreProcessInputEventArgs e)
    {
        if (!IsProgramLocked && e.StagingItem.Input is KeyEventArgs or MouseEventArgs or StylusEventArgs or TouchEventArgs)
            _lastProgramInput = Stopwatch.GetTimestamp();
    }

    private async void LockProgram_Click(object sender, RoutedEventArgs e) => await LockProgramAsync(notifyUnavailable: true);

    private async Task LockProgramAsync(bool notifyUnavailable)
    {
        bool CanLock() => IsLoaded && IsVisible && !IsProgramLocked && !_profileRestoreQueued && _mailboxWork is null && !_refreshInProgress && _smartLoad is null &&
            !Application.Current.Windows.Cast<Window>().Any(window => window != this && window.IsVisible);
        if (_checkingLockAvailability || !CanLock()) return;
        _checkingLockAvailability = true;
        try
        {
            if (!await _userVerification.IsAvailableAsync())
            {
                if (notifyUnavailable) MessageBox.Show(this,
                    "Windows Hello ist für diese Sitzung nicht verfügbar. Die Programmsperre wurde nicht aktiviert.",
                    "Programmsperre nicht verfügbar", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!CanLock() || (!notifyUnavailable &&
                Stopwatch.GetElapsedTime(_lastProgramInput) < TimeSpan.FromMinutes(_mailPreferences.IdleLockMinutes))) return;
            _unlockedContent = Content;
            _readerLoad?.Cancel();
            _ruleEvidence.Clear();
            RuleNoticeBadge.Text = "";
            if (_readerOpenPgp is { Decrypted: true } || _readingOffline)
            {
                if (_readingOffline) { _messages.Clear(); _visibleMessages.Clear(); }
                ResetReader();
            }
            _autoRefreshTimer.Stop();
            var lockScreen = new StackPanel { MaxWidth = 590, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(20) };
            lockScreen.Children.Add(ComposeUi.Text("SaarOSS Mail ist gesperrt", 25, true));
            lockScreen.Children.Add(ComposeUi.Text("Windows Hello bestätigt die Freigabe dieser Sitzung.", 13));
            var message = ComposeUi.Text("", 12);
            var unlock = ComposeUi.Button("Mit Windows Hello entsperren", "Die Sitzung mit Windows Hello freigeben.", primary: true);
            unlock.Click += async (_, _) =>
            {
                unlock.IsEnabled = false;
                message.Text = "Windows Hello wird geöffnet …";
                if (!await _userVerification.VerifyAsync(new WindowInteropHelper(this).Handle, "SaarOSS Mail entsperren"))
                {
                    unlock.IsEnabled = true;
                    message.Text = "Die Freigabe wurde nicht bestätigt. SaarOSS Mail bleibt gesperrt.";
                    return;
                }
                Content = _unlockedContent;
                _unlockedContent = null;
                _lastProgramInput = Stopwatch.GetTimestamp();
                ConfigureAutoRefresh(_mailPreferences.AutoRefreshMinutes);
                if (_readingOffline && InSmartFolder) await RefreshSmartAsync();
                else if (_readingOffline && _selectedAccount is not null) await LoadFoldersAndMessagesAsync();
            };
            lockScreen.Children.Add(unlock);
            lockScreen.Children.Add(message);
            Content = lockScreen;
            unlock.Focus();
        }
        finally { _checkingLockAvailability = false; }
    }

    private async Task SaveIdleLockAsync(int minutes)
    {
        var preferences = _mailPreferences with { IdleLockMinutes = minutes };
        await _mailPreferencesStore.SaveAsync(preferences);
        _mailPreferences = preferences;
        _lastProgramInput = Stopwatch.GetTimestamp();
    }
}
