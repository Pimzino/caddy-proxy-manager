using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CaddyManager.Core.Models;

namespace CaddyManager.Core;

/// <summary>
/// Caddy placeholders that stand for data of this server: {file.*} is the content of a file and {env.*} an environment
/// variable, both read as LocalSystem. Only administrators may add them to a host, stream or access list.
/// </summary>
public static partial class ServerPlaceholders
{
    [GeneratedRegex(@"\{\s*(file|env)\.", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Any();
    [GeneratedRegex(@"\{env\.[^{}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex Variable();

    /// <summary>
    /// Paths that requests are compared with: a variable is allowed there, because its value is not shown. Not together with
    /// a wildcard, which would answer whether the value contains a character.
    /// </summary>
    private static readonly string[] MatchedPaths = [".locations.path", ".accessLogLevels.path"];

    /// <summary>
    /// The host shows or sends such data: by a placeholder, or because it runs templates, which can read every variable. A
    /// listing page of its own is a template too.
    /// </summary>
    public static bool UsedBy(SiteHost h) => Find(h).Count > 0
        || (h.Kind == HostKind.Static && (h.Templates is { Enabled: true } || h.Files?.BrowseTemplatePath is not null));

    public static bool In(string text) => Any().IsMatch(text);

    /// <summary>Every text of the item with such a placeholder, and the field it is in (".responseHeaders.value").</summary>
    public static List<(string Field, string Text)> Find(object item)
    {
        var found = new List<(string, string)>();
        Walk(JsonSerializer.SerializeToNode(item, JsonDefaults.Api), "");
        return found;

        void Walk(JsonNode? node, string field)
        {
            if (node is JsonObject o)
                foreach (var (key, value) in o)
                {
                    Check(key, field);
                    Walk(value, field + "." + key);
                }
            else if (node is JsonArray a)
                foreach (var value in a) Walk(value, field);
            else if (node?.GetValueKind() == JsonValueKind.String)
                Check(node.GetValue<string>(), field);
        }

        void Check(string text, string field)
        {
            if (!In(text) || (MatchedPaths.Contains(field) && !Variable().Replace(text, "").AsSpan().ContainsAny("{[]*?\\"))) return;
            found.Add((field, text));
        }
    }
}
