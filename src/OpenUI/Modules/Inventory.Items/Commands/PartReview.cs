using System.Net;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

// One instance per page and Part. An uncertain write belongs to the reviewed version, not a button click.
public sealed class PartReview(ApiSession api, Guid id)
{
    const string Activate = "Inventory.Items.Activate";
    readonly string path = $"/api/v1/inventory/parts/{id}";
    readonly PartQueries parts = new(api);
    (long Version, Guid Key)? pending;
    bool allowed;
    public Part? Saved { get; private set; }
    public string? Company { get; private set; }
    public string? Error { get; private set; }
    public bool Busy { get; private set; }
    public bool Confirming { get; private set; }
    public bool CanReview => !Busy && Eligible;
    bool Eligible => allowed && Saved is { SetupStatus: "Draft", Validation: { IsReady: true, Issues.Length: 0 } };

    public void Cancel() => Confirming = false;
    public Task RefreshAsync() => CheckAsync(null);
    public Task ReviewAsync() => CanReview && !Confirming ? CheckAsync(Saved) : Task.CompletedTask;

    async Task CheckAsync(Part? previous)
    {
        if (Busy) return;
        Busy = true;
        Error = null;
        Confirming = false;
        try
        {
            await LoadAsync();
            if (previous == null || Saved == null) return;
            if (!Matches(previous, Saved)) Error = "The Part changed. Review the updated version before activating.";
            else Confirming = Eligible;
        }
        finally { Busy = false; }
    }

    static bool Matches(Part a, Part b) => a.Id == b.Id && a.Version == b.Version && a.SetupStatus == b.SetupStatus &&
        a.PartNumber == b.PartNumber && a.Name == b.Name;

    async Task LoadAsync(Part? activated = null)
    {
        allowed = false;
        Saved = activated;
        try
        {
            if (!await api.AllowsAsync("Inventory.Items.Read")) throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
            Company = await api.CompanyAsync();
            var loaded = await parts.DetailAsync(id);
            using var request = new HttpRequestMessage(HttpMethod.Post, path + "/validate") { Content = JsonContent.Create(new { }) };
            using var response = await api.SendAsync(request);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<Part>();
            if (response.StatusCode != HttpStatusCode.OK || result == null || result.Validation?.Issues == null ||
                result.Validation.Issues.Any(issue => issue == null)) throw new JsonException();
            if (!Matches(loaded, result) || loaded.Version <= 0 || loaded.Id == Guid.Empty ||
                activated != null && (loaded.Version < activated.Version || loaded.Version == activated.Version && !Matches(activated, loaded)))
            {
                Error += " The Part changed during validation. Refresh and review again.";
                return;
            }
            if (pending?.Version != loaded.Version) pending = null;
            allowed = await api.AllowsAsync(Activate);
            Saved = loaded with { Validation = result.Validation };
        }
        catch (Exception e) when (ApiSession.Error(e) != null)
        {
            Error += $" Refresh failed. {ApiSession.Error(e)}";
        }
    }

    public async Task ConfirmAsync()
    {
        if (!Confirming || !CanReview || Saved is not { } reviewed) return;
        Busy = true;
        Confirming = false;
        allowed = false;
        Error = null;
        try
        {
            if (!await api.AllowsAsync("Inventory.Items.Read") || !await api.AllowsAsync(Activate))
            {
                Error = "Activation permission required. Refresh and review again.";
                return;
            }
            pending ??= (reviewed.Version, Guid.NewGuid());
            using var request = new HttpRequestMessage(HttpMethod.Post, path + "/activate") { Content = JsonContent.Create(new { }) };
            request.Headers.IfMatch.Add(new($"\"{reviewed.Version}\""));
            request.Headers.Add("Idempotency-Key", pending.Value.Key.ToString());
            using var response = await api.SendAsync(request);
            if (response.IsSuccessStatusCode)
            {
                var active = await PartQueries.TaggedPartAsync(response, id);
                if (active.SetupStatus != "Active" || active.Version <= reviewed.Version || active.Validation?.Issues == null ||
                    active.Validation.Issues.Any(issue => issue == null)) throw new JsonException();
                pending = null;
                await LoadAsync(active);
                return;
            }
            if ((int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
                response.EnsureSuccessStatusCode();
            pending = null;
            Error = response.StatusCode switch
            {
                HttpStatusCode.PreconditionFailed => "The version changed. Review the current Part before confirming again.",
                HttpStatusCode.UnprocessableEntity => "Activation blocked. Review the refreshed issues.",
                _ => $"Activation refused ({(int)response.StatusCode}). Refresh and review the Part."
            };
            try
            {
                var problem = await response.Content.ReadFromJsonAsync<ActivationProblem>();
                if (problem != null) Error += $" {problem.Field} {problem.Code} {problem.Detail} {problem.CorrelationId}";
            }
            catch (JsonException) { /* A missing problem body must not suppress reconciliation. */ }
            if (response.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.UnprocessableEntity) await LoadAsync();
        }
        catch (Exception e) when (ApiSession.Error(e) != null)
        {
            Error = $"{ApiSession.Error(e)} Activation not confirmed. Check status before retrying.";
            await LoadAsync();
        }
        finally { Busy = false; }
    }

    sealed record ActivationProblem(string? Field, string? Code, string? Detail, string? CorrelationId);
}
