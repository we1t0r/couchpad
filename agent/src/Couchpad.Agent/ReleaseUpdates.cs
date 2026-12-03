using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Couchpad.Agent.Core;

namespace Couchpad.Agent;

static class ReleaseUpdates
{
    const string Latest = "https://api.github.com/repos/we1t0r/couchpad/releases/latest";
    const string ReleasePages = "https://github.com/we1t0r/couchpad/releases/tag/";
    static readonly HttpClient client = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static async Task<(string Version, string Url)?> CheckAsync()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
        request.Headers.UserAgent.ParseAdd("Couchpad/" + Protocol.AgentVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var release = JsonSerializer.Deserialize<Release>(await response.Content.ReadAsStringAsync());
        var tag = release?.Tag ?? "";
        if (!Regex.IsMatch(tag, @"\Av[0-9]+(?:\.[0-9]+){1,3}\z")
            || !Version.TryParse(tag[1..], out var latest))
            throw new JsonException("Некорректный тег релиза.");
        if (Normalize(latest) <= Normalize(Version.Parse(Protocol.AgentVersion)))
            return null;

        var label = tag[1..];
        if (release?.Assets?.Any(asset => asset.Name == $"Couchpad-Setup-{label}.exe" && asset.State == "uploaded") != true)
            throw new JsonException("У релиза нет установщика Windows.");
        return (label, ReleasePages + tag);
    }

    static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    sealed record Release(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("assets")] Asset[]? Assets);

    sealed record Asset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("state")] string? State);
}
