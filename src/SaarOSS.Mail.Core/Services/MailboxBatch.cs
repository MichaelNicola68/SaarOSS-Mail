// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using SaarOSS.Mail.Models;

namespace SaarOSS.Mail.Services;

public readonly record struct MailboxIdentity(string AccountId, string Path, uint Validity);
public readonly record struct MessageIdentity(MailboxIdentity Mailbox, uint Uid);
public enum MailboxAction { Read, Unread, Flag, Unflag, Move }
public enum MailboxRole { Custom, Inbox, Spam, Trash, Archive, Sent, Drafts, Protected }
public sealed record MailboxTarget(string Path, uint Validity, string AccountId = "", MailboxRole? ExpectedRole = null);
public sealed record MailboxFolder(string Path, MailboxRole Role, bool Selectable, bool AllowsChildren)
{
    public NavigationFolderRole? NavigationRole { get; init; }
    public bool PreferredForNavigation { get; init; }
}
public sealed record MoveReceipt(MessageIdentity Source, MessageIdentity Destination);

public sealed class MailboxSnapshot
{
    public const int Limit = 100_000;
    public MailboxIdentity Mailbox { get; }
    public IReadOnlyList<uint> Uids { get; }

    public MailboxSnapshot(MailboxIdentity mailbox, IEnumerable<uint> uids)
    {
        var ids = uids.Take(Limit + 1).ToArray();
        if (string.IsNullOrWhiteSpace(mailbox.AccountId) || string.IsNullOrEmpty(mailbox.Path) ||
            mailbox.Validity == 0 || ids.Length > Limit || ids.Contains(0u))
            throw new InvalidDataException("Die Nachrichtenliste hat ungültige Kennungen oder überschreitet das Limit von 100.000 Nachrichten.");
        Mailbox = mailbox;
        Uids = Array.AsReadOnly(ids.Distinct().Order().ToArray());
    }

    public static MailboxSnapshot FromSelection(string accountId, string path, IEnumerable<MailSummary> selection)
    {
        var messages = selection.Take(Limit + 1).ToArray();
        if (messages.Length is 0 or > Limit || messages.Any(message => message.AccountId != accountId || message.FolderPath != path ||
            message.UidValidity != messages[0].UidValidity))
            throw new InvalidDataException("Die Auswahl gehört nicht vollständig zum aktiven Konto und Ordner. Bitte neu abrufen.");
        return new(new(accountId, path, messages[0].UidValidity), messages.Select(message => message.Uid));
    }
}

public sealed record MailboxBatchResult(int Total, int Confirmed = 0, int Missing = 0, int Uncertain = 0,
    bool Cancelled = false, string Detail = "")
{
    public int NotAttempted => Total - Confirmed - Missing - Uncertain;
    public bool Complete => Confirmed == Total && Detail.Length == 0 && !Cancelled;
}

public sealed record MailboxStep(int Confirmed, int Missing, int Uncertain, string Detail = "");
public sealed class MailboxChangedException() : InvalidOperationException("Die Kennungen des Ordners haben sich geändert. Bitte neu abrufen.");
public sealed class MailboxRequestException(string message) : InvalidOperationException(message);

public interface IMailboxBatchTransport
{
    uint Validity { get; }
    Task<IReadOnlyList<uint>> FindAsync(uint[] uids, CancellationToken token);
    Task<MailboxStep> ApplyAsync(uint[] uids, CancellationToken token);
}

public static class MailboxBatch
{
    public static async Task<MailboxBatchResult> ExecuteAsync(MailboxSnapshot snapshot, IMailboxBatchTransport transport,
        IProgress<int>? progress = null, CancellationToken token = default)
    {
        var result = new MailboxBatchResult(snapshot.Uids.Count);
        foreach (var group in snapshot.Uids.Chunk(64))
        {
            if (token.IsCancellationRequested) return result with { Cancelled = true };
            uint[] available;
            try
            {
                if (transport.Validity != snapshot.Mailbox.Validity) throw new MailboxChangedException();
                var existing = await transport.FindAsync(group, token);
                if (transport.Validity != snapshot.Mailbox.Validity) throw new MailboxChangedException();
                available = group.Intersect(existing).ToArray();
            }
            catch (MailboxChangedException error) { return result with { Detail = error.Message }; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return result with { Cancelled = true }; }
            catch (Exception) { return result with { Detail = "Die erneute Prüfung der Nachrichten ist fehlgeschlagen. Der betroffene Abschnitt blieb unverändert." }; }

            result = result with { Missing = result.Missing + group.Length - available.Length };
            if (token.IsCancellationRequested) return result with { Cancelled = true };
            if (available.Length > 0)
            {
                try
                {
                    if (transport.Validity != snapshot.Mailbox.Validity) throw new MailboxChangedException();
                    var step = await transport.ApplyAsync(available, token);
                    if (step.Confirmed < 0 || step.Missing < 0 || step.Uncertain < 0 ||
                        (long)step.Confirmed + step.Missing + step.Uncertain != available.Length)
                        throw new InvalidDataException("Unvollständige Serverantwort.");
                    result = result with { Confirmed = result.Confirmed + step.Confirmed, Missing = result.Missing + step.Missing,
                        Uncertain = result.Uncertain + step.Uncertain, Detail = step.Detail };
                    if (step.Uncertain > 0 || step.Detail.Length > 0) break;
                }
                catch (MailboxChangedException error) { return result with { Detail = error.Message }; }
                catch (Exception)
                {
                    return result with { Uncertain = result.Uncertain + available.Length, Cancelled = token.IsCancellationRequested,
                        Detail = "Die Serverantwort nach Beginn der Änderung fehlt oder ist unklar. Der Vorgang wurde nicht wiederholt." };
                }
            }
            progress?.Report(result.Total - result.NotAttempted);
        }
        return result with { Cancelled = token.IsCancellationRequested };
    }
}
