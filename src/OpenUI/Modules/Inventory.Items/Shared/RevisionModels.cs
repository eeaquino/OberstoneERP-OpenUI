namespace OpenUI.Inventory;

public sealed record Revision(Guid Id, Guid PartId, long Version, string RevisionCode, string Status,
    string? Specification, string? Notes, DateOnly? EffectiveFrom, DateOnly? EffectiveTo, bool IsDefault,
    Guid? ClonedFromRevisionId, Guid? ApprovedBy, DateTime? ApprovedAt, DateTimeOffset? ReleasedAt);
public sealed record Transition(Guid Id, Guid RevisionId, string FromStatus, string ToStatus, string? Reason, Guid ActorId, DateTimeOffset At);
public sealed record Difference(string Field, string? Left, string? Right);

public sealed record RevisionFields
{
    public string RevisionCode { get; set; } = "";
    public string? Specification { get; set; }
    public string? Notes { get; set; }
    public DateOnly? EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public bool IsDefault { get; set; } = true;

    public RevisionFields Normalized() => this with {
        RevisionCode = RevisionCode.Trim().ToUpperInvariant(), Specification = Specification?.Trim() ?? "", Notes = Notes?.Trim() ?? ""
    };
}

public sealed class RevisionDraft(Part part, Revision? original, string action)
{
    public const string Read = "Inventory.Items.Read";
    public static readonly string[] Actions = ["edit", "clone", "submit", "approve", "reject", "return-to-draft", "release", "obsolete", "delete"];
    public Part Parent => part;
    public Revision? Original => original;
    public string Action => action;
    public string Label => action switch {
        "new" => "Create", "return-to-draft" => "Return to draft", "" => "Unavailable",
        _ => char.ToUpperInvariant(action[0]) + action[1..]
    };
    public string Permission => "Inventory.Items.Revision." + (action == "return-to-draft" ? "ReturnToDraft" : Label);
    public bool Allowed => part.Version > 0 && (part.SetupStatus != "Archived" || action == "delete") &&
        (original == null ? action == "new" : original.PartId == part.Id && original.Version > 0 && action switch {
            "clone" => true,
            "edit" or "submit" or "delete" => original.Status == "Draft",
            "approve" or "reject" => original.Status == "InReview",
            "return-to-draft" => original.Status is "InReview" or "Approved" or "Rejected",
            "release" => original.Status == "Approved",
            "obsolete" => original.Status == "Released",
            _ => false
        });
    public bool NeedsReason => action is "reject" or "return-to-draft" or "obsolete" or "delete";
    public RevisionFields Fields { get; } = Initial(original, action);
    readonly RevisionFields initial = Initial(original, action).Normalized();
    static RevisionFields Initial(Revision? saved, string action) => saved == null || action != "edit" ? new() : new() {
        RevisionCode = saved.RevisionCode, Specification = saved.Specification, Notes = saved.Notes,
        EffectiveFrom = saved.EffectiveFrom, EffectiveTo = saved.EffectiveTo, IsDefault = saved.IsDefault
    };
    public string Reason { get; set; } = "";
    public bool Confirmed { get; set; }
    public bool Saving { get; internal set; }
    public bool Conflict { get; internal set; }
    public Problem? Issue { get; internal set; }
    public bool Dirty => initial != Fields.Normalized() || Reason.Length > 0 || Confirmed;
    public bool CanSave => Allowed && !Saving && !Conflict && (action != "delete" || Confirmed) &&
        (!NeedsReason || Reason.Trim().Length is > 0 and <= 500) &&
        (action is not ("new" or "clone" or "edit") || Fields.RevisionCode.Trim().Length is > 0 and <= 50) &&
        (action != "edit" || Dirty);

    internal RevisionRequest? Pending { get; set; }
}

internal record RevisionRequest(object Body, string Payload, string Key);
