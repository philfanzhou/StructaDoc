using System.Text.Json;
using System.Text.Json.Serialization;

namespace StructaDoc.Contracts.Orientation;

/// <summary>Caller-issued path-style S3 capabilities. Degrees are clockwise after EXIF.</summary>
public sealed record OrientImageRequest(
    string Mode,
    string SourceUrl,
    string SourceSha256,
    int? Degrees = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? AdditionalFields { get; init; }
}
