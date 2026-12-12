using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Meep.Agents.Core;

/// <summary>The Agents settings, read from <c>~/.meep/settings/Meep.Agents.json</c>.</summary>
public sealed record AgentsSettings
{
    /// <summary>The connection used when a pipeline doesn't name one.</summary>
    public string? Default { get; init; }

    /// <summary>The named connections: where each model is, how to authenticate, and which secret holds the key.</summary>
    public Dictionary<string, ConnectionProfile> Connections { get; init; } = new(StringComparer.Ordinal);

    /// <summary>The settings file for a Meep folder.</summary>
    public static string PathFor(string meepFolder) => Path.Combine(meepFolder, "settings", "Meep.Agents.json");

    /// <summary>Reads the settings, or throws one exception that says what to fix.</summary>
    public static AgentsSettings Load(string meepFolder)
    {
        var path = PathFor(meepFolder);
        if (!File.Exists(path))
            throw new AgentsSettingsException($"There are no Agents settings at {path}. Make one with meep-agents connect, or write it by hand; see the Agents documentation.");
        AgentsSettings? settings;
        try
        {
            settings = JsonSerializer.Deserialize<AgentsSettings>(File.ReadAllText(path), Json);
        }
        catch (JsonException exception)
        {
            throw new AgentsSettingsException($"The Agents settings at {path} aren't valid JSON: {exception.Message}");
        }
        if (settings is null)
            throw new AgentsSettingsException($"The Agents settings at {path} are empty.");
        settings.Validate(path);
        return settings;
    }

    /// <summary>The connection a pipeline names, or the default.</summary>
    public ConnectionProfile Profile(string? connection)
    {
        var name = connection is null or "" or "default" ? Default : connection;
        if (name is null)
            name = Connections.Count == 1 ? Connections.Keys.Single() : null;
        if (name is null)
            throw new AgentsSettingsException(Connections.Count == 0
                ? "The Agents settings have no connections."
                : $"The Agents settings have no default connection; name one of {string.Join(", ", Connections.Keys)} with connection=.");
        if (!Connections.TryGetValue(name, out var profile))
            throw new AgentsSettingsException($"The Agents settings have no connection called \"{name}\". They have {string.Join(", ", Connections.Keys)}.");
        return profile.WithName(name);
    }

    private void Validate(string path)
    {
        if (Connections is null || Connections.Count == 0)
            throw new AgentsSettingsException($"The Agents settings at {path} have no connections.");
        foreach (var (name, profile) in Connections)
        {
            try
            {
                profile.Validate();
            }
            catch (AgentsSettingsException exception)
            {
                throw new AgentsSettingsException($"The Agents settings' connection \"{name}\" {exception.Message}");
            }
        }
        if (Default is not null && !Connections.ContainsKey(Default))
            throw new AgentsSettingsException($"The Agents settings' default connection \"{Default}\" isn't one of {string.Join(", ", Connections.Keys)}.");
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };
}

/// <summary>One named model endpoint and how to authenticate to it.</summary>
public sealed record ConnectionProfile
{
    /// <summary>What it was called in the settings, for messages.</summary>
    [JsonIgnore]
    public string Name { get; init; } = "";

    /// <summary><c>openai</c> for Chat Completions, or <c>anthropic</c> for Messages.</summary>
    public string Format { get; init; } = "openai";

    /// <summary>The endpoint's base, such as <c>https://api.deepseek.com</c>. Plain <c>http://</c> only on loopback.</summary>
    public string BaseUrl { get; init; } = "";

    /// <summary>The path under the base, or null for the format's usual one.</summary>
    public string? Path { get; init; }

    /// <summary>The model's name, such as <c>deepseek-flash</c>.</summary>
    public string Model { get; init; } = "";

    /// <summary>The vault secret holding the key, or <c>env:NAME</c> for one in the environment.</summary>
    public string? Secret { get; init; }

    /// <summary><c>bearer</c>, <c>x-api-key</c>, <c>api-key</c> or <c>none</c>; the format's own unless set.</summary>
    public string? Auth { get; init; }

    /// <summary>The Anthropic version header, for the <c>anthropic</c> format.</summary>
    public string? Version { get; init; }

    /// <summary>How long a request may take, such as <c>5m</c>; two minutes unless set.</summary>
    public string? Timeout { get; init; }

    /// <summary>The most tokens to ask for; the format's own default unless set.</summary>
    public int? MaxTokens { get; init; }

