// Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only
using System.IO;
using SaarOSS.Mail.Models;
using SaarOSS.Mail.Services;

internal static partial class Program
{
    private sealed class SmartMailboxFixture : IMailboxReader, IMailboxActionTransport, IMailboxSmartSearch, IMailboxTrashTransport
    {
        private readonly HashSet<MessageIdentity> _moved = [];
        public readonly List<(string Account, string Path)> Access = [];
        public readonly List<(string Account, string Path, SmartCriteria Criterion)> Searches = [];
        public readonly List<(string Account, MailboxSnapshot Source, MailboxTarget? Target, MailboxAction Action)> Changes = [];
        public readonly List<MessageIdentity> LoadedMessages = [];
        public bool FailAccountB;
        public bool DelayAccountB;
        public bool UnclearAccountB;
        public bool Delayed { get; private set; }

        private static readonly MailboxActionSupport Support = new(true, true, true, true, true, true, true, TrashPurgeSupport.Available);
        private static readonly MailboxFolder[] Folders = [
            new("INBOX", MailboxRole.Inbox, true, true), new("Archiv", MailboxRole.Archive, true, true),
            new("Gesendet", MailboxRole.Sent, true, true), new("Entwürfe", MailboxRole.Drafts, true, true),
            new("Trash", MailboxRole.Trash, true, true), new("Spam", MailboxRole.Spam, true, true),
            new("Papierkorb", MailboxRole.Protected, true, true)
        ];

        public Task<MailboxFolder[]> ListMailboxesAsync(AccountConfig account, CancellationToken token = default)
        {
            RequireSynthetic(account);
            Access.Add((account.Id, "(Liste)"));
            return Task.FromResult(Folders);
        }

        public Task<IReadOnlyDictionary<string, int?>> GetUnreadCountsAsync(AccountConfig account, IEnumerable<string> folderPaths,
            CancellationToken cancellationToken = default)
        {
            RequireSynthetic(account);
            return Task.FromResult<IReadOnlyDictionary<string, int?>>(folderPaths.ToDictionary(path => path, _ => (int?)9));
        }

        public async Task<MailSummaryPage> LoadSummariesAsync(AccountConfig account, string folderPath, int skipNewest = 0, int limit = 20,
            CancellationToken cancellationToken = default, uint retainedValidity = 0, IReadOnlyList<uint>? retainedUids = null)
        {
            RequireSynthetic(account);
            Access.Add((account.Id, folderPath));
            if (DelayAccountB && account.Id == "smart-ui-B")
            {
                Delayed = true;
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            }
            if (FailAccountB && account.Id == "smart-ui-B") throw new IOException("Synthetischer Abruffehler.");
            var messages = Messages(account, folderPath);
            var page = messages.Skip(skipNewest).Take(limit).ToArray();
            if (retainedValidity == 16 && retainedUids is not null && skipNewest == 0)
                page = page.Concat(messages.Where(item => retainedUids.Contains(item.Uid))).DistinctBy(item => item.Identity).ToArray();
            return new(page, skipNewest + limit < messages.Length, 16, Math.Min(skipNewest + limit, messages.Length), Support);
        }

        public Task<MailSummaryPage> SearchMailboxAsync(AccountConfig account, string path, MailboxRole expectedRole, SmartCriteria baseline, SmartCriteria search, CancellationToken token)
        {
            RequireSynthetic(account);
            Searches.Add((account.Id, path, search));
            return Task.FromResult(new MailSummaryPage(Messages(account, path).Where(row => baseline.Matches(row) && search.Matches(row)).ToArray(), false, 16, ActionSupport: Support));
        }

        private MailSummary[] Messages(AccountConfig account, string folderPath) =>
            Enumerable.Range(1, folderPath == "INBOX" ? 30 : 3).Select(value => new MailSummary
            {
                AccountId = account.Id, FolderPath = folderPath, UidValidity = 16, Uid = (uint)value,
                Subject = $"Testnachricht {value} · {account.Id.Last()} / {folderPath}",
                Sender = "Synthetischer Absender", SenderAddress = "s@example.invalid",
                Recipients = $"empfaenger-{account.Id.Last().ToString().ToLowerInvariant()}@example.invalid",
                Date = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero).AddMinutes(-2 * value + (account.Id.EndsWith('B') ? 1 : 0)),
                IsRead = value % 2 == 0, IsFlagged = value % 4 == 0, AttachmentNames = value == 4 ? ["synthetisch.txt"] : []
            }).Where(item => !_moved.Contains(item.Identity)).ToArray();

