using System.Net;
using System.Text;
using System.Text.Json;
using OpenUI.Shared;

namespace OpenUI.Inventory;

public sealed class PartWarehouseCommands(ApiSession api)
{
    public async Task<Guid?> SaveAsync(PartWarehouseDraft draft)
    {
        if (!draft.CanSave) return null;
        draft.Saving = true;
        draft.Issue = null;
        try
        {
            var fields = draft.Fields with { };
            if (!await api.AllowsAsync(PartWarehouseDraft.Read) || !await api.AllowsAsync(draft.Permission))
                throw new HttpRequestException(null, null, HttpStatusCode.Forbidden);
            var original = draft.Original;
            var path = PartWarehouseQueries.Root(draft.Parent.Id);
            if (original != null) path += $"/{original.Id}";
            // Decimal equality ignores trailing zeroes; preserve the first serialization for equivalent retries.
            if (draft.Pending?.Body != fields)
                draft.Pending = (fields, JsonSerializer.Serialize(fields, JsonSerializerOptions.Web), Guid.NewGuid().ToString("N"));
            var pending = draft.Pending!.Value;
            using var request = new HttpRequestMessage(original == null ? HttpMethod.Post : HttpMethod.Put, path);
            request.Headers.IfMatch.Add(new($"\"{original?.Version ?? draft.Parent.Version}\""));
            request.Headers.Add("Idempotency-Key", pending.Key);
            request.Content = new StringContent(pending.Payload, Encoding.UTF8, "application/json");
            using var response = await api.SendAsync(request);
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                draft.Conflict = true;
                return null;
            }
            if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity or HttpStatusCode.BadRequest or HttpStatusCode.PreconditionRequired)
            {
                var issue = await response.Content.ReadFromJsonAsync<Problem>() ?? throw new JsonException();
                draft.Issue = issue.Field == "warehouseId" ? issue with { Field = "referenceId" } : issue;
                return null;
            }
            return (await PartWarehouseQueries.TaggedAsync(response, draft.Parent.Id, original?.Id)).Id;
        }
        catch (Exception e) when (ApiSession.Error(e) != null)
        {
            draft.Issue = new(null, ApiSession.Error(e));
            return null;
        }
        finally { draft.Saving = false; }
    }
}
