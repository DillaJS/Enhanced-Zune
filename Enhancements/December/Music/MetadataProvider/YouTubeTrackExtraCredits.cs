using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace EnhancedZune.AlbumInfo.Worker;

internal static class YouTubeTrackExtraCredits
{
    const string TrackCreditsPage = "MUSIC_PAGE_TYPE_TRACK_CREDITS";
    const int MaximumTitleLength = 1024;
    const int MaximumNameLength = 512;
    const int MaximumCredits = 128;

    internal static string? MenuId(JsonObject trackRow)
    {
        if (At(trackRow, "menu", "menuRenderer", "items") is not JsonArray items)
            return null;

        string? result = null;
        foreach (var item in items)
        {
            var endpoint = At(item, "menuNavigationItemRenderer", "navigationEndpoint", "browseEndpoint");
            string pageType = Value(At(endpoint, "browseEndpointContextSupportedConfigs",
                "browseEndpointContextMusicConfig", "pageType"));
            if (pageType != TrackCreditsPage)
                continue;

            string id = Value(At(endpoint, "browseId"));
            if (!IsMenuId(id) || (result != null && result != id))
                return null;
            result = id;
        }
        return result;
    }

    internal static async Task<byte[]> Read(string menuId, string expectedTrackTitle,
        Func<string, Func<byte[], byte[]>, Task<JsonObject>> browse)
    {
        if (!IsMenuId(menuId) || !ValidText(expectedTrackTitle, MaximumTitleLength))
            throw new ArgumentException("Invalid YouTube Music track credits reference.");

        var credits = await browse(menuId, raw => Filter(raw, menuId));
        if (Value(credits["id"]) != menuId || Value(credits["title"]) != expectedTrackTitle)
            throw new InvalidDataException("YouTube Music credits are for a different track.");

        var result = new XElement("track-credits", new XAttribute("version", "1"),
            new XAttribute("source", "ytmusic"), new XAttribute("id", menuId),
            new XAttribute("title", expectedTrackTitle));
        AddCredits(result, credits, "writers");
        AddCredits(result, credits, "producers");
        return Encoding.UTF8.GetBytes(result.ToString(SaveOptions.DisableFormatting));
    }

    internal static Task<byte[]> ReadCommand(string request, int offset, Func<string, string, Task<byte[]>> lookup)
    {
        if (offset != 0 || request.Length == 0 || request.Length > 2048 ||
            JsonNode.Parse(request, documentOptions: new JsonDocumentOptions { MaxDepth = 4 }) is not JsonObject input ||
            input.Count != 2)
            throw new ArgumentException("Invalid YouTube Music track credits request.");

        string menuId = Value(input["id"]);
        string title = Value(input["title"]);
        if (!IsMenuId(menuId) || !ValidText(title, MaximumTitleLength))
            throw new ArgumentException("Invalid YouTube Music track credits reference.");
        return lookup(menuId, title);
    }

    static byte[] Filter(byte[] raw, string menuId)
    {
        if (raw.Length > 256 * 1024)
            throw new InvalidDataException("YouTube Music track credits are oversized.");

        var doc = JsonNode.Parse(raw, documentOptions: new JsonDocumentOptions { MaxDepth = 48 });
        if (At(doc, "onResponseReceivedActions") is not JsonArray actions)
            throw new InvalidDataException("YouTube Music track credits are unavailable.");
        var dialogs = actions.Select(action => At(action, "openPopupAction", "popup", "dismissableDialogRenderer"))
            .OfType<JsonObject>().ToArray();
        if (dialogs.Length != 1 || dialogs[0]["sections"] is not JsonArray sections || sections.Count > 32)
            throw new InvalidDataException("Invalid YouTube Music track credits.");

        var titleNode = At(dialogs[0], "metadata", "musicMultiRowListItemRenderer", "title");
        string title = Text(titleNode, MaximumTitleLength);
        string[] ids = (At(titleNode, "runs") as JsonArray ?? new JsonArray())
            .Select(run => Value(At(run, "navigationEndpoint", "watchEndpoint", "videoId")))
            .Where(id => id.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length != 1 || ids[0] != menuId.Substring(4) || !ValidText(title, MaximumTitleLength))
            throw new InvalidDataException("YouTube Music track credits have the wrong identity.");

        var writers = new List<string>();
        var producers = new List<string>();
        foreach (var entry in sections)
        {
            var section = At(entry, "dismissableDialogContentSectionRenderer");
            var role = Text(At(section, "title"), 128);
            if (role == "Written by")
                ReadNames(At(section, "subtitle"), writers);
            else if (role == "Produced by")
                ReadNames(At(section, "subtitle"), producers);
        }
        return JsonSerializer.SerializeToUtf8Bytes(new { id = menuId, title, writers, producers });
    }

    static void ReadNames(JsonNode? subtitle, List<string> names)
    {
        string text = Text(subtitle, 32 * 1024);
        foreach (string line in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
        {
            string name = line.Trim();
            if (name.Length == 0)
                continue;
            if (!ValidText(name, MaximumNameLength))
                throw new InvalidDataException("Invalid YouTube Music track credit name.");
            if (names.Contains(name, StringComparer.Ordinal))
                continue;
            if (names.Count >= MaximumCredits)
                throw new InvalidDataException("Too many YouTube Music track credits.");
            names.Add(name);
        }
    }

    static void AddCredits(XElement result, JsonObject data, string role)
    {
        if (data[role] is not JsonArray list || list.Count > MaximumCredits)
            throw new InvalidDataException("Invalid saved YouTube Music track credits.");
        var group = new XElement(role);
        foreach (var item in list)
        {
            string name = Value(item);
            if (!ValidText(name, MaximumNameLength))
                throw new InvalidDataException("Invalid saved YouTube Music track credit name.");
            group.Add(new XElement("name", name));
        }
        if (group.HasElements)
            result.Add(group);
    }

    static bool IsMenuId(string id) => id.Length == 15 && id.StartsWith("MPTC", StringComparison.Ordinal) &&
        id.Skip(4).All(ch => Char.IsAsciiLetterOrDigit(ch) || ch == '_' || ch == '-');

    static bool ValidText(string value, int maximum)
    {
        if (String.IsNullOrWhiteSpace(value) || value.Length > maximum || value.Any(Char.IsControl))
            return false;
        try { XmlConvert.VerifyXmlChars(value); }
        catch (XmlException) { return false; }
        return true;
    }

    static JsonNode? At(JsonNode? node, params string[] path)
    {
        foreach (string key in path)
            node = node is JsonObject obj ? obj[key] : null;
        return node;
    }

    static string Value(JsonNode? node) => node is JsonValue value &&
        value.TryGetValue<string>(out var text) ? text : "";

    static string Text(JsonNode? node, int maximum)
    {
        string value = At(node, "runs") is JsonArray runs ?
            String.Concat(runs.Select(run => Value(At(run, "text")))) : Value(At(node, "simpleText"));
        if (value.Length > maximum)
            throw new InvalidDataException("YouTube Music track credits text is oversized.");
        return value;
    }
}
