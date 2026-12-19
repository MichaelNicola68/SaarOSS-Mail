// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SaarOSS.Mail.Platform;

public enum SecretServiceStatus { Unavailable, NoSessionBus, Locked, InteractionRequired, Denied, TimedOut }

public sealed class SecretServiceException(SecretServiceStatus status) : ProtectedCredentialStoreException(status switch
{
    SecretServiceStatus.NoSessionBus => "Der lokale D-Bus der Desktop-Sitzung ist nicht verfügbar. Starte SaarOSS Mail in deiner angemeldeten Linux-Sitzung.",
    SecretServiceStatus.Locked => "Der Linux-Schlüsselspeicher ist gesperrt. Entsperre deine Standardsammlung in der Schlüsselverwaltung und wiederhole den Vorgang.",
    SecretServiceStatus.InteractionRequired => "Der Linux-Schlüsselspeicher benötigt deine Freigabe. Prüfe die Schlüsselverwaltung und wiederhole den Vorgang.",
    SecretServiceStatus.Denied => "Der Linux-Schlüsselspeicher hat den Zugriff verweigert. Prüfe die Freigabe in deiner Schlüsselverwaltung.",
    SecretServiceStatus.TimedOut => "Der Linux-Schlüsselspeicher antwortete nicht rechtzeitig. Prüfe seine Freigabe und wiederhole den Vorgang.",
    _ => "Secret Service ist nicht verfügbar. Für dauerhafte Zugänge werden libsecret und eine Standardsammlung im Schlüsselspeicher deiner Linux-Sitzung benötigt."
})
{
    public SecretServiceStatus Status { get; } = status;
}

public sealed class SecretServiceCredentialStore(string product) : ICredentialStore
{
    private const string Secret = "libsecret-1.so.0";
    private const string Glib = "libglib-2.0.so.0";
    private const string Gio = "libgio-2.0.so.0";
    private const string GObject = "libgobject-2.0.so.0";
    private const string Attribute = "zugang";

    public void CheckAvailability() => WithCollection((_, _) => true);

