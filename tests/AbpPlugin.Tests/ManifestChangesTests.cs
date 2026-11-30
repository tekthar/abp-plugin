using System.Text.Json;
using AbpPlugin.Hosting;

namespace AbpPlugin.Tests;

/// <summary>
/// What a new manifest asks for beside the installed one (<see cref="PluginManifestChanges.AsksMore"/>): new modules,
/// parts, entries and flags count; changed words, numbers and order don't; the personal-data map's entries count whole.
/// </summary>
public sealed class ManifestChangesTests
{
    private static PluginManifest Manifest(string version, string rest = "") => JsonSerializer.Deserialize<PluginManifest>(
        $$"""{ "key": "acme.reports", "name": "Reports", "version": "{{version}}", "server": { "assembly": "Acme.Reports.dll", "entry": "Acme.Reports.Plugin" }{{rest}} }""",
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    private static List<string> Asks(string before, string after) =>
        [.. PluginManifestChanges.AsksMore(Manifest("1.0.0", before), Manifest("1.0.1", after)).Select(a => a.ToString())];

    [Fact]
    public void The_same_manifest_at_a_new_version_asks_for_nothing()
    {
        const string Rest = """, "requires": { "host-platform": ">=1.0.0" }, "ui": { "page": [ { "key": "board", "title": "Board" } ] }, "guard.personal-data@1": [ { "key": "notes", "kept": "forever" } ]""";
        Assert.Empty(Asks(Rest, Rest));
    }

    [Fact]
    public void Changed_words_numbers_order_and_description_ask_for_nothing()
    {
        Assert.Empty(Asks(
            """, "description": "Old", "ui": { "page": [ { "key": "a", "title": "A", "weight": 1 }, { "key": "b", "title": "B" } ] }""",
            """, "description": "New words", "ui": { "page": [ { "key": "b", "title": "Bee" }, { "key": "a", "title": "Aye", "weight": 9 } ] }"""));
    }

    [Fact]
    public void Fewer_modules_entries_and_sections_ask_for_nothing()
    {
        Assert.Empty(Asks(
            """, "requires": { "host-guard": ">=1.0.0" }, "ui": { "page": [ { "key": "a" }, { "key": "b" } ] }, "records.view@1": [ { "key": "card" } ]""",
            """, "ui": { "page": [ { "key": "a" } ] }"""));
    }

    [Fact]
    public void A_changed_or_dropped_limit_asks_for_more()
    {
        List<string> asks = Asks(
            """, "ui": { "page": [ { "key": "a", "audience": "admins", "admin": true, "when": { "can": [ "edit", "admin" ] } } ] }, "mobile": { "permissions": [ "camera" ] }""",
            """, "ui": { "page": [ { "key": "a", "audience": "everyone", "when": { "can": [ "edit" ] } } ] }, "mobile": { "permissions": [] }""");

        Assert.Equal(
        [
            "it changes mobile.permissions",
            "it changes ui.page[a].audience",
            "it changes ui.page[a].when.can",
            "it changes ui.page[a].admin",
        ], asks);
    }

    [Fact]
    public void A_new_module_part_section_entry_and_flag_each_ask_for_more()
    {
        List<string> asks = Asks(
            """, "requires": { "host-platform": ">=1.0.0" }, "ui": { "page": [ { "key": "board" } ] }, "mobile": { "permissions": [ "camera" ] }""",
            """, "system": true, "requires": { "host-platform": ">=1.0.0", "host-guard": ">=1.0.0" }, "web": { "remoteName": "reports", "entry": "web/remoteEntry.js" },""" +
            """ "ui": { "page": [ { "key": "board", "public": true }, { "key": "billing" } ], "settings": { "pages": [ { "key": "keys" } ] } },""" +
            """ "mobile": { "permissions": [ "camera", "photos" ] }, "records.view@1": [ { "key": "card" } ]""");

        Assert.Equal(
        [
            "it becomes a system plugin",
            "it requires 'host-guard'",
            "it adds a part that runs in the browser",
            "it adds 'photos' to mobile.permissions",
            "it adds records.view@1",
            "it turns on ui.page[board].public",
            "it adds 'billing' to ui.page",
            "it adds ui.settings",
        ], asks);
    }

    [Fact]
    public void A_personal_data_entry_counts_whole()
    {
        List<string> asks = Asks(
            """, "guard.personal-data@1": [ { "key": "notes", "kinds": [ "activity" ], "kept": "a year" }, { "none": true, "tables": [ "marks" ] } ]""",
            """, "guard.personal-data@1": [ { "key": "notes", "kinds": [ "activity" ], "kept": "forever" }, { "none": true, "tables": [ "marks" ] } ]""");

        // The entry as it was is gone, and the one in its place is new.
        Assert.Equal(["it adds 'notes' to guard.personal-data@1", "it changes guard.personal-data@1"], asks);
    }

    [Fact]
    public void A_name_twice_in_another_case_counts()
    {
        List<string> asks = Asks(
            """, "ui": { "page": [ { "key": "a", "admin": true } ] }""",
            """, "ui": { "page": [ { "key": "a", "admin": true, "Admin": false } ] }""");

        Assert.Equal(["it changes ui.page[a].admin", "it changes ui.page[a].Admin"], asks);
    }

    [Fact]
    public void A_personal_data_entry_or_the_map_gone_counts()
    {
        const string Map = """, "guard.personal-data@1": [ { "key": "notes", "kept": "a year" }, { "key": "contacts", "kept": "forever" } ]""";
        Assert.Equal(["it changes guard.personal-data@1"],
            Asks(Map, """, "guard.personal-data@1": [ { "key": "notes", "kept": "a year" } ]"""));
        Assert.Equal(["it changes guard.personal-data@1"], Asks(Map, ""));
    }

    [Fact]
    public void Each_ask_has_a_kind_a_host_can_word()
    {
        List<PluginAsk> asks = PluginManifestChanges.AsksMore(Manifest("1.0.0"), Manifest("1.0.1", """, "requires": { "host-guard": ">=1.0.0" }"""));

        Assert.Equal(new PluginAsk(PluginAsks.Module, "requires", "host-guard"), Assert.Single(asks));
    }
}
