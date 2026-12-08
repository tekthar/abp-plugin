using System.Text.Json;
using AbpPlugin.Packaging;

namespace AbpPlugin.Hosting;

/// <summary>How an upgrade runs (<see cref="PluginManager.UpgradeAsync(string, string, PluginUpgradeOptions, CancellationToken)"/>).</summary>
public sealed record PluginUpgradeOptions
{
    public static readonly PluginUpgradeOptions ByAdmin = new();

    /// <summary>
    /// An update the site takes by itself, on its admins' earlier word rather than now (docs/adr/0003). It's taken only
    /// when it's newer, not held, signed with one of the server's release keys or countersigned by an authority the site
    /// trusts (<see cref="PluginTrust.MayTakeUnattended"/>), and asks for nothing the installed version didn't: nothing new
    /// or changed in its manifest (<see cref="PluginManifestChanges.AsksMore"/>), and no migration, endpoint, recurring
    /// job, event handled, seeder or extension point implemented that the installed one hadn't, nor a page check it
    /// dropped. Otherwise it waits for an admin: <see cref="PluginUpdateWaitsException"/>, the version isn't held, and no
    /// other server has tried it. Taken, the row it returns says which signature let it in
    /// (<see cref="PluginInstallation.SignatureKind"/> <c>release</c> or <c>marketplace</c>, with its keys), for the host's audit.
    /// </summary>
    public bool Unattended { get; init; }

    /// <summary>The version the caller decided to take; a package of another version is refused.</summary>
    public string? ExpectedVersion { get; init; }
}

/// <summary>Something a plugin's new version asks for that its installed one didn't (<see cref="PluginAsks"/>).</summary>
/// <param name="Kind">What it is, one of <see cref="PluginAsks"/>.</param>
/// <param name="Where">The manifest's section or path it's in, or the registration's kind.</param>
/// <param name="Item">Which: a module, an entry's key, a job's or endpoint's name; null when the whole of it is meant.</param>
public sealed record PluginAsk(string Kind, string Where, string? Item = null)
{
    public override string ToString() => Kind switch
    {
        PluginAsks.NotCountersigned => "it isn't countersigned by an authority the site trusts, nor signed with one of the server's release keys",
        PluginAsks.Held => $"it's held: {Item}",
        PluginAsks.System => "it becomes a system plugin",
        PluginAsks.Module => $"it requires '{Item}'",
        PluginAsks.WebPart => "it adds a part that runs in the browser",
        PluginAsks.ServerPart => "it adds a part that runs on the server",
        PluginAsks.Migrations => "it changes its tables (adds migrations)",
        PluginAsks.Jobs => $"it adds the recurring job {Item}",
        PluginAsks.PublicEndpoints => $"it adds the public endpoint {Item}",
        PluginAsks.Endpoints => $"it adds the endpoint {Item}",
        PluginAsks.Events => $"it handles {Item}",
        PluginAsks.Seeders => $"it adds the seeder {Item}",
        PluginAsks.PageChecks => $"it no longer checks who sees the page {Item}",
        PluginAsks.Extensions => $"it implements {Item}",
        PluginAsks.TurnsOn => $"it turns on {Where}",
        PluginAsks.Changes => $"it changes {Where}",
        _ => Item is null ? $"it adds {Where}" : $"it adds '{Item}' to {Where}",
    };
}

/// <summary>What <see cref="PluginAsk.Kind"/> says, for a host to put in its own words.</summary>
public static class PluginAsks
{
    /// <summary>
    /// The package is neither countersigned (<see cref="PluginSignatureKinds.Marketplace"/>) nor signed with a release key
    /// (<see cref="PluginSignatureKinds.Release"/>): a publisher's key alone, an unknown one, or none.
    /// </summary>
    public const string NotCountersigned = "not-countersigned";

    /// <summary>The version is held (a server couldn't take it, or an admin went back from it); the item is why.</summary>
    public const string Held = "held";

    /// <summary><c>system</c> turns on.</summary>
    public const string System = "system";

