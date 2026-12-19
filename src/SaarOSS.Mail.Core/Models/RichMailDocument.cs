// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public sealed record EmbeddedMailImage(Guid Id, byte[] Png);

public sealed record RichMailDocument(string Html, EmbeddedMailImage[] Images);

public enum CompositionKind { New, Reply, Forward }
public enum SignaturePurpose { General, Private, Business }

public sealed record MailSignature(Guid Id, string Name, string? AccountId, string Text, RichMailDocument? Document = null,
    SignaturePurpose Purpose = SignaturePurpose.General);

public sealed record SignatureDefaults(Guid? New, Guid? Reply, Guid? Forward)
{
    public Guid? For(CompositionKind kind) => kind switch
    {
        CompositionKind.Reply => Reply,
        CompositionKind.Forward => Forward,
        _ => New
    };
}

public sealed record SignatureSelection(Guid? Id = null, MailSignature? Edited = null, bool Manual = false);

public sealed record MailSignatureCatalog(MailSignature[] Entries, Dictionary<string, SignatureDefaults> Defaults)
{
    public static MailSignatureCatalog Empty => new([], new(StringComparer.Ordinal));

    public MailSignature? Resolve(string account, CompositionKind kind, SignatureSelection? selection)
    {
        bool Available(MailSignature signature) => signature.AccountId is null || signature.AccountId == account;
        if (selection?.Edited is {} edited && Available(edited)) return edited;
        var id = selection?.Manual == true ? selection.Id : Defaults.GetValueOrDefault(account)?.For(kind);
        return id.HasValue ? Entries.FirstOrDefault(entry => entry.Id == id && Available(entry)) : null;
    }

    public bool UseLegacy(string account, SignatureSelection? selection) => selection?.Manual != true && !Defaults.ContainsKey(account);

    public MailSignatureCatalog Merge(MailSignatureCatalog donor, Func<string, string> bind)
    {
        var merged = Entries.ToDictionary(item => item.Id);
        var accepted = new HashSet<Guid>();
        foreach (var item in donor.Entries)
        {
            var account = item.AccountId is null ? null : bind(item.AccountId);
            if (account == "" || !merged.TryAdd(item.Id, item with { AccountId = account })) continue;
            accepted.Add(item.Id);
        }
        var defaults = new Dictionary<string, SignatureDefaults>(Defaults, StringComparer.Ordinal);
        foreach (var (account, choices) in donor.Defaults)
        {
            var target = bind(account);
            if (target.Length == 0 || defaults.ContainsKey(target)) continue;
            if (!Usable(choices.New) || !Usable(choices.Reply) || !Usable(choices.Forward)) continue;
            defaults.Add(target, choices);
            bool Usable(Guid? id) => id is null || accepted.Contains(id.Value) &&
                (merged[id.Value].AccountId is null || merged[id.Value].AccountId == target);
        }
        return new(merged.Values.ToArray(), defaults);
    }
}