    /// <summary>Extra headers, such as a gateway's. A value of <c>secret:name</c> comes from the vault.</summary>
    public Dictionary<string, string> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>What to call it in an error: its name and its host.</summary>
    [JsonIgnore]
    public string DisplayName => string.IsNullOrEmpty(Name) ? BaseUrl : $"{Name} ({new Uri(BaseUrl).Host})";

    /// <summary>The endpoint's full address.</summary>
    public Uri Endpoint()
    {
        var baseUrl = BaseUrl.TrimEnd('/');
        var path = Path ?? (Format == "anthropic" ? "/v1/messages" : "/chat/completions");
        if (!path.StartsWith('/'))
            path = "/" + path;
        return new Uri(baseUrl + path);
    }

    /// <summary>The authentication style, with the format's default where it isn't set.</summary>
    public string AuthStyle => Auth ?? (Format == "anthropic" ? "x-api-key" : "bearer");

    /// <summary>How long a request may take.</summary>
    public TimeSpan TimeoutSpan => Timeout is null ? TimeSpan.FromMinutes(2) : Durations.Parse(Timeout);

    /// <summary>Whether the endpoint is an https:// one, or loopback http://.</summary>
    public bool IsSecure
    {
        get
        {
            if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                return false;
            return uri.Scheme == "https" || uri.IsLoopback;
        }
    }

    /// <summary>Checks what the settings can; a message says what to fix.</summary>
    public void Validate()
    {
        if (Format is not ("openai" or "anthropic"))
            throw new AgentsSettingsException($"has format \"{Format}\"; it must be openai or anthropic.");
        if (string.IsNullOrWhiteSpace(BaseUrl) || !Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri))
            throw new AgentsSettingsException("has no absolute baseUrl.");
        if (!IsSecure)
            throw new AgentsSettingsException($"uses {uri.Scheme}:// for {uri.Host}; an endpoint off this machine must be https://.");
        if (string.IsNullOrWhiteSpace(Model))
            throw new AgentsSettingsException("has no model.");
        if (AuthStyle is not ("bearer" or "x-api-key" or "api-key" or "none"))
            throw new AgentsSettingsException($"has auth \"{AuthStyle}\"; it must be bearer, x-api-key, api-key or none.");
        if (AuthStyle != "none" && string.IsNullOrWhiteSpace(Secret))
            throw new AgentsSettingsException("has no secret for its key. Add \"secret\": \"name\", or \"auth\": \"none\" for a local model.");
        if (Timeout is not null)
            _ = TimeoutSpan;
    }

    /// <summary>The profile with its settings name, for a message.</summary>
    public ConnectionProfile WithName(string name) => this with { Name = name };
}

/// <summary>Something in the Agents settings a person can fix.</summary>
public sealed class AgentsSettingsException(string message) : Exception(message);

/// <summary>Reads the durations the settings and pipelines use, such as <c>5m</c>, <c>30s</c> or <c>1h30m</c>.</summary>
public static class Durations
{
    /// <summary>Reads a duration, or throws one exception that says what a person can write.</summary>
    public static TimeSpan Parse(string text)
    {
        if (TryParse(text, out var duration))
            return duration;
        throw new AgentsSettingsException($"\"{text}\" isn't a duration. Write it as 250ms, 30s, 5m or 1h30m.");
    }

    /// <summary>Reads a duration, or returns false.</summary>
    public static bool TryParse(string? text, out TimeSpan duration)
    {
        duration = default;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out duration))
            return true;
        var at = 0;
        var total = TimeSpan.Zero;
        while (at < text.Length)
        {
            var start = at;
            while (at < text.Length && (char.IsAsciiDigit(text[at]) || text[at] == '.'))
                at++;
            if (at == start || !double.TryParse(text.AsSpan(start, at - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                return false;
            var unitStart = at;
            while (at < text.Length && char.IsAsciiLetter(text[at]))
                at++;
            var unit = text[unitStart..at];
            TimeSpan? added = unit switch
            {
                "ms" => TimeSpan.FromMilliseconds(number),
                "s" => TimeSpan.FromSeconds(number),
                "m" => TimeSpan.FromMinutes(number),
                "h" => TimeSpan.FromHours(number),
                "d" => TimeSpan.FromDays(number),
                _ => null,
            };
            if (added is null)
                return false;
            total += added.Value;
        }
        duration = total;
        return true;
    }
}
