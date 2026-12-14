using System.Net;
using System.Text;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class PartGroupCommands(ApiSession api)
{
    public Task<Guid?> SaveAsync(GroupDraft draft) => SendAsync(draft, archive: false);
    public Task<Guid?> ArchiveAsync(GroupDraft draft) => SendAsync(draft, archive: true);

    async Task<Guid?> SendAsync(GroupDraft draft, bool archive)
    {
        if (draft.Saving || draft.Conflict) return null;
        var saved = draft.Original;
        if (archive)
        {
            if (saved?.IsActive != true || !draft.ValidReason) return null;
        }
        else if (!draft.Dirty || saved != null && (draft.ParentId == saved.Id || saved.IsActive && !draft.IsActive))
            return null;

        draft.Saving = true;
        draft.Issue = null;
        try
        {
            var permission = archive ? GroupPermissions.Archive : saved == null ? GroupPermissions.Create : GroupPermissions.Edit;
            if (!await api.AllowsAsync(permission))
            {
                draft.Issue = new(null, "You don’t have permission for this operation.");
                return null;
            }
            var path = PartGroupQueries.Root;
            if (saved != null) path += $"/{saved.Id}";
            if (archive) path += "/archive";
            object body = archive ? new { reason = draft.Reason.Trim() }
                : new { draft.Code, draft.Name, draft.Description, draft.ParentId, draft.IsActive };
            var payload = JsonSerializer.Serialize(body, JsonSerializerOptions.Web);
            using var request = new HttpRequestMessage(saved == null || archive ? HttpMethod.Post : HttpMethod.Put, path);
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            request.Headers.Add("Idempotency-Key", draft.KeyFor(payload).ToString("N"));
            if (saved != null) request.Headers.IfMatch.Add(new($"\"{saved.Version}\""));
            using var response = await api.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                draft.Conflict = true;
                return null;
            }
            if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                draft.Issue = await response.Content.ReadFromJsonAsync<Problem>() ?? throw new JsonException();
                return null;
            }
            return (await PartGroupQueries.ReadGroupAsync(response, saved?.Id)).Id;
        }
        catch (Exception e) when (ApiSession.Error(e) != null)
        {
            draft.Issue = new(null, ApiSession.Error(e));
            return null;
        }
        finally { draft.Saving = false; }
    }
}
