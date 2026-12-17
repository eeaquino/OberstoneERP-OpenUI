namespace OpenUI.Inventory;

// The flat replacement body deliberately excludes site-owned flags and lead time.
public record PartWarehouseFields
{
    public Guid? ItemSiteId { get; set; }
    public Guid? ReferenceId { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsStocked { get; set; } = true;
    public decimal? SafetyStockQty { get; set; }
    public decimal? MinStockQty { get; set; }
    public decimal? ReorderPointQty { get; set; }
    public decimal? MaxStockQty { get; set; }
    public Guid? DefaultPutawayBinId { get; set; }
    public Guid? DefaultPickBinId { get; set; }
    public Guid? DefaultReceivingBinId { get; set; }
    public Guid? DefaultShippingBinId { get; set; }
    public Guid? FixedBinId { get; set; }
    public string? PickStrategy { get; set; }
    public string? PutawayStrategy { get; set; }
    public Guid?[] Bins() => [DefaultPutawayBinId, DefaultPickBinId, DefaultReceivingBinId, DefaultShippingBinId, FixedBinId];
}

public sealed record PartWarehouse(Guid Id, Guid PartId, long Version, string Kind, PartWarehouseFields Stored,
    WarehouseEffective Effective, Dictionary<string, string> Sources, Readiness Validation, Reference[] Evidence)
{
    public string Label(Guid? id) => id == null ? "—" : Evidence.FirstOrDefault(x => x.Id == id && !string.IsNullOrWhiteSpace(x.Code)) is { } item
        ? $"{item.Code} · {item.Name}" : id.ToString()!;
}

public sealed record WarehouseEffective : PartWarehouseFields
{
    public bool IsPurchasable { get; init; }
    public bool IsSellable { get; init; }
    public bool IsManufacturable { get; init; }
    public int? LeadTimeDays { get; init; }
}

public sealed record WarehouseStrategies(string[] PickStrategies, string[] PutawayStrategies);
public sealed class PartWarehouseDraft(Part parent, PartWarehouse? original)
{
    public const string Read = "Inventory.Items.Read", Assign = "Inventory.Items.Policies.Assign", Edit = "Inventory.Items.Policies.Edit";
    public Part Parent { get; } = parent;
    public PartWarehouse? Original { get; } = original;
    public string Permission => Original == null ? Assign : Edit;
    public PartWarehouseFields Fields { get; } = original == null ? new() : original.Stored with { };
    public bool Dirty => Fields != (Original?.Stored ?? new PartWarehouseFields());
    public bool Saving { get; internal set; }
    public bool Conflict { get; internal set; }
    public Problem? Issue { get; internal set; }
    internal (PartWarehouseFields Body, string Payload, string Key)? Pending;
    public bool CanSave => !Saving && !Conflict && Dirty && Parent.ProductType == "Stock" && Parent.SetupStatus != "Archived" && Parent.Version > 0 &&
        (Original == null || Original.PartId == Parent.Id && Original.Version > 0) &&
        Fields.ItemSiteId.GetValueOrDefault() != Guid.Empty && Fields.ReferenceId.GetValueOrDefault() != Guid.Empty;

    public void SelectSite(Guid? id)
    {
        if (Fields.ItemSiteId == id) return;
        Fields.ItemSiteId = id;
        Fields.ReferenceId = null;
        ClearBins();
    }

    public void SelectWarehouse(Guid? id)
    {
        if (Fields.ReferenceId == id) return;
        Fields.ReferenceId = id;
        ClearBins();
    }

    void ClearBins() => Fields.DefaultPickBinId = Fields.DefaultPutawayBinId = Fields.DefaultReceivingBinId =
        Fields.DefaultShippingBinId = Fields.FixedBinId = null;
}
