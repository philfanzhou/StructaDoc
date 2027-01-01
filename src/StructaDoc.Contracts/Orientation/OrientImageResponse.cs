namespace StructaDoc.Contracts.Orientation;

/// <summary>Dimensions are display pixels. Output describes the destination only after a successful PUT.</summary>
public sealed record OrientImageResponse(
    string Decision,
    int? Degrees,
    float? Confidence,
    int? Votes,
    int Width,
    int Height,
    OrientationOutput? Output);

public sealed record OrientationOutput(
    string MediaType,
    int Width,
    int Height,
    int Bytes,
    string Sha256,
    string Encoding);
