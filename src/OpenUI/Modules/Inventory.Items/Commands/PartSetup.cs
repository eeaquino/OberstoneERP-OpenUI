using System.Net;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public enum SetupAction { Deactivate, ReturnToDraft, Archive }

// One page, one Part. Only a fresh detail read can unlock a stale or uncertain write.
public sealed class PartSetup(ApiSession api, Guid id)
{
    const string Read = "Inventory.Items.Read";
    readonly Dictionary<SetupAction, string> reasons = [];
    readonly HashSet<SetupAction> grants = [];
    (long Version, SetupAction Action, string Body, Guid Key)? pending;
    public Part? Saved { get; private set; }
    public string? Company { get; private set; }
    public string? Error { get; private set; }
    public bool Busy { get; private set; }
    public bool Locked { get; private set; } = true;
    public SetupAction? Confirming { get; private set; }

    static (string Path, string Permission, string Target) Command(SetupAction action) => action switch
    {
        SetupAction.Deactivate => ("deactivate", "Inventory.Items.Deactivate", "Inactive"),
        SetupAction.ReturnToDraft => ("return-to-draft", "Inventory.Items.Edit", "Draft"),
        SetupAction.Archive => ("archive", "Inventory.Items.Archive", "Archived"),
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    public bool Visible(SetupAction action) => grants.Contains(action) && action switch
    {
        SetupAction.Deactivate => Saved?.SetupStatus == "Active",
        SetupAction.ReturnToDraft => Saved?.SetupStatus == "Inactive",
        SetupAction.Archive => Saved?.SetupStatus is "Draft" or "Active" or "Inactive",
        _ => false
    };
    public bool Can(SetupAction action) => !Busy && !Locked && Visible(action);
    public string Reason(SetupAction action) => reasons.GetValueOrDefault(action, "");
    public void SetReason(SetupAction action, string reason)
    {
        if (!Can(action) || action == SetupAction.ReturnToDraft) return;
        reasons[action] = reason;
        Cancel();
    }
    public void Cancel() => Confirming = null;
    public void Review(SetupAction action)
    {
        if (!Can(action) || Confirming != null) return;
        Error = null;
        if (action != SetupAction.ReturnToDraft && Reason(action).Trim().Length is 0 or > 500)
            Error = "Enter a reason of 1–500 characters after trimming.";
        else Confirming = action;
    }

    public async Task ReloadAsync()
    {
        if (Busy) return;
        Busy = true;
        Cancel();
        Error = null;
        try { await LoadAsync(); }
        finally { Busy = false; }
    }

    async Task LoadAsync()
    {
        Locked = true;
        try
        {
            if (!await api.AllowsAsync(Read)) throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
            Company = await api.CompanyAsync();
            var part = await new PartQueries(api).DetailAsync(id);
            if (id == Guid.Empty || part.Version <= 0 || string.IsNullOrWhiteSpace(part.PartNumber) ||
                part.SetupStatus is not ("Draft" or "Active" or "Inactive" or "Archived") ||
                Saved is { } previous && (part.Version < previous.Version || part.Version == previous.Version &&
                    (part.SetupStatus != previous.SetupStatus || part.PartNumber != previous.PartNumber))) throw new JsonException();
            grants.Clear();
            foreach (var action in Enum.GetValues<SetupAction>())
                if (await api.AllowsAsync(Command(action).Permission)) grants.Add(action);
            Saved = part;
            if (pending?.Version != part.Version) pending = null;
            Locked = part.Version == long.MaxValue;
            if (Locked) Error = "The Part version cannot advance.";
        }
        catch (Exception e) when (ApiSession.Error(e) != null)
        {
            Error = $"Refresh failed. {ApiSession.Error(e)}";
        }
    }

    public async Task ConfirmAsync(SetupAction action)
    {
        if (Confirming != action || !Can(action) || Saved is not { } reviewed) return;
        Busy = Locked = true;
        Cancel();
        Error = null;
        var command = Command(action);
        try
        {
            if (!await api.AllowsAsync(Read) || !await api.AllowsAsync(command.Permission))
                throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
            var body = action == SetupAction.ReturnToDraft ? "{}" : JsonSerializer.Serialize(new { reason = Reason(action).Trim() });
            if (pending is not { } retry || retry.Version != reviewed.Version || retry.Action != action || retry.Body != body)
                pending = (reviewed.Version, action, body, Guid.NewGuid());
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/inventory/parts/{id}/{command.Path}")
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };
            request.Headers.IfMatch.Add(new($"\"{reviewed.Version}\""));
            request.Headers.Add("Idempotency-Key", pending.Value.Key.ToString());
            using var response = await api.SendAsync(request);
            if (!response.IsSuccessStatusCode)
            {
                var uncertain = (int)response.StatusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout;
                if (!uncertain) pending = null;
                Locked = response.StatusCode != HttpStatusCode.UnprocessableEntity;
                Error = uncertain ? $"Action not confirmed ({(int)response.StatusCode}). Reload and check status before retrying."
                    : $"Action refused ({(int)response.StatusCode}). " + (Locked ? "Reload and review the Part." : "Check the reason.");
                try
                {
                    var problem = await response.Content.ReadFromJsonAsync<SetupProblem>();
                    if (problem != null) Error += $" {problem.Field} {problem.Code} {problem.Detail} {problem.CorrelationId}";
                }
                catch (JsonException) { /* Keep the HTTP status and recovery guidance. */ }
                return;
            }
            var result = await PartQueries.TaggedPartAsync(response, id);
            if (result.Version != reviewed.Version + 1 || result.SetupStatus != command.Target || result.PartNumber != reviewed.PartNumber ||
                result.LifecycleStatus != reviewed.LifecycleStatus || result.Validation?.Issues == null || result.Validation.Issues.Any(i => i == null))
                throw new JsonException();
            pending = null;
            reasons.Remove(action);
            Saved = result;
            await LoadAsync(); // A replay can describe an earlier success.
        }
        catch (Exception e) when (ApiSession.Error(e) != null)
        {
            Error = $"{ApiSession.Error(e)} Action not confirmed. Reload and check status before retrying.";
        }
        finally { Busy = false; }
    }

    sealed record SetupProblem(string? Field, string? Code, string? Detail, string? CorrelationId);
}
