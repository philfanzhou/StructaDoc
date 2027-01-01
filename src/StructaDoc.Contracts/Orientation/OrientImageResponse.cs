namespace StructaDoc.Contracts.Orientation;

/// <summary>Dimensions are display pixels. Output describes the response body when present.</summary>
public sealed record OrientImageResponse(
    string Decision,
    int? Degrees,
    float? Confidence,
    int? Votes,
    int Width,
    int Height,
    OrientationOutput? Output,
    bool Standardized = false);

public sealed record OrientationOutput(
    string MediaType,
    int Width,
    int Height,
    int Bytes,
    string Sha256,
    string Encoding);
