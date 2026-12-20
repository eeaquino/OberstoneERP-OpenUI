using System.Net;
using System.Text;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class PartCloneDraft(ApiSession api, Guid id) : IDisposable
{
    public const string Permission = "Inventory.Items.Clone";
    const string Root = "/api/v1/inventory/parts";
    sealed record Intent(string Payload, string Number, string Tag, Guid Key);
    sealed record Failure(string? Field, string? Code, string? Detail, string? CorrelationId);
    Intent? pending;
    bool closed;
    string code = "";
    public Part? Source { get; private set; }
    public string? Company { get; private set; }
    public bool Busy { get; private set; }
    public bool Confirming { get; private set; }
    public bool Uncertain => pending != null;
    public string? Error { get; private set; }
    public bool NumberError { get; private set; }
    public string Number => code.Trim().ToUpperInvariant();
    public string Code
    {
        get => code;
        set
        {
            if (closed || Busy || Uncertain || Confirming) return;
            code = value;
            if (NumberError) { NumberError = false; Error = null; }
        }
    }

    public void Dispose() => closed = true;
    async Task CheckGrantsAsync()
    {
        if (!await api.AllowsAsync("Inventory.Items.Read") || !await api.AllowsAsync(Permission))
            throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
    }

    public async Task ReloadAsync()
    {
        if (closed || Busy || Uncertain) return;
        Busy = true;
        Source = null;
        Error = null;
        Confirming = NumberError = false;
        try
        {
            await CheckGrantsAsync();
            Company = await api.CompanyAsync();
            if (closed) return;
            var part = await new PartQueries(api).DetailAsync(id);
            if (id == Guid.Empty || part.Version <= 0 || string.IsNullOrWhiteSpace(part.PartNumber) || string.IsNullOrWhiteSpace(part.Name) ||
                part.SetupStatus is not ("Draft" or "Active" or "Inactive" or "Archived")) throw new JsonException();
            if (!closed) Source = part;
        }
        catch (Exception e) when (ApiSession.Error(e) != null) { Error = ApiSession.Error(e); }
        finally { Busy = false; }
    }

    public void Cancel() => Confirming = false;
    public void Review()
    {
        if (closed || Busy || Uncertain || Source == null) return;
        Error = code.Trim().Length is < 1 or > 50 ? "Enter 1–50 characters after trimming." :
            Number == Source.PartNumber.Trim().ToUpperInvariant() ? "Choose a different Part number from the source." : null;
        NumberError = Error != null;
        Confirming = !NumberError;
    }

    public Task<Guid?> ConfirmAsync() => SubmitAsync(false);
    public Task<Guid?> RetryAsync() => SubmitAsync(true);

    async Task<Guid?> SubmitAsync(bool retry)
    {
        if (closed || Busy || Source == null || retry != Uncertain || !retry && !Confirming) return null;
        Busy = true;
        Confirming = false;
        Error = null;
        try
        {
            await CheckGrantsAsync();
            if (closed) return null;
            // DetailAsync already checked that the sole strong source ETag equals this quoted version.
            var intent = pending ??= new(JsonSerializer.Serialize(new { code }), Number, $"\"{Source.Version}\"", Guid.NewGuid());
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Root}/{id}/clone") {
                Content = new StringContent(intent.Payload, Encoding.UTF8, "application/json") };
            request.Headers.IfMatch.Add(new(intent.Tag));
            request.Headers.Add("Idempotency-Key", intent.Key.ToString());
            using var response = await api.SendAsync(request);
            if (closed) return null;
            if (!response.IsSuccessStatusCode)
            {
                await RefusedAsync(response, retry);
                return null;
            }
            var result = await response.Content.ReadFromJsonAsync<Part>();
            if (response.StatusCode != HttpStatusCode.Created || result is not { SetupStatus: "Draft", Version: 1, LifecycleStatus: "Active" } ||
                result.Id == Guid.Empty || result.Id == id || result.PartNumber != intent.Number ||
                !SingleHeader(response, "ETag", "\"1\"") || !SingleHeader(response, "Location", $"{Root}/{result.Id}"))
                throw new JsonException();
            if (closed) return null;
            pending = null;
            closed = true;
            return result.Id;
        }
        catch (Exception e) when (ApiSession.Error(e) != null || e is OperationCanceledException or IOException)
        {
            Error = ApiSession.Error(e) ?? "The connection was interrupted.";
            return null;
        }
        finally { Busy = false; }
    }

    static bool SingleHeader(HttpResponseMessage response, string name, string expected) =>
        response.Headers.NonValidated.TryGetValues(name, out var values) && values.Count == 1 && values.ToString() == expected;

    async Task RefusedAsync(HttpResponseMessage response, bool retry)
    {
        var status = response.StatusCode;
        if (status == HttpStatusCode.PreconditionFailed) Source = null;
        // A replay can be denied before the server checks the original receipt.
        if (status is HttpStatusCode.PreconditionFailed or HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or
            HttpStatusCode.PreconditionRequired || !retry && status is (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
            pending = null;
        Error = status == HttpStatusCode.PreconditionFailed ? "Source changed. Reload it and review again." : $"Clone not confirmed ({(int)status}).";
        try
        {
            var problem = await response.Content.ReadFromJsonAsync<Failure>();
            if (problem == null) return;
            if (status == HttpStatusCode.Conflict && problem.Code == "DatabaseConstraintConflict") pending = null;
            NumberError = problem.Field is "partNumber" or "code";
            Error += $" {problem.Field} {problem.Code} {problem.Detail} {problem.CorrelationId}";
        }
        catch (JsonException) { /* Keep the status and recovery action for an empty or malformed problem. */ }
    }
}
