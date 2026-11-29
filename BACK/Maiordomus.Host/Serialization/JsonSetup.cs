using System.Text.Json;
using System.Text.Json.Serialization;

namespace Maiordomus.Host.Serialization;

/// <summary>The one JSON contract of this API: camelCase names and enums as their camelCase names.</summary>
public static class JsonSetup
{
    public static void Configure(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    }
}