        public Task<SafeMessageContent> LoadSafePlainTextAsync(AccountConfig account, string folderPath, uint uidValue,
            CancellationToken cancellationToken = default, uint uidValidity = 0)
        {
            RequireSynthetic(account);
            LoadedMessages.Add(new(new(account.Id, folderPath, uidValidity), uidValue));
            return Task.FromResult(new SafeMessageContent($"Nurtext aus Konto {account.Id.Last()} / {folderPath} / {uidValue}", true));
        }

        public Task<MessageSafetyReport> AnalyzeHeadersAsync(AccountConfig account, string folderPath, uint uidValue,
            CancellationToken cancellationToken = default, uint uidValidity = 0)
        {
            RequireSynthetic(account);
            return Task.FromResult(new MessageSafetyReport("Test <s@example.invalid>", "", false, ""));
        }

        public Task<MailboxSnapshot> SnapshotMailboxAsync(AccountConfig account, string path, CancellationToken token = default)
        {
            RequireSynthetic(account);
            return Task.FromResult(new MailboxSnapshot(new(account.Id, path, 16), Messages(account, path).Select(row => row.Uid)));
        }

        public Task<MailboxTarget> InspectMoveTargetAsync(AccountConfig account, string? path, MailboxRole role, CancellationToken token = default)
        {
            RequireSynthetic(account);
            return Task.FromResult(new MailboxTarget(path ?? (role == MailboxRole.Archive ? $"Archiv-{account.Id.Last()}" : "Trash"), 900, account.Id));
        }

        public Task<MailboxBatchResult> ExecuteMailboxBatchAsync(AccountConfig account, MailboxSnapshot snapshot, MailboxAction action,
            MailboxTarget? target = null, IProgress<int>? progress = null, ICollection<MoveReceipt>? receipts = null,
            CancellationToken token = default, MailboxRole? expectedSource = null)
        {
            RequireSynthetic(account);
            if (snapshot.Mailbox.AccountId != account.Id || snapshot.Mailbox.Validity != 16 || target is not null && target.AccountId != account.Id)
                throw new InvalidOperationException("Falsche synthetische Zielkennung.");
            Changes.Add((account.Id, snapshot, target, action));
            if (UnclearAccountB && account.Id == "smart-ui-B")
                return Task.FromResult(new MailboxBatchResult(snapshot.Uids.Count, Uncertain: snapshot.Uids.Count));
            if (action == MailboxAction.Move)
                foreach (var uid in snapshot.Uids) _moved.Add(new(snapshot.Mailbox, uid));
            return Task.FromResult(new MailboxBatchResult(snapshot.Uids.Count, Confirmed: snapshot.Uids.Count));
        }

        public Task<int?> GetUnreadCountAsync(AccountConfig account, string folderPath, CancellationToken cancellationToken = default)
        {
            RequireSynthetic(account);
            return Task.FromResult<int?>(9);
        }

        public Task<MailboxSnapshot> PreviewTrashPurgeAsync(AccountConfig account, string path, MailboxSnapshot? selection, CancellationToken token) =>
            throw new InvalidOperationException("Der Smart-Test darf keine endgültige Löschung vorbereiten.");
        public Task<MailboxBatchResult> PurgeTrashAsync(AccountConfig account, TrashPurgeApproval approval, IProgress<int>? progress, CancellationToken token) =>
            throw new InvalidOperationException("Der Smart-Test darf keine endgültige Löschung ausführen.");
        public Task<int> GetTrashCountAsync(AccountConfig account, string path) => throw new InvalidOperationException();

        private static void RequireSynthetic(AccountConfig account)
        {
            if (account.Paused || account.Id is not ("smart-ui-A" or "smart-ui-B"))
                throw new InvalidOperationException("Ein nicht freigegebenes Konto wurde angesprochen.");
        }
    }
}

