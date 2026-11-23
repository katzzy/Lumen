using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lumen.Services;

/// <summary>
/// Serializer options shared by sessions.json and settings.json.
/// </summary>
internal static class JsonDefaults
{
    /// <summary>Written by the current version; see the Normalize methods.</summary>
    public const int CurrentSchemaVersion = 2;

    public static readonly JsonSerializerOptions Store = Create(relaxedEscaping: true);
    public static readonly JsonSerializerOptions Settings = Create(relaxedEscaping: false);

    private static JsonSerializerOptions Create(bool relaxedEscaping)
    {
        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        // Enums are written by name so reordering members cannot silently change
        // the meaning of existing files; numbers are still accepted when reading
        // files written by older versions.
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));

        if (relaxedEscaping)
        {
            options.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        }
        return options;
    }
}
