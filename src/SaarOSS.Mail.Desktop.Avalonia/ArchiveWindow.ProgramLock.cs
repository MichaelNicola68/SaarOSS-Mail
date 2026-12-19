// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using SaarOSS.Mail.Platform;

namespace SaarOSS.Mail.Desktop;

internal sealed partial class ArchiveWindow
{
    private readonly IUserVerification _userVerification = DesktopVerification.Create();
    private readonly DispatcherTimer _idleLock = new() { Interval = TimeSpan.FromSeconds(5) };
    private long _lastUserInput = Stopwatch.GetTimestamp();
    private object? _unlockedContent;
    private bool _checkingLock, _lockAfterSecurityDialog;
    private bool IsProgramLocked => _unlockedContent is not null;

    private void InitializeProgramLock()
    {
        AddHandler(InputElement.KeyDownEvent, (_, _) => MarkActivity(), RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerPressedEvent, (_, _) => MarkActivity(), RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerMovedEvent, (_, _) => MarkActivity(), RoutingStrategies.Tunnel);
        AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => MarkActivity(), RoutingStrategies.Tunnel);
        _idleLock.Tick += async (_, _) =>
        {
            if (IdleExpired()) await LockProgramAsync(idle: true);
        };
        Opened += (_, _) => _idleLock.Start();
        Closed += (_, _) => _idleLock.Stop();
    }

    private void MarkActivity()
    {
        if (!IsProgramLocked) _lastUserInput = Stopwatch.GetTimestamp();
    }

    private bool IdleExpired() => _mailPreferences.IdleLockMinutes is 1 or 5 or 10 or 15 or 30 &&
        Stopwatch.GetElapsedTime(_lastUserInput) >= TimeSpan.FromMinutes(_mailPreferences.IdleLockMinutes);

    private async Task LockProgramAsync(bool idle = false)
    {
        bool CanLock() => Content is not null && IsVisible && !IsProgramLocked && !_closing && !_checkingLock &&
            !_profileRestoreQueued && !_changingArchive && !_changingAccounts && _mailboxMutation is null &&
            _refresh is null && !OwnedWindows.Any(window => window.IsVisible);

        if (!CanLock()) return;
        bool available;
        _checkingLock = true;
        try { available = await _userVerification.IsAvailableAsync(); }
        finally { _checkingLock = false; }
        if (!available || !CanLock() || idle && !IdleExpired()) return;
        _unlockedContent = Content;
        _automaticFetch.Stop();
        _readerRequest?.Cancel();
        ResetReader("Wähle die Nachricht nach dem Entsperren erneut aus.");
        _messages.SelectedItem = null;
        ApplyNetworkPolicy();
        var status = Text("Das System muss die Freigabe bestätigen.", 13, "Muted", wrap: true);
        Button? unlock = null;
        unlock = Button("Programm entsperren", "Die sichere Systemauthentifizierung öffnen.", async () =>
        {
            unlock!.IsEnabled = false;
            status.Text = "Warte auf die sichere Systemauthentifizierung …";
            try
            {
                if (!await _userVerification.VerifyAsync(TryGetPlatformHandle()?.Handle ?? 0, "SaarOSS Mail entsperren"))
                {
                    status.Text = "Die Systemauthentifizierung wurde nicht bestätigt. SaarOSS Mail bleibt gesperrt.";
                    return;
                }
                Content = _unlockedContent;
                _unlockedContent = null;
                MarkActivity();
                ApplyNetworkPolicy();
                _automaticFetch.Start();
            }
            finally { unlock.IsEnabled = true; }
        });
        unlock.Classes.Add("primary");
        Content = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Spacing = 10, MaxWidth = 580, Margin = new Thickness(18),
            Children = { Text("SaarOSS Mail ist gesperrt", 23, wrap: true), status, unlock }
        };
        unlock.Focus();
    }
}

internal static class DesktopVerification
{
    internal static IUserVerification Create()
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            const string name = "SaarOSS.Mail.Platform.WindowsHello";
            var path = Path.Combine(AppContext.BaseDirectory, "WindowsHello", name + ".dll");
            try
            {
                if (File.Exists(path) && new VerificationContext(path).LoadFromAssemblyPath(path)
                    .GetType("SaarOSS.Mail.Services.WindowsHelloVerification") is { } type &&
                    Activator.CreateInstance(type) is IUserVerification verifier) return verifier;
            }
            catch (Exception error) when (error is IOException or BadImageFormatException or
                TypeLoadException or TargetInvocationException or InvalidOperationException) { }
        }
        return new UnavailableVerification();
    }

    private sealed class VerificationContext(string mainAssembly) : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver = new(mainAssembly);
        protected override Assembly? Load(AssemblyName name)
        {
            if (name.Name == typeof(IUserVerification).Assembly.GetName().Name) return typeof(IUserVerification).Assembly;
            return _resolver.ResolveAssemblyToPath(name) is { } path ? LoadFromAssemblyPath(path) : null;
        }
    }

    private sealed class UnavailableVerification : IUserVerification
    {
        public Task<bool> IsAvailableAsync() => Task.FromResult(false);
        public Task<bool> VerifyAsync(nint ownerWindow, string message) => Task.FromResult(false);
    }
}
