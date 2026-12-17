namespace OpenUI.Inventory;

// Only site fields belong on the wire. The policy response also carries warehouse-only properties.
public sealed record PartSiteFields
{
    public Guid? ReferenceId { get; set; }
    public bool IsActive { get; set; } = true;
    public bool? IsStocked { get; set; }
    public bool IsPurchasable { get; set; } = true;
    public bool IsSellable { get; set; } = true;
    public bool IsManufacturable { get; set; }
    public decimal? SafetyStockQty { get; set; }
    public decimal? MinStockQty { get; set; }
    public decimal? ReorderPointQty { get; set; }
    public decimal? MaxStockQty { get; set; }
    public int? LeadTimeDays { get; set; }
    public Guid? DefaultWarehouseId { get; set; }
    public Guid? DefaultPutawayBinId { get; set; }
    public Guid? DefaultPickBinId { get; set; }
}

public sealed record PartSite(Guid Id, Guid PartId, long Version, string Kind, PartSiteFields Stored,
    PartSiteFields Effective, Dictionary<string, string> Sources, Readiness Validation, Reference[] Evidence)
{
    public string Label(Guid? id) => id == null ? "—" : Evidence.FirstOrDefault(x => x.Id == id && !string.IsNullOrWhiteSpace(x.Code)) is { } item
        ? $"{item.Code} · {item.Name}" : id.ToString()!;
}

public enum SiteLookup { Site, Warehouse, Putaway, Pick, Receiving, Shipping, Fixed }
public sealed record SiteChoice(Guid Id, string Code, string Name, bool IsActive, bool IsDeleted, bool IsEligible,
    Guid? SiteId, Guid? WarehouseId, int? BinType)
{
    public bool Available(SiteLookup kind, Guid? parent) => IsActive && !IsDeleted && (kind switch {
        SiteLookup.Site => true,
        SiteLookup.Warehouse => IsEligible && SiteId == parent,
        SiteLookup.Receiving => IsEligible && WarehouseId == parent && BinType is 0 or 3,
        SiteLookup.Shipping => IsEligible && WarehouseId == parent && BinType is 0 or 4,
        SiteLookup.Putaway or SiteLookup.Fixed => IsEligible && WarehouseId == parent && BinType is 0 or 2 or 9,
        SiteLookup.Pick => IsEligible && WarehouseId == parent && BinType is 0 or 1 or 9,
        _ => false
    });
    public string Label => $"{Code} · {Name}";
}

public sealed class PartSiteDraft(Part parent, PartSite? original)
{
    public const string Read = "Inventory.Items.Read", Assign = "Inventory.Items.Policies.Assign", Edit = "Inventory.Items.Policies.Edit";
    public Part Parent { get; } = parent;
    public PartSite? Original { get; } = original;
    public string Permission => Original == null ? Assign : Edit;
    public PartSiteFields Fields { get; } = original == null ? new() : original.Stored with { };
    public bool Dirty => Fields != (Original?.Stored ?? new PartSiteFields());
    public bool Saving { get; internal set; }
    public bool Conflict { get; internal set; }
    public Problem? Issue { get; internal set; }
    internal (PartSiteFields Body, string Payload, string Key)? Pending;
    public bool CanSave => !Saving && !Conflict && Dirty && Parent.SetupStatus != "Archived" && Parent.Version > 0 &&
        (Original == null || Original.PartId == Parent.Id && Original.Version > 0) && Fields.ReferenceId.GetValueOrDefault() != Guid.Empty;

    public void SelectSite(Guid? id)
    {
        if (Fields.ReferenceId == id) return;
        Fields.ReferenceId = id;
        Fields.DefaultWarehouseId = Fields.DefaultPickBinId = Fields.DefaultPutawayBinId = null;
    }

    public void SelectWarehouse(Guid? id)
    {
        if (Fields.DefaultWarehouseId == id) return;
        Fields.DefaultWarehouseId = id;
        Fields.DefaultPickBinId = Fields.DefaultPutawayBinId = null;
    }
}
