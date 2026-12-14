using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using OpenUI.Inventory;
using OpenUI.Shared;

sealed partial class Fixture
{
    const string GroupRoot = "/api/v1/inventory/item-groups";
    readonly Guid child = Guid.NewGuid();
    readonly List<string> groupKeys = [];
    bool weak;
    JsonElement sent;
    PartGroup? savedGroup;
    PartGroup Current => savedGroup ?? new(Id, 4, "MAT", "Materials", null, Group, true);

    async Task<HttpResponseMessage> GroupResponseAsync(HttpRequestMessage request, string path, object part, CancellationToken ct)
    {
        var detail = $"{GroupRoot}/{Id}";
        if (request.Method == HttpMethod.Get)
        {
            if (path == detail || path == $"{GroupRoot}/{child}" || path == $"{GroupRoot}/{Group}")
            {
                var row = path == detail ? Current : path.EndsWith(child.ToString())
                    ? new PartGroup(child, 4, "CH", "Child group", null, Id, true)
                    : new PartGroup(Group, 4, "OLD", "Previous", null, null, false);
                var response = Json(row);
                response.Headers.ETag = new($"\"{row.Version}\"", weak);
                return response;
            }
            var q = QueryHelpers.ParseQuery(LastQuery);
            Check(q["pageSize"] == "25", "Bounded pages");
            int page = int.Parse(q["page"].Single()!);
            HttpResponseMessage Page(object row) => Json(new { items = new[] { row }, page, pageSize = 25, hasMore = page < 3 });
            if (path == GroupRoot)
            {
                if (!BrowserMode) Check(q["search"] == "A+B" && q["includeInactive"] == "true" && page == 2, "Search contract");
                return Page(Current);
            }
            if (path == GroupRoot + "/tree")
            {
                if (!q.ContainsKey("parentId")) return Page(Current with { Name = "Top group", ParentId = null });
                if (!BrowserMode) Check(q["parentId"] == Id.ToString() && q["includeInactive"] == "true" && page == 2, "Children contract");
                if (q["parentId"] == Id.ToString()) return Page(new PartGroup(child, 4, "CH", "Child group", null, Id, true));
                return Json(new { items = Array.Empty<object>(), page, pageSize = 25, hasMore = false });
            }
            if (path.EndsWith("/affected-parts"))
            {
                if (!BrowserMode) Check(path == detail + "/affected-parts" && page == 2, "Impact contract");
                return Page(part);
            }
            throw new Exception(path);
        }
        var create = path == GroupRoot;
        var archive = path.EndsWith("/archive");
        Check(request.Method == (create || archive ? HttpMethod.Post : HttpMethod.Put), "Group verb");
        if (!BrowserMode) Check(create || path == detail + (archive ? "/archive" : ""), "Group path");
        Check(request.Headers.IfMatch.ToString() == (create ? "" : $"\"{Current.Version}\""), "Strong If-Match");
        groupKeys.Add(request.Headers.GetValues("Idempotency-Key").Single());
        sent = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
        var fields = archive ? "reason" : "code name description parentId isActive";
        Check(fields.Split(' ').ToHashSet().SetEquals(sent.EnumerateObject().Select(x => x.Name)), "Exact group body");
        var input = sent.GetProperty(archive ? "reason" : "name").GetString();
        var status = BrowserMode ? input switch { "Invalid" => 422, "Conflict" => 412, "Duplicate" => 409, _ => 200 } : Status;
        if (status >= 400) return Json(new { field = archive ? "reason" : "name", detail = "Review value" }, status);
        savedGroup = archive ? Current with { IsActive = false, Version = Current.Version + 1 }
            : sent.Deserialize<PartGroup>(JsonSerializerOptions.Web)! with { Id = Id, Version = Current.Version + 1 };
        var result = Json(savedGroup, create ? 201 : 200);
        result.Headers.ETag = new($"\"{Current.Version}\"");
        return result;
    }

