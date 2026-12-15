using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Inventory;
using OpenUI.Shared;

sealed partial class Fixture
{
    string RevisionRoot => $"/api/v1/inventory/parts/{Id}/revisions";
    readonly Guid first = Guid.NewGuid(), second = Guid.NewGuid();
    const long RevisionVersion = 9007199254740993;
    int revisionCalls, revisionFailure;
    bool weakTag;
    readonly List<(string Method, string Path, string Tag, string Key, string Body)> writes = [];

    async Task<HttpResponseMessage> RevisionResponseAsync(HttpRequestMessage request, string suffix, CancellationToken ct)
    {
        revisionCalls++;
        var q = QueryHelpers.ParseQuery(request.RequestUri!.Query);
        object Row(Guid id, string status, long version = RevisionVersion, Guid? source = null) => new {
            id, partId = Id, revisionCode = id == first ? "ALPHA" : "BETA", specification = "Inspection limits", notes = (string?)null,
            status, version, effectiveFrom = "2030-01-01", effectiveTo = (string?)null, isDefault = true, clonedFromRevisionId = source
        };
        HttpResponseMessage Tagged(object value, long version, int status = 200)
        {
            var response = Json(value, status);
            response.Headers.ETag = new($"\"{version}\"", weakTag);
            return response;
        }
        if (request.Method == HttpMethod.Get)
        {
            if (suffix == "/effective") return q["date"].ToString() switch {
                "2029-01-01" => new HttpResponseMessage(System.Net.HttpStatusCode.OK),
                "2030-01-01" => Json(Row(second, "Released")),
                _ => Json(new { code = "AmbiguousRevision" }, 409)
            };
            if (suffix == "/differences")
            {
                Check(q["leftId"] == first.ToString() && q["rightId"] == second.ToString(), "Difference direction");
                return Json(new[] { new { field = "notes", left = (string?)null, right = "Changed text" } });
            }
            if (suffix == $"/{first}") return Tagged(Row(first, "Draft"), RevisionVersion);
            if (suffix == $"/{second}") return Tagged(Row(second, "Released"), RevisionVersion);
            Check(q["pageSize"] == "25", "Bounded page size");
            int page = int.Parse(q["page"].Single()!);
            if (suffix == $"/{first}/history" || suffix == $"/{second}/history")
                return Json(new { page, pageSize = 25, hasMore = page < 3, items = new[] { new {
                    id = group, revisionId = suffix.StartsWith($"/{first}") ? first : second, fromStatus = "InReview", toStatus = "Draft",
                    reason = "Adjust dimensions", actorId = family, at = "2026-04-12T00:00:00Z" } } });
            Check(suffix == "", "Unknown GET " + suffix);
            if (page == 2 && !BrowserMode) Check(q["search"] == "A+B", "Encoded revision filter");
            return Json(new { page, pageSize = 25, hasMore = page < 3, items = new[] { page == 1 ? Row(first, "Draft") : Row(second, "Released") } });
        }
        var body = await request.Content!.ReadAsStringAsync(ct);
        writes.Add((request.Method.Method, suffix, request.Headers.IfMatch.ToString(), request.Headers.GetValues("Idempotency-Key").Single(), body));
        if (BrowserMode && body.Contains("Conflict")) { FailReload = true; return Json(new { }, 412); }
        if (revisionFailure == 1) throw new TaskCanceledException();
        if (revisionFailure != 0) return Json(new { field = "revisionCode", code = "DuplicateRevisionCode" }, revisionFailure);
        bool create = suffix == "" || suffix.EndsWith("/clone");
        var result = suffix.Split('/').Last() switch {
            "submit" => "InReview", "approve" => "Approved", "reject" => "Rejected", "release" => "Released", "obsolete" => "Obsolete", _ => "Draft"
        };
        long next = create ? 1 : RevisionVersion + 1;
        return Tagged(Row(create ? second : first, result, next, suffix.EndsWith("/clone") ? first : null), next, create ? 201 : 200);
    }