    public void Save(string accountId, string username, string password)
    {
        if (password.Length is 0 or > 131_072 || password.Contains('\0'))
            throw new InvalidDataException("Der geschützte Zugang ist leer, zu groß oder enthält ungültige Zeichen.");
        var buffer = Encoding.UTF8.GetBytes(password + "\0");
        try
        {
            WithCollection((collection, cancel) => WithAttributes(accountId, (schema, attrs) =>
            {
                var stored = secret_password_storev_sync(schema, attrs, collection, "SaarOSS Mail Avalonia",
                    buffer, cancel, out var error);
                ThrowNativeError(error);
                if (stored == 0) throw new SecretServiceException(SecretServiceStatus.Denied);
                return true;
            }));
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    public string Read(string accountId) => WithCollection((_, cancel) => WithAttributes(accountId, (schema, attrs) =>
    {
        var value = secret_password_lookupv_sync(schema, attrs, cancel, out var error);
        try
        {
            ThrowNativeError(error);
            return Marshal.PtrToStringUTF8(value) ?? throw new AccountCredentialMissingException();
        }
        finally { if (value != IntPtr.Zero) secret_password_free(value); }
    }));

    public void Delete(string accountId) => WithCollection((_, cancel) => WithAttributes(accountId, (schema, attrs) =>
    {
        secret_password_clearv_sync(schema, attrs, cancel, out var error);
        ThrowNativeError(error);
        return true;
    }));

    private T WithCollection<T>(Func<string, IntPtr, T> operation)
    {
        if (!OperatingSystem.IsLinux()) throw new SecretServiceException(SecretServiceStatus.Unavailable);
        var busAddress = Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS");
        if (busAddress is null || !busAddress.StartsWith("unix:", StringComparison.Ordinal) || busAddress.Contains(';'))
            throw new SecretServiceException(SecretServiceStatus.NoSessionBus);
        try
        {
            var cancellable = g_cancellable_new();
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                using var registration = timeout.Token.Register(() => g_cancellable_cancel(cancellable));
                var bus = g_bus_get_sync(2, cancellable, out var busError);
                if (bus == IntPtr.Zero)
                {
                    if (busError != IntPtr.Zero) g_error_free(busError);
                    throw new SecretServiceException(SecretServiceStatus.NoSessionBus);
                }
                g_object_unref(bus);
                var service = secret_service_get_sync(0, cancellable, out var serviceError);
                ThrowNativeError(serviceError);
                if (service == IntPtr.Zero) throw new SecretServiceException(SecretServiceStatus.Unavailable);
                try
                {
                    var collection = secret_collection_for_alias_sync(service, "default", 0, cancellable, out var collectionError);
                    ThrowNativeError(collectionError);
                    if (collection == IntPtr.Zero) throw new SecretServiceException(SecretServiceStatus.Unavailable);
                    try
                    {
                        if (secret_collection_get_locked(collection) != 0) throw new SecretServiceException(SecretServiceStatus.Locked);
                        var path = Marshal.PtrToStringUTF8(g_dbus_proxy_get_object_path(collection)) ??
                            throw new SecretServiceException(SecretServiceStatus.Unavailable);
                        return operation(path, cancellable);
                    }
                    finally { g_object_unref(collection); }
                }
                finally { g_object_unref(service); }
            }
            finally { g_object_unref(cancellable); }
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        { throw new SecretServiceException(SecretServiceStatus.Unavailable); }
    }

    private T WithAttributes<T>(string accountId, Func<IntPtr, IntPtr, T> action)
    {
        if (accountId.Length is 0 or > 200 || accountId.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('/' or '-' or '_')))
            throw new InvalidDataException("Die Kennung für den geschützten Zugang ist ungültig.");
        var library = NativeLibrary.Load(Glib);
        try
        {
            var hash = NativeLibrary.GetExport(library, "g_str_hash");
            var equals = NativeLibrary.GetExport(library, "g_str_equal");
            var free = NativeLibrary.GetExport(library, "g_free");
            var types = g_hash_table_new_full(hash, equals, free, IntPtr.Zero);
            var values = g_hash_table_new_full(hash, equals, free, free);
            try
            {
                // SECRET_SCHEMA_ATTRIBUTE_STRING has value zero.
                g_hash_table_insert(types, g_strdup(Attribute), IntPtr.Zero);
                g_hash_table_insert(values, g_strdup(Attribute), g_strdup(product + "/" + accountId));
                var schema = secret_schema_newv("de.saaross.mail.avalonia", 0, types);
                if (schema == IntPtr.Zero) throw new SecretServiceException(SecretServiceStatus.Unavailable);
                try { return action(schema, values); }
                finally { secret_schema_unref(schema); }
            }
            finally { g_hash_table_unref(values); g_hash_table_unref(types); }
        }
        finally { NativeLibrary.Free(library); }
    }

    private static void ThrowNativeError(IntPtr error)
    {
        if (error == IntPtr.Zero) return;
        try
        {
            var remote = g_dbus_error_get_remote_error(error);
            try
            {
                var native = Marshal.PtrToStructure<NativeError>(error);
                var name = Marshal.PtrToStringUTF8(remote) ?? "";
                throw new SecretServiceException(name.Split('.').Last() switch
                {
                    "IsLocked" => SecretServiceStatus.Locked,
                    "AccessDenied" or "AuthFailed" => SecretServiceStatus.Denied,
                    "InteractiveAuthorizationRequired" => SecretServiceStatus.InteractionRequired,
                    _ when native.Domain == secret_error_get_quark() && native.Code == 2 => SecretServiceStatus.Locked,
                    _ when native.Domain == g_io_error_quark() && native.Code == 14 => SecretServiceStatus.Denied,
                    _ when native.Domain == g_io_error_quark() && native.Code is 19 or 24 => SecretServiceStatus.TimedOut,
                    _ => SecretServiceStatus.Unavailable
                });
            }
            finally { if (remote != IntPtr.Zero) g_free(remote); }
        }
        finally { g_error_free(error); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativeError { public uint Domain; public int Code; public IntPtr Message; }
    [DllImport(Secret)] private static extern IntPtr secret_service_get_sync(int flags, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern IntPtr secret_collection_for_alias_sync(IntPtr service, [MarshalAs(UnmanagedType.LPUTF8Str)] string alias, int flags, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern int secret_collection_get_locked(IntPtr collection);
    [DllImport(Secret)] private static extern IntPtr secret_schema_newv([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags, IntPtr attributeTypes);
    [DllImport(Secret)] private static extern void secret_schema_unref(IntPtr schema);
    [DllImport(Secret)] private static extern uint secret_error_get_quark();
    [DllImport(Secret)] private static extern int secret_password_storev_sync(IntPtr schema, IntPtr attributes, [MarshalAs(UnmanagedType.LPUTF8Str)] string collection, [MarshalAs(UnmanagedType.LPUTF8Str)] string label, byte[] password, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern IntPtr secret_password_lookupv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern int secret_password_clearv_sync(IntPtr schema, IntPtr attributes, IntPtr cancellable, out IntPtr error);
    [DllImport(Secret)] private static extern void secret_password_free(IntPtr password);
    [DllImport(Glib)] private static extern IntPtr g_hash_table_new_full(IntPtr hash, IntPtr equals, IntPtr keyFree, IntPtr valueFree);
    [DllImport(Glib)] private static extern int g_hash_table_insert(IntPtr table, IntPtr key, IntPtr value);
    [DllImport(Glib)] private static extern void g_hash_table_unref(IntPtr table);
    [DllImport(Glib)] private static extern IntPtr g_strdup([MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [DllImport(Glib)] private static extern void g_free(IntPtr address);
    [DllImport(Glib)] private static extern void g_error_free(IntPtr error);
    [DllImport(Gio)] private static extern IntPtr g_bus_get_sync(int busType, IntPtr cancellable, out IntPtr error);
    [DllImport(Gio)] private static extern IntPtr g_cancellable_new();
    [DllImport(Gio)] private static extern void g_cancellable_cancel(IntPtr cancellable);
    [DllImport(Gio)] private static extern IntPtr g_dbus_proxy_get_object_path(IntPtr proxy);
    [DllImport(Gio)] private static extern IntPtr g_dbus_error_get_remote_error(IntPtr error);
    [DllImport(Gio)] private static extern uint g_io_error_quark();
    [DllImport(GObject)] private static extern void g_object_unref(IntPtr instance);
}
