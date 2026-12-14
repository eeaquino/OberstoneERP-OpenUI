namespace OpenUI.Inventory;

public sealed record PartGroup(Guid Id, long Version, string Code, string Name, string? Description, Guid? ParentId, bool IsActive);

public static class GroupPermissions
{
    public const string Read = "Inventory.Items.Read";
    public const string Create = "Inventory.Items.Groups.Create";
    public const string Edit = "Inventory.Items.Groups.Edit";
    public const string Archive = "Inventory.Items.Groups.Archive";
}

public sealed class GroupDraft(PartGroup? original = null)
{
    public PartGroup? Original { get; } = original;
    public string Code { get; set; } = original?.Code ?? "";
    public string Name { get; set; } = original?.Name ?? "";
    public string? Description { get; set; } = original?.Description;
    public Guid? ParentId { get; set; } = original?.ParentId;
    public bool IsActive { get; set; } = original?.IsActive ?? true;
    public string Reason { get; set; } = "";
    public bool ValidReason => Reason.Trim().Length is > 0 and <= 500;
    public bool Dirty => Original == null || Code.Trim().ToUpperInvariant() != Original.Code.Trim().ToUpperInvariant()
        || Name.Trim() != Original.Name.Trim() || (Description ?? "").Trim() != (Original.Description ?? "").Trim()
        || ParentId != Original.ParentId || IsActive != Original.IsActive;
    public Problem? Issue { get; internal set; }
    public bool Conflict { get; internal set; }
    public bool Saving { get; internal set; }
    string? lastPayload;
    Guid key;
    internal Guid KeyFor(string payload)
    {
        if (lastPayload != payload) key = Guid.NewGuid();
        lastPayload = payload;
        return key;
    }
}
