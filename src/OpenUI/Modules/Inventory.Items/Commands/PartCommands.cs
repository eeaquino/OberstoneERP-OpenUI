using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class PartCommands(ApiSession api)
{
    public async Task<Guid?> SaveAsync(PartDraft draft)
    {
        if (draft.Saving || draft.Conflict || draft.Original != null && !draft.Dirty) return null;
        draft.Saving = true;
        draft.Issue = null;
        try
        {
            const string root = "/api/v1/inventory/parts";
            var saved = draft.Original;
            var payload = JsonSerializer.Serialize<PartFields>(draft.Fields, JsonSerializerOptions.Web);
            using var request = saved == null ? new HttpRequestMessage(HttpMethod.Post, root)
                : new HttpRequestMessage(HttpMethod.Put, $"{root}/{saved.Id}");
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            request.Headers.Add("Idempotency-Key", draft.KeyFor(payload).ToString("N"));
            if (saved != null) request.Headers.IfMatch.Add(new EntityTagHeaderValue($"\"{saved.Version}\""));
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
            var result = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<Part>();
            if (result == null || result.Id == Guid.Empty || saved != null && result.Id != saved.Id) throw new JsonException();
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
