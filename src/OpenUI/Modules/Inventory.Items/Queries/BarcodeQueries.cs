using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Shared;
using System.Text.Json;
using System.Net;

namespace OpenUI.Inventory;

public sealed class BarcodeQueries(ApiSession api)
{
    public const string Read = "Inventory.Items.Read", Create = "Inventory.Items.Barcodes.Create", Edit = "Inventory.Items.Barcodes.Edit";
    const string Root = "/api/v1/inventory/parts";
    internal static string Path(Guid partId) => $"{Root}/{partId}/barcodes";

    internal static bool Valid(BarcodeRow? row, Guid partId) => row is { Version: > 0, Validation.Issues: not null, Evidence: not null,
        Value.Barcode.Length: > 0 and <= 100, Value.BarcodeType.Length: > 0 } && row.PartId == partId && partId != Guid.Empty && row.Id != Guid.Empty
        && !row.Evidence.Contains(null) && !row.Validation.Issues.Contains(null);

    internal static bool Header(HttpResponseMessage response, string name, string expected) =>
        response.Headers.NonValidated.TryGetValues(name, out var values) && values.Count == 1 && values.ToString() == expected;

    async Task<T> GetAsync<T>(string url, Func<T,string>? tag = null)
    {
        if (!await api.AllowsAsync(Read)) throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        using var response = await api.SendAsync(request);
        var result = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<T>();
        if (response.StatusCode != HttpStatusCode.OK || result == null || tag != null && !Header(response, "ETag", tag(result))) throw new JsonException();
        return result;
    }

    public async Task<BarcodeMatch> ScanAsync(string code)
    {
        var match = await GetAsync<BarcodeMatch>(QueryHelpers.AddQueryString(Root + "/by-barcode", "barcode", code));
        if (match.Part is not { Version: > 0, SetupStatus: "Active" or "Draft" or "Inactive", Validation.Issues: not null, Evidence: not null }
            || match.Part.Validation.Issues.Contains(null) || match.Part.Evidence.Contains(null) || !Valid(match.Barcode, match.Part.Id)
            || !match.Barcode.Value.IsActive || match.Barcode.Value.Barcode != code || match.IsSelectable &&
            (match.Part.SetupStatus != "Active" || match.Part.Validation?.IsReady != true || !match.Barcode.Validation.IsReady)) throw new JsonException();
        return match;
    }

    public async Task<Results<BarcodeRow>> PageAsync(Guid partId, string? search, int page)
    {
        var result = await GetAsync<Results<BarcodeRow>>(PartQueries.SearchUrl(Path(partId), search, page, true));
        PartQueries.ValidateRows(result.Items, x => x.Id);
        if (result.Page != Math.Max(page, 1) || result.Items.Any(x => !Valid(x, partId))) throw new JsonException();
        return result;
    }

    public async Task<BarcodeRow> DetailAsync(Guid partId, Guid id)
    {
        var row = await GetAsync<BarcodeRow>($"{Path(partId)}/{id}", x => $"\"{x.Version}\"");
        return Valid(row, partId) && row.Id == id ? row : throw new JsonException();
    }

    sealed record Metadata(string[] BarcodeTypes);
    public async Task<string[]> TypesAsync()
    {
        var types = (await GetAsync<Metadata>(Root + "/metadata")).BarcodeTypes;
        return types is { Length: > 0 } && !types.Any(string.IsNullOrWhiteSpace) ? types : throw new JsonException();
    }
}
