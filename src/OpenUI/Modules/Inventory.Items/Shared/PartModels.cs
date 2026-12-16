namespace OpenUI.Inventory;

public record PartFields
{
    public string PartNumber { get; set; } = "";
    public string Name { get; set; } = "";
    public Guid ItemGroupId { get; set; }
    public Guid BaseUomId { get; set; }
    public Guid? ProductFamilyId { get; set; }
    public string? Description { get; set; }
    public string? SearchKeywords { get; set; }
    public string ItemType { get; set; } = "Purchased";
    public string ProductType { get; set; } = "Stock";
    public Guid? PurchaseUomId { get; set; }
    public Guid? SalesUomId { get; set; }
    public Guid? ProductionUomId { get; set; }
    public string SerialTracking { get; set; } = "None";
    public string LotTracking { get; set; } = "None";
    public string RevisionControl { get; set; } = "None";
    public bool IsShelfLifeControlled { get; set; }
    public int? ShelfLifeDays { get; set; }
    public decimal? MinimumOrderQuantity { get; set; }
    public decimal? OrderMultipleQuantity { get; set; }
    public int? ProcurementLeadTimeDays { get; set; }
    public decimal? NetWeight { get; set; }
    public decimal? GrossWeight { get; set; }
    public decimal? Volume { get; set; }
    public string? CommodityCode { get; set; }
    public string? CountryOfOrigin { get; set; }
    public string? DangerousGoodsCode { get; set; }
}

public sealed record Part : PartFields
{
    public Guid Id { get; init; }
    public long Version { get; init; }
    public string SetupStatus { get; init; } = "";
    public string LifecycleStatus { get; init; } = "";
    public Readiness Validation { get; init; } = new(false, []);
    public Reference[] Evidence { get; init; } = [];
}

public record Reference(Guid Id, string Kind, string Code, string Name);
public record Readiness(bool IsReady, Reason[] Issues);
public record Reason(string Field, string Message, string? Code = null, string? Severity = null);
public record Problem(string? Field, string? Detail, string? Code = null)
{
    public string FocusTarget(PartFields fields)
    {
        var id = System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(Field ?? "");
        if (id == "productType" && Code == "IncompatibleTracking" && fields.ProductType != "Stock")
        {
            if (fields.SerialTracking != "None") return "serialTracking";
            if (fields.LotTracking != "None") return "lotTracking";
        }
        return id switch
        {
            "productType" when fields.ItemType == "Service" => "saveIssue",
            "isShelfLifeControlled" when fields.ProductType != "Stock" && !fields.IsShelfLifeControlled => "saveIssue",
            "shelfLifeDays" when !fields.IsShelfLifeControlled && fields.ShelfLifeDays == null => "saveIssue",
            _ => Controls.Contains(id) ? id : "saveIssue"
        };
    }

    private static readonly HashSet<string> Controls = typeof(PartFields).GetProperties()
        .Select(p => System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(p.Name)).ToHashSet();
}
public record Results<T>(T[] Items, int Page, int PageSize, bool HasMore);
public record Metadata(string[] ItemTypes, string[] ProductTypes, string[] SerialTracking, string[] LotTracking, string[] RevisionControl);
public record Choice(Guid Id, string Code, string Name, bool IsSelectable, bool IsEligible, bool IsActive)
{
    public bool Enabled => IsSelectable || IsEligible;
    public string Label => $"{Code} · {Name}" + (Enabled ? "" : " (inactive or unavailable)");
}
public enum Catalog { Groups, Families, Units }
public record Options(Results<Choice> Groups, Results<Choice> Families, Results<Choice> Units, Metadata Types);

public sealed class PartDraft(Part? original = null)
{
    public Part? Original { get; } = original;
    public PartFields Fields { get; } = original is null ? new() : original with { };
    private readonly PartFields baseline = Comparable(original ?? new PartFields());
    public bool Dirty => !Comparable(Fields).Equals(baseline);

    // HTML controls return empty strings for cleared optional values. Compare without changing the payload.
    private static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    private static PartFields Comparable(PartFields fields) => fields with
    {
        Name = fields.Name.Trim(),
        Description = Optional(fields.Description), SearchKeywords = Optional(fields.SearchKeywords),
        CommodityCode = Optional(fields.CommodityCode), CountryOfOrigin = Optional(fields.CountryOfOrigin)?.ToUpperInvariant(),
        DangerousGoodsCode = Optional(fields.DangerousGoodsCode)
    };
    public Problem? Issue { get; internal set; }
    public bool Conflict { get; internal set; }
    public bool Saving { get; internal set; }
    private string? lastPayload;
    private Guid key;
    internal Guid KeyFor(string payload)
    {
        if (payload != lastPayload) key = Guid.NewGuid();
        lastPayload = payload;
        return key;
    }
}
