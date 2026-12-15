using System.Net;
using System.Text;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class RevisionCommands(ApiSession api)
{
    public async Task<Guid?> SaveAsync(RevisionDraft draft)
    {
        if (!draft.CanSave) return null;
        draft.Saving = true;
        draft.Issue = null;
        try
        {
            if (!await api.AllowsAsync(RevisionDraft.Read) || !await api.AllowsAsync(draft.Permission))
                throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
            var original = draft.Original;
            var path = RevisionQueries.Root(draft.Parent.Id);
            if (original != null) path += $"/{original.Id}";
            var method = draft.Action switch { "edit" => HttpMethod.Put, "delete" => HttpMethod.Delete, _ => HttpMethod.Post };
            if (method == HttpMethod.Post && original != null) path += "/" + draft.Action;
            object body = draft.Action switch {
                "new" or "edit" => draft.Fields.Normalized(),
                "clone" => new { code = draft.Fields.RevisionCode.Trim() },
                _ when draft.NeedsReason => new { reason = draft.Reason.Trim() },
                _ => new { }
            };
            // Route and precondition are immutable for this editor. Replay the saved bytes on an uncertain result.
            if (!Equals(draft.Pending?.Body, body))
                draft.Pending = new(body, JsonSerializer.Serialize(body, JsonSerializerOptions.Web), Guid.NewGuid().ToString("N"));
            using var request = new HttpRequestMessage(method, path);
            request.Headers.IfMatch.Add(new($"\"{original?.Version ?? draft.Parent.Version}\""));
            request.Headers.Add("Idempotency-Key", draft.Pending!.Key);
            request.Content = new StringContent(draft.Pending.Payload, Encoding.UTF8, "application/json");
            using var response = await api.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                draft.Conflict = true;
                return null;
            }
            if (response.StatusCode is HttpStatusCode.UnprocessableEntity or HttpStatusCode.Conflict or HttpStatusCode.BadRequest or HttpStatusCode.PreconditionRequired)
            {
                draft.Issue = await response.Content.ReadFromJsonAsync<Problem>() ?? throw new JsonException();
                return null;
            }
            var result = await RevisionQueries.TaggedAsync(response, draft.Parent.Id, draft.Action == "clone" ? null : original?.Id);
            if (draft.Action == "clone" && (result.Id == original!.Id || result.ClonedFromRevisionId != original.Id)) throw new JsonException();
            return result.Id;
        }
        catch (Exception e) when (ApiSession.Error(e) != null)
        {
            draft.Issue = new(null, ApiSession.Error(e));
            return null;
        }
        finally { draft.Saving = false; }
    }
}
