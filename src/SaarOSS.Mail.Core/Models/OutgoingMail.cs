// SaarOSS Mail - Copyright (C) 2026 Michael Nicola
// SPDX-License-Identifier: GPL-3.0-only

namespace SaarOSS.Mail.Models;

public enum OutgoingState { Editable, Submitting, Uncertain, Accepted }

public sealed record OutgoingAttachment(string Path, long Size, string Sha256);

public sealed record OutgoingQuote(string Caption, string OriginalText, bool Limited, PreservedMessageLink[] Links,
    string ReplyAddressNotice, bool RequiresManualReplyAddress, int OriginalAttachmentCount);

public sealed record OutgoingDraft
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid Revision { get; init; }
    public string AccountId { get; init; } = "";
    public string ExpectedAccountId { get; init; } = "";
    public string To { get; init; } = "";
    public string Cc { get; init; } = "";
    public string Bcc { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? PrivateContactScopes { get; init; }
    public string Subject { get; init; } = "";
    public string Body { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public RichMailDocument? Document { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public OutgoingQuote? Quote { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public CompositionKind Kind { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public SignatureSelection? Signature { get; init; }
    public bool IncludeSignature { get; init; } = true;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public SaarOSS.Mail.Services.OpenPgpMode OpenPgp { get; init; }
    public OutgoingAttachment[] Attachments { get; init; } = [];
    public int AttachmentsToReselect { get; init; }
    public OutgoingState State { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }
    public string MessageId { get; init; } = "";
    public bool? SentCopySaved { get; init; }
    public bool AutomaticallySaved { get; init; }

    public string StateLabel => State switch
    {
        OutgoingState.Submitting => "Übergabe begonnen · Status prüfen",
        OutgoingState.Uncertain => "Übergabe unklar",
        OutgoingState.Accepted when SentCopySaved == true => "SMTP angenommen · Kopie gespeichert",
        OutgoingState.Accepted when SentCopySaved == false => "SMTP angenommen · Kopie nicht bestätigt",
        OutgoingState.Accepted => "SMTP angenommen · Kopie noch unklar",
        _ => "Bearbeitbarer Entwurf"
    };
}

public sealed record OutgoingFinding(string Title, string Advice, bool Blocking = false)
{
    public SecurityFindingLevel Level { get; init; } = SecurityFindingLevel.Suspicion;
}

public sealed record SmtpCheck(bool? TlsConnected, bool? Authenticated, DateTimeOffset Time, string Detail);

public sealed record ComposePreferences(int FontSize = 14, bool GermanSpellCheck = true, bool AutoSave = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CloseAfterSuccess { get; init; }
    public static IReadOnlyList<int> FontSizes { get; } = Array.AsReadOnly(new[] { 12, 14, 16, 18, 20, 24 });

    public ComposePreferences Normalize() => FontSizes.Contains(FontSize) ? this : this with { FontSize = 14 };
}
