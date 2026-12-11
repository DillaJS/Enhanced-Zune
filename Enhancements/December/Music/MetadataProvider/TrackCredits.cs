using System.Globalization;
using System.Text.Json;
using System.Xml;

namespace EnhancedZune.AlbumInfo.Worker;

internal sealed class TrackCredits
{
    readonly record struct Credit(string Id, string Name, string Role);

    readonly string source;
    readonly List<Credit> performers = new();
    readonly HashSet<string> performerIds = new(StringComparer.Ordinal);
    readonly List<Credit> otherCredits = new();
    readonly HashSet<(string Id, string Role)> creditedRoles = new();

    internal TrackCredits(string source) => this.source = source;

    internal bool HasPerformers => performers.Count > 0;

    internal void Add(JsonElement person, string role, bool performer)
    {
        if (person.ValueKind != JsonValueKind.Object ||
            !person.TryGetProperty("id", out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out long number) || number <= 0 ||
            !person.TryGetProperty("name", out var text) ||
            text.ValueKind != JsonValueKind.String)
            return;

        string name = text.GetString()!;
        if (String.IsNullOrWhiteSpace(name) || name.Length > 4096 ||
            role.Length == 0 || role.Length > 64)
            return;
        try
        {
            XmlConvert.VerifyXmlChars(name);
            XmlConvert.VerifyXmlChars(role);
        }
        catch (XmlException)
        {
            return;
        }

        string id = number.ToString(CultureInfo.InvariantCulture);
        var credit = new Credit(id, name, role);
        if (performer)
        {
            if (performerIds.Add(id))
                performers.Add(credit);
        }
        else if (creditedRoles.Add((id, role)))
            otherCredits.Add(credit);
    }

    internal void AddFrom(JsonElement track, string field, string role, bool performer)
    {
        if (track.TryGetProperty(field, out var people) && people.ValueKind == JsonValueKind.Array)
            foreach (var person in people.EnumerateArray())
                Add(person, role, performer);
    }

    internal void Write(XmlWriter writer, Action<XmlWriter, string>? aliases = null)
    {
        WritePeople(writer, "artists", performers, aliases);
        WritePeople(writer, "credits", otherCredits, aliases);
        WriteNames(writer, "composer");
        WriteNames(writer, "conductor");
    }

    void WritePeople(XmlWriter writer, string container, List<Credit> people, Action<XmlWriter, string>? aliases)
    {
        if (people.Count == 0)
            return;
        writer.WriteStartElement(container);
        foreach (var person in people)
        {
            writer.WriteStartElement("artist");
            writer.WriteAttributeString("source", source);
            writer.WriteAttributeString("id", person.Id);
            writer.WriteAttributeString("name", person.Name);
            writer.WriteAttributeString("role", person.Role);
            aliases?.Invoke(writer, person.Name);
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
    }

    void WriteNames(XmlWriter writer, string role)
    {
        string names = String.Join("; ", otherCredits.Where(person => person.Role == role).Select(person => person.Name));
        if (names.Length > 0)
            writer.WriteElementString(role, names);
    }
}
