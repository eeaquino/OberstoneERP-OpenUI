using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class BarcodeDraft(ApiSession api, Guid partId, Guid? id) : IDisposable
{
    sealed record Intent(BarcodeValue Value, string Payload, Guid Key, string Tag);
    sealed record Failure(string? Field, string? Code, string? Detail, string? CorrelationId);
    readonly BarcodeQueries queries = new(api);
    Intent? pending;
    BarcodeValue? reviewed;
    bool closed, stale;
    public Part? Parent { get; private set; }
    public BarcodeRow? Original { get; private set; }
    public string[] Types { get; private set; } = [];
    public Results<Choice>? Units { get; private set; }
    public bool UnitAccess { get; private set; }
    public string? UnitError { get; private set; }
    public string? Error { get; private set; }
    public string? Field { get; private set; }
    public bool Busy { get; private set; }
    public bool Confirming => reviewed != null;
    public bool Uncertain => pending != null;
    public bool CanEdit => !closed && !Busy && !stale && !Uncertain && !Confirming && Parent != null;
    public string Code { get; set; } = "";
    public string Type { get; set; } = "";
    public string Quantity { get; set; } = "";
    public Guid? Unit { get; set; }
    public string? Description { get; set; }
    public bool Primary { get; set; }
    public bool Active { get; set; }
    public string UnitSearch { get; set; } = "";
    public void Dispose() => closed = true;

    async Task GrantsAsync()
    {
        if (!await api.AllowsAsync(BarcodeQueries.Read) || !await api.AllowsAsync(id == null ? BarcodeQueries.Create : BarcodeQueries.Edit))
            throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
    }

    public async Task ReloadAsync()
    {
        if (closed || Busy || Uncertain || Confirming) return;
        Busy = true;
        Parent = null;
        Original = null;
        Units = null;
        UnitSearch = "";
        Error = Field = UnitError = null;
        try
        {
            await GrantsAsync();
            var part = await new PartQueries(api).DetailAsync(partId);
            if (part.SetupStatus == "Archived") { Error = "Archived parts are read-only."; return; }
            if (partId == Guid.Empty || part.Version <= 0 || part.SetupStatus is not ("Draft" or "Active" or "Inactive")) throw new JsonException();
            var row = id is Guid key ? await queries.DetailAsync(partId, key) : null;
            Types = await queries.TypesAsync();
            UnitAccess = await api.AllowsAsync("inventory.uoms.read");
            if (closed) return;
            Original = row;
            Code = row?.Value.Barcode ?? "";
            Type = row?.Value.BarcodeType ?? (Types.Contains("Code128") ? "Code128" : Types[0]);
            Quantity = row?.Value.Quantity?.ToString(CultureInfo.InvariantCulture) ?? "";
            Primary = row?.Value.IsPrimary ?? false;
            Active = row?.Value.IsActive ?? true;
            Unit = row?.Value.UomId;
            Description = row?.Value.Description;
            if (UnitAccess) await LoadUnitsAsync(1);
            stale = false;
            Parent = part;
        }
        catch (Exception e) when (ApiSession.Error(e) != null) { Error = ApiSession.Error(e); }
        finally { Busy = false; }
    }

    public async Task SearchAsync(int page)
    {
        if (!CanEdit || !UnitAccess) return;
        Busy = true;
        try { await LoadUnitsAsync(page); }
        finally { Busy = false; }
    }

    async Task LoadUnitsAsync(int page)
    {
        Units = null;
        UnitError = null;
        try
        {
            if (!await api.AllowsAsync("inventory.uoms.read")) throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
            Units = await new PartQueries(api).CatalogAsync("uoms", [Unit], UnitSearch, page);
        }
        catch (Exception e) when (ApiSession.Error(e) != null) { UnitError = ApiSession.Error(e); }
    }

    static BarcodeValue Comparable(BarcodeValue value) => value with { Description = value.Description?.Trim() ?? "" };
    public void Cancel() => reviewed = null;
    public void Review()
    {
        if (!CanEdit) return;
        Error = Field = null;
        void Invalid(string field, string message) { Field = field; Error = message; }
        if (Code.Trim().Length is < 1 or > 100) { Invalid("barcode", "Enter 1–100 characters after trimming."); return; }
        if (!Types.Contains(Type)) { Invalid("barcodeType", "Choose a listed type."); return; }
        if (Description?.Trim().Length > 200) { Invalid("description", "Use at most 200 characters."); return; }
        decimal? quantity = null;
        if (!string.IsNullOrWhiteSpace(Quantity))
        {
            var text = Quantity.Trim();
            if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n) ||
                n is <= 0 or >= 100000000000000m || text.Contains('.') && text.TrimEnd('0').Length - text.IndexOf('.') > 5)
            { Invalid("quantity", "Enter a positive quantity below 100000000000000 with up to four decimal places."); return; }
            if (Parent!.SerialTracking != "None" && decimal.Truncate(n) != n)
            { Invalid("quantity", "Serial tracking requires whole units."); return; }
            quantity = n;
        }
        var value = new BarcodeValue(Code.Trim(), Type, quantity, Unit, Primary, Active, Description?.Trim() ?? "");
        if (Original != null && Comparable(Original.Value) == value) { Error = "Change a field before saving."; return; }
        reviewed = value;
    }

    public Task<Guid?> ConfirmAsync() => SubmitAsync(false);
    public Task<Guid?> RetryAsync() => SubmitAsync(true);

    async Task<Guid?> SubmitAsync(bool retry)
    {
        if (closed || Busy || stale || Parent == null || retry != Uncertain || !retry && reviewed == null) return null;
        Busy = true;
        Error = Field = null;
        try
        {
            await GrantsAsync();
            if (closed) return null;
            // Versions come only from verified strong detail tags. Never refresh them during replay.
            var intent = pending ??= new(reviewed!, JsonSerializer.Serialize(reviewed, JsonSerializerOptions.Web), Guid.NewGuid(),
                $"\"{Original?.Version ?? Parent.Version}\"");
            reviewed = null;
            var path = BarcodeQueries.Path(partId);
            using var request = new HttpRequestMessage(id == null ? HttpMethod.Post : HttpMethod.Put, id == null ? path : $"{path}/{id}") {
                Content = new StringContent(intent.Payload, Encoding.UTF8, "application/json") };
            request.Headers.IfMatch.Add(new(intent.Tag));
            request.Headers.Add("Idempotency-Key", intent.Key.ToString());
            using var response = await api.SendAsync(request);
            if (closed) return null;
            if (!response.IsSuccessStatusCode) { await RefusedAsync(response, retry); return null; }
            var row = await response.Content.ReadFromJsonAsync<BarcodeRow>();
            if (row == null || !BarcodeQueries.Valid(row, partId) || Comparable(row.Value) != intent.Value ||
                !BarcodeQueries.Header(response, "ETag", $"\"{row.Version}\"") ||
                (id == null ? response.StatusCode != HttpStatusCode.Created || row.Version != 1 || !BarcodeQueries.Header(response, "Location", $"{path}/{row.Id}")
                            : response.StatusCode != HttpStatusCode.OK || row.Id != id || row.Version != Original!.Version + 1)) throw new JsonException();
            if (closed) return null;
            pending = null;
            closed = true;
            return row.Id;
        }
        catch (Exception e) when (ApiSession.Error(e) != null || e is OperationCanceledException or IOException)
        {
            Error = ApiSession.Error(e) ?? "Connection interrupted.";
            return null;
        }
        finally { Busy = false; }
    }

    async Task RefusedAsync(HttpResponseMessage response, bool retry)
    {
        int status = (int)response.StatusCode;
        // Auth, routing and key validation can reject a retry before checking the original receipt.
        if (status is 412 or 422 || !retry && status is (400 or 401 or 403 or 404 or 428)) pending = null;
        stale = status == 412 || !retry && status == 428;
        Error = $"Save not confirmed ({status}).";
        try
        {
            if (await response.Content.ReadFromJsonAsync<Failure>() is { } problem)
            {
                if (status == 409 && problem.Code is "Archived" or "DatabaseConstraintConflict")
                {
                    pending = null;
                    stale = problem.Code == "Archived";
                }
                Field = problem.Field;
                Error += $" {problem.Field} {problem.Code} {problem.Detail} {problem.CorrelationId}";
            }
        }
        catch (JsonException) { /* Status still determines recovery for malformed problems. */ }
        if (stale) Error += " Copy your changes, reload and review the current record.";
    }
}