    /// <summary>A module or plugin it requires that the installed version didn't.</summary>
    public const string Module = "module";

    public const string WebPart = "web-part";

    public const string ServerPart = "server-part";

    /// <summary>A section of the manifest, or an entry in one, that the installed version hadn't.</summary>
    public const string Section = "section";

    /// <summary>A flag in a section that was off and is on.</summary>
    public const string TurnsOn = "turns-on";

    /// <summary>A value in a section that changed or went, other than words people read and the order of things.</summary>
    public const string Changes = "changes";

    public const string Migrations = "migrations";

    public const string Jobs = "jobs";

    public const string PublicEndpoints = "public-endpoints";

    /// <summary>An endpoint for signed-in callers.</summary>
    public const string Endpoints = "endpoints";

    /// <summary>An event it now handles.</summary>
    public const string Events = "events";

    /// <summary>A seeder, which writes data as the version comes in.</summary>
    public const string Seeders = "seeders";

    /// <summary>A page's own check on who sees it, gone.</summary>
    public const string PageChecks = "page-checks";

    public const string Extensions = "extensions";
}

/// <summary>
/// An update that waits for an admin: taken unattended, it asks for more than the installed version did. The plugin
/// stays on the installed version, which isn't marked; the version isn't held either, so an admin can take it.
/// </summary>
public sealed class PluginUpdateWaitsException(string name, string version, IReadOnlyList<PluginAsk> asks)
    : PluginException($"'{name}' {version} waits for an admin: {string.Join("; ", asks)}.")
{
    public string Version { get; } = version;

    public IReadOnlyList<PluginAsk> Asks { get; } = asks;
}