    string? malformedPath;
    object malformedPage = new { };
    async Task CheckMalformedPagesAsync(PartGroupQueries queries)
    {
        var failures = new List<string>();
        var row = new { id = Group, code = "OLD", name = "Previous" };
        foreach (var suffix in new[] { "/options", "/hydrate", "/tree", $"/{Id}/affected-parts" })
        {
            malformedPath = GroupRoot + suffix;
            foreach (var body in new object[] { new { }, new { items = (object?)null }, new { items = new object?[] { null } }, new { items = new[] { row, row } } })
            {
                malformedPage = body;
                try
                {
                    if (suffix == "/tree") await queries.ChildrenAsync(null, 1, true);
                    else if (suffix.EndsWith("affected-parts")) await queries.AffectedAsync(Id, 1);
                    else await queries.ParentsAsync(null, Group, null, 1);
                    failures.Add(suffix + " accepted malformed page");
                }
                catch (JsonException) { }
                catch (Exception e) { failures.Add(suffix + ": " + e.GetType().Name); }
            }
        }
        malformedPath = null;
        malformedPage = new { };
        Check(failures.Count == 0, string.Join(", ", failures));
        Console.WriteLine("PASS: malformed options, hydration, tree and impact pages raise recoverable JSON errors");
    }

    public async Task CheckGroupsAsync(ApiSession api)
    {
        var queries = new PartGroupQueries(api);
        await CheckMalformedPagesAsync(queries);
        var commands = new PartGroupCommands(api);
        var original = await queries.DetailAsync(Id);
        weak = true;
        try { await queries.DetailAsync(Id); throw new Exception("Accepted weak ETag"); }
        catch (JsonException) { }
        weak = false;
        var parents = await queries.ParentsAsync(Id, Group, "B & C", 1);
        Check(parents.Items.All(x => x.Id != Id) && parents.Items.Any(x => x.Code == "OLD" && !x.Enabled), "Exclude self and hydrate inactive");
        var missing = Guid.NewGuid();
        parents = await queries.ParentsAsync(null, missing, "", 2);
        Check(parents.Page == 2 && parents.Items.Any(x => x.Code == "NEXT") && parents.Items.Any(x => x.Id == missing && !x.Enabled), "Paged lookup and missing selection");
        var draft = new GroupDraft(original) { Code = " mat ", Name = " Materials ", Description = " " };
        await commands.SaveAsync(draft);
        draft.ParentId = Id;
        await commands.SaveAsync(draft);
        draft.ParentId = null;
        draft.IsActive = false;
        await commands.SaveAsync(draft);
        draft.Reason = "  ";
        await commands.ArchiveAsync(draft);
        draft.Reason = new string('x', 501);
        await commands.ArchiveAsync(draft);
        Check(groupKeys.Count == 0, "No-op, self, deactivation and reason guards");
        draft = new(original with { IsActive = false }) { Name = "Edited" };
        Status = 422;
        await commands.SaveAsync(draft);
        await commands.SaveAsync(draft);
        Check(draft.Issue?.Field == "name" && draft.Name == "Edited" && !sent.GetProperty("isActive").GetBoolean() && groupKeys.Count == 2 && groupKeys.Distinct().Count() == 1, "Inactive and replay");
        draft.IsActive = true;
        Status = 412;
        await commands.SaveAsync(draft);
        await commands.SaveAsync(draft);
        Check(draft.Conflict && draft.Name == "Edited" && sent.GetProperty("isActive").GetBoolean() && groupKeys.Count == 3 && groupKeys[2] != groupKeys[1], "Explicit reactivation and stale guard");
        draft = new(original) { Reason = "Retired" };
        Status = 409;
        await commands.ArchiveAsync(draft);
        Check(draft.Issue?.Field == "reason" && draft.Reason == "Retired", "Archive preserves conflict");
        Status = 200;
        Check(await commands.ArchiveAsync(draft) == Id && !Current.IsActive && groupKeys[^1] == groupKeys[^2], "Archive replay");
        Check(await commands.SaveAsync(new(Current) { Name = "Changed" }) == Id && !Current.IsActive, "Edit inactive");
        Check(await commands.SaveAsync(new() { Code = "NEW", Name = "New" }) == Id && Current.IsActive, "Create");
        savedGroup = null;
        Console.WriteLine("PASS: Group lookup, strong tags, guards, inactive edit/reactivation, archive, replay and 422/409/412");
    }
    static void Check(bool ok, string scenario) { if (!ok) throw new Exception(scenario); }
}