    public async Task CheckRevisionsAsync(HttpClient browser, ApiSession api)
    {
        var root = $"/parts/{Id}/revisions";
        Check((await browser.GetStringAsync($"/parts/{Id}")).Contains(root), "Part detail must link to revisions");
        var list = await browser.GetStringAsync(root + $"?search=A%2BB&page=2&leftId={first}");
        Check(list.Contains("ALPHA") && list.Contains("BETA") && list.Contains("A%2BB") && list.Contains("page=3") && list.Contains($"leftId={first}") && list.Contains($"rightId={second}"), "Cross-page comparison links");
        var comparison = await browser.GetStringAsync(root + $"?leftId={first}&rightId={second}");
        Check(comparison.Contains("Changed text") && comparison.Contains("ALPHA") && comparison.Contains("BETA"), "Differences with labels");
        Check((await browser.GetStringAsync(root + "?date=2029-01-01")).Contains("No effective"), "Empty 200 effective lookup");
        Check((await browser.GetStringAsync(root + "?date=2030-01-01")).Contains("BETA"), "Explicit date lookup");
        var detail = await browser.GetStringAsync(root + $"/{first}?page=2");
        Check(detail.Contains("Adjust dimensions") && detail.Contains("page=3") && detail.Contains($"/{first}/edit") && !detail.Contains($"/{first}/release"), "SSR history and status filtering");
        var before = revisionCalls;
        foreach (var route in new[] { "/new", $"/{first}/delete", $"/{first}/edit", $"/{first}/return-to-draft" })
            Check((await browser.GetStringAsync(root + route)).Contains("<!--Blazor:") && revisionCalls == before, "Interactive-only " + route);
        Console.WriteLine("PASS: Part revisions SSR, cross-page comparison, effective date, history and interactive boundary");
        var queries = new RevisionQueries(api);
        weakTag = true;
        try { await queries.DetailAsync(Id, first); throw new Exception("Accepted weak revision tag"); }
        catch (JsonException) { }
        weakTag = false;
        var saved = await queries.DetailAsync(Id, first);
        var part = await new PartQueries(api).DetailAsync(Id);
        var commands = new RevisionCommands(api);
        using var restricted = new ApiSession(new HttpClient(this, false) { BaseAddress = browser.BaseAddress },
            new FixtureUser(Secret, ["Inventory.Items.Read", "Inventory.Items.Edit", "Inventory.Items.Revision.Edit"]));
        var submit = new RevisionDraft(part, saved, "submit");
        Check(await new RevisionCommands(restricted).SaveAsync(submit) == null && writes.Count == 0, "Exact grant required");
        foreach (var (action, from, grant, verb, fields) in new[] {
            ("new", "", "Create", "POST", "effectiveFrom effectiveTo isDefault notes revisionCode specification"),
            ("edit", "Draft", "Edit", "PUT", "effectiveFrom effectiveTo isDefault notes revisionCode specification"),
            ("clone", "Obsolete", "Clone", "POST", "code"), ("submit", "Draft", "Submit", "POST", ""),
            ("approve", "InReview", "Approve", "POST", ""), ("reject", "InReview", "Reject", "POST", "reason"),
            ("return-to-draft", "Rejected", "ReturnToDraft", "POST", "reason"), ("release", "Approved", "Release", "POST", ""),
            ("obsolete", "Released", "Obsolete", "POST", "reason"), ("delete", "Draft", "Delete", "DELETE", "reason") })
        {
            var draft = new RevisionDraft(part, action == "new" ? null : saved with { Status = from }, action);
            Check(draft.Permission == "Inventory.Items.Revision." + grant, "Grant " + action);
            if (fields != "") Check(!draft.CanSave, "Blank, clean or unconfirmed " + action);
            draft.Fields.RevisionCode = "C";
            draft.Fields.EffectiveFrom = new(2030, 1, 1);
            draft.Reason = new string('x', 501);
            if (fields == "reason") Check(!draft.CanSave, "Reason length");
            draft.Reason = "Correction";
            if (action == "delete") Check(!draft.CanSave, "Require delete confirmation");
            draft.Confirmed = true;
            var result = await commands.SaveAsync(draft);
            Check(result == (action is "new" or "clone" ? second : first), "Result ID " + action);
            var w = writes.Last();
            var suffix = action == "new" ? "" : $"/{first}" + (verb == "POST" ? "/" + action : "");
            Check(w.Method == verb && w.Path == suffix && w.Tag == $"\"{(action == "new" ? part.Version : RevisionVersion)}\"", "Route and tag " + action);
            var payload = JsonSerializer.Deserialize<JsonElement>(w.Body);
            Check(string.Join(' ', payload.EnumerateObject().Select(p => p.Name).Order()) == fields, "Body " + action);
            if (fields.StartsWith("effective")) Check(payload.GetProperty("effectiveFrom").GetString() == "2030-01-01" && payload.GetProperty("isDefault").GetBoolean(), "Full save");
        }
        Check(writes.Select(w => w.Key).Distinct().Count() == 10, "Separate command keys");
        Check(!new RevisionDraft(part, saved with { Status = "Released" }, "edit").Allowed &&
            !new RevisionDraft(part, saved with { Status = "Released" }, "return-to-draft").Allowed &&
            !new RevisionDraft(part with { SetupStatus = "Archived" }, saved, "clone").Allowed &&
            new RevisionDraft(part with { SetupStatus = "Archived" }, saved, "delete").Allowed, "Immutable and archive guards");
        var edit = new RevisionDraft(part, saved, "edit");
        edit.Fields.Notes = "My work";
        revisionFailure = 1;
        await commands.SaveAsync(edit);
        Check(edit.Issue != null && edit.Dirty, "Lost response");
        revisionFailure = 422;
        await commands.SaveAsync(edit);
        Check(writes[^1] == writes[^2] && edit.Issue?.Field == "revisionCode", "Exact replay and validation");
        edit.Fields.Notes = "Corrected";
        revisionFailure = 412;
        await commands.SaveAsync(edit);
        var count = writes.Count;
        await commands.SaveAsync(edit);
        Check(edit.Conflict && edit.Fields.Notes == "Corrected" && writes.Count == count && writes[^1].Key != writes[^2].Key, "New key on change and blocked stale retry");
        revisionFailure = 0;
        Console.WriteLine("PASS: revision grants, all ten write contracts, strong tags, immutable states, confirmation, replay and stale draft safety");
    }
}
