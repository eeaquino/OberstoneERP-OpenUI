namespace OpenUI.Inventory;

public sealed record ProductFamily(Guid Id, long Version, string Code, string Name, string? Description, [property: System.Text.Json.Serialization.JsonRequired] bool IsActive);

public static class FamilyPermissions
{
    public const string Read = "Inventory.Items.Read";
    public const string Create = "Inventory.Items.Families.Create";
    public const string Edit = "Inventory.Items.Families.Edit";
    public const string Archive = "Inventory.Items.Families.Archive";
}

public sealed class FamilyDraft(ProductFamily? original = null)
{
    public ProductFamily? Original { get; } = original;
    public string Code { get; set; } = original?.Code ?? "";
    public string Name { get; set; } = original?.Name ?? "";
    public string? Description { get; set; } = original?.Description;
    public bool IsActive { get; set; } = original?.IsActive ?? true;
    public string Reason { get; set; } = "";
    public bool ValidReason => Reason.Trim().Length is > 0 and <= 500;
    public bool Dirty => Original == null || Code.Trim().ToUpperInvariant() != Original.Code.Trim().ToUpperInvariant()
        || Name.Trim() != Original.Name.Trim() || (Description ?? "").Trim() != (Original.Description ?? "").Trim()
        || IsActive != Original.IsActive;
    public bool CanSave => Dirty && (Original?.IsActive != true || IsActive)
        && Code.Trim().Length is > 0 and <= 50 && Name.Trim().Length is > 0 and <= 200
        && Description?.Trim().Length is not > 500;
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