/// <summary>
/// What a plugin's new manifest asks for that its installed one didn't. A section of the manifest is compared as JSON,
/// strictly: whatever isn't the same, fewer entries, or other words for people counts.
/// <list type="bullet">
/// <item>An entry of a list of objects is matched by its identity (its <c>key</c>, else <c>id</c>, <c>name</c> or
/// <c>slot</c>, else the whole entry): one the installed list hadn't counts, one it had is compared in turn, and one
/// gone doesn't count.</item>
/// <item>A list of plain values (permissions, record types) counts when it gained or lost any.</item>
/// <item>A value that changed, or went, counts, except the words people read and the order things come in
/// (<see cref="Wording"/>); a flag that turns on is said as such.</item>
/// <item>The personal-data map's entries (<see cref="WholeEntries"/>) are compared whole, so a changed purpose, kind or
/// time kept counts as new, and one gone, or the map gone, counts too.</item>
/// <item>Names are compared ignoring case, as hosts read them; an object naming one property twice, in any case, counts,
/// since which of the two a host reads isn't known.</item>
/// <item>Sections that only describe the plugin (<see cref="Describing"/>) aren't compared.</item>
/// </list>
/// </summary>
public static class PluginManifestChanges
{
    /// <summary>Top-level sections that only describe the plugin.</summary>
    public static readonly IReadOnlySet<string> Describing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "description", "summary", "icon", "homepage", "license", "keywords", "docs",
    };

    /// <summary>Values that are words people read, or where things go on the page: changing them asks for nothing.</summary>
    public static readonly IReadOnlySet<string> Wording = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "title", "description", "summary", "label", "name", "hint", "help", "placeholder", "icon", "color", "weight", "order",
        "width", "height", "outward", "inward",
    };

    /// <summary>Sections whose entries are compared whole: what a plugin keeps about people (Guard's map).</summary>
    public static readonly IReadOnlySet<string> WholeEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "guard.personal-data@1",
    };

    private static readonly string[] Identities = ["key", "id", "name", "slot"];

    public static List<PluginAsk> AsksMore(PluginManifest installed, PluginManifest next)
    {
        List<PluginAsk> asks = [];
        if (next.IsSystem && !installed.IsSystem)
        {
            asks.Add(new PluginAsk(PluginAsks.System, "system"));
        }

        HashSet<string> modules = new(installed.Requires.Keys.Select(PluginKeys.CurrentRequirement), StringComparer.OrdinalIgnoreCase);
        foreach (string module in next.Requires.Keys.Select(PluginKeys.CurrentRequirement).Where(m => !modules.Contains(m)).Order(StringComparer.Ordinal))
        {
            asks.Add(new PluginAsk(PluginAsks.Module, "requires", module));
        }

        if (next.Web is not null && installed.Web is null)
        {
            asks.Add(new PluginAsk(PluginAsks.WebPart, "web"));
        }

        if (next.Server is not null && installed.Server is null)
        {
            asks.Add(new PluginAsk(PluginAsks.ServerPart, "server"));
        }

        foreach ((string name, JsonElement value) in next.Contributions.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (Describing.Contains(name))
            {
                continue;
            }

            Compare(name, Find(installed.Contributions, name), value, WholeEntries.Contains(name), asks);
        }

        // A section the installed version had and the new one hasn't: less, unless it held something that limited it, or
        // said what the plugin keeps about people.
        foreach ((string name, JsonElement value) in installed.Contributions.OrderBy(c => c.Key, StringComparer.Ordinal))
        {
            if (!Describing.Contains(name) && Find(next.Contributions, name) is null && !IsEmpty(value)
                && (value.ValueKind == JsonValueKind.Object || WholeEntries.Contains(name)))
            {
                asks.Add(new PluginAsk(PluginAsks.Changes, name));
            }
        }

        // The same section twice, in two cases: which one a host reads isn't known.
        foreach (IGrouping<string, string> twice in next.Contributions.Keys.GroupBy(k => k, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
        {
            asks.Add(new PluginAsk(PluginAsks.Changes, twice.Key));
        }

        return asks;
    }

    private static JsonElement? Find(Dictionary<string, JsonElement> sections, string name) =>
        sections.FirstOrDefault(c => string.Equals(c.Key, name, StringComparison.OrdinalIgnoreCase)) is { Key: not null } found ? found.Value : null;

    private static void Compare(string where, JsonElement? before, JsonElement after, bool whole, List<PluginAsk> asks)
    {
        if (before is not { } was || was.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (!IsEmpty(after))
            {
                asks.Add(after.ValueKind == JsonValueKind.True ? new PluginAsk(PluginAsks.TurnsOn, where) : new PluginAsk(PluginAsks.Section, where));
            }

            return;
        }

        switch (after.ValueKind)
        {
            case JsonValueKind.Array when IsListOfValues(after) && (was.ValueKind != JsonValueKind.Array || IsListOfValues(was)):
                HashSet<string> had = was.ValueKind == JsonValueKind.Array ? [.. was.EnumerateArray().Select(Canonical)] : [];
                HashSet<string> has = [.. after.EnumerateArray().Select(Canonical)];
                foreach (JsonElement item in after.EnumerateArray().Where(i => !had.Contains(Canonical(i))))
                {
                    asks.Add(new PluginAsk(PluginAsks.Section, where, item.ValueKind == JsonValueKind.String ? item.GetString() : item.GetRawText()));
                }

                if (had.Any(h => !has.Contains(h)))
                {
                    asks.Add(new PluginAsk(PluginAsks.Changes, where));
                }

                break;
            case JsonValueKind.Array:
                List<JsonElement> old = was.ValueKind == JsonValueKind.Array ? [.. was.EnumerateArray()] : [];
                foreach (JsonElement item in after.EnumerateArray())
                {
                    string id = Identity(item, whole);
                    JsonElement? match = old.Select(o => (JsonElement?)o).FirstOrDefault(o => Identity(o!.Value, whole) == id);
                    if (match is null)
                    {
                        asks.Add(new PluginAsk(PluginAsks.Section, where, Describe(item, id)));
                    }
                    else if (!whole)
                    {
                        Compare($"{where}[{Describe(item, id)}]", match, item, whole, asks);
                    }
                }

                // An entry of the personal-data map gone: what the plugin keeps would no longer be exported or erased.
                if (whole)
                {
                    HashSet<string> kept = [.. after.EnumerateArray().Select(i => Identity(i, whole))];
                    foreach (JsonElement gone in old.Where(o => !kept.Contains(Identity(o, whole))))
                    {
                        asks.Add(new PluginAsk(PluginAsks.Changes, where, Describe(gone, Identity(gone, whole))));
                    }
                }

                break;
            case JsonValueKind.Object when was.ValueKind == JsonValueKind.Object:
                foreach (IGrouping<string, JsonProperty> twice in after.EnumerateObject().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                {
                    asks.Add(new PluginAsk(PluginAsks.Changes, $"{where}.{twice.Key}"));
                }

                foreach (JsonProperty property in after.EnumerateObject())
                {
                    if (Wording.Contains(property.Name) && property.Value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                    {
                        continue;
                    }

                    Compare($"{where}.{property.Name}", Property(was, property.Name), property.Value, whole, asks);
                }

                foreach (JsonProperty gone in was.EnumerateObject())
                {
                    // A value gone may have limited something ("admin": true, an audience, a "when"): it counts.
                    if (Property(after, gone.Name) is null && !Wording.Contains(gone.Name) && gone.Value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                    {
                        asks.Add(new PluginAsk(PluginAsks.Changes, $"{where}.{gone.Name}"));
                    }
                }

                break;
            case JsonValueKind.True when was.ValueKind != JsonValueKind.True:
                asks.Add(new PluginAsk(PluginAsks.TurnsOn, where));
                break;
            default:
                if (Canonical(after) != Canonical(was))
                {
                    asks.Add(new PluginAsk(PluginAsks.Changes, where));
                }

                break;
        }
    }

    /// <summary>An object's property by its name in any case (the first, when it has it twice).</summary>
    private static JsonElement? Property(JsonElement obj, string name) =>
        obj.EnumerateObject().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).Select(p => (JsonElement?)p.Value).FirstOrDefault();

    /// <summary>A list whose entries are plain values (no objects or lists): compared as a set.</summary>
    private static bool IsListOfValues(JsonElement list) => list.EnumerateArray().All(i => i.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array));

    /// <summary>Nothing to ask for: null, false, an empty string, list or object.</summary>
    private static bool IsEmpty(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => true,
        JsonValueKind.String => value.GetString() is null or "",
        JsonValueKind.Array => value.GetArrayLength() == 0,
        JsonValueKind.Object => !value.EnumerateObject().Any(),
        _ => false,
    };

    private static string Identity(JsonElement item, bool whole)
    {
        if (!whole && item.ValueKind == JsonValueKind.Object)
        {
            foreach (string name in Identities)
            {
                if (Property(item, name) is { } id && id.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                {
                    return $"{name}:{id}";
                }
            }
        }

        return item.ValueKind == JsonValueKind.String ? $"text:{item.GetString()}" : $"json:{Canonical(item)}";
    }

    /// <summary>An entry as people read it: its identity's value, its key, else its JSON, cut short.</summary>
    private static string Describe(JsonElement item, string id)
    {
        if (!id.StartsWith("json:", StringComparison.Ordinal))
        {
            return id[(id.IndexOf(':') + 1)..];
        }

        if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("key", out JsonElement key) && key.ValueKind == JsonValueKind.String)
        {
            return key.GetString()!;
        }

        string json = id["json:".Length..];
        return json.Length <= 80 ? json : json[..79] + "…";
    }

    /// <summary>JSON with each object's properties in name order, so two equal entries read the same.</summary>
    private static string Canonical(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => "{" + string.Join(",", value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => JsonSerializer.Serialize(p.Name) + ":" + Canonical(p.Value))) + "}",
        JsonValueKind.Array => "[" + string.Join(",", value.EnumerateArray().Select(Canonical)) + "]",
        _ => value.GetRawText(),
    };
}
