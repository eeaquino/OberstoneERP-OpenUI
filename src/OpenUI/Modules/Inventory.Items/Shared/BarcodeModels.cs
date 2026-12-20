using System.Text.Json.Serialization;

namespace OpenUI.Inventory;

public sealed record BarcodeValue(string Barcode, string BarcodeType, decimal? Quantity, Guid? UomId,
    [property: JsonRequired] bool IsPrimary, [property: JsonRequired] bool IsActive, string? Description);
public sealed record BarcodeRow(Guid Id, long Version, Guid PartId, BarcodeValue Value, Readiness Validation, Reference[] Evidence);
public sealed record BarcodeMatch(Part Part, BarcodeRow Barcode, [property: JsonRequired] bool IsSelectable);
