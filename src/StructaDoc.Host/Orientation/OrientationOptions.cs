namespace StructaDoc.Host.Orientation;

internal sealed class OrientationOptions
{
    public string? S3Origin { get; init; }
    public int MaxConcurrent { get; init; } = 2;
    public int MaxRotations { get; init; } = 1;
    public int QueueLimit { get; init; } = 20;
    public int TimeoutSeconds { get; init; } = 30;

    public bool Enabled => !string.IsNullOrWhiteSpace(S3Origin);

    public void Validate()
    {
        if (MaxConcurrent is < 1 or > 8 || MaxRotations < 1 || MaxRotations > MaxConcurrent ||
            QueueLimit is < 0 or > 100 || TimeoutSeconds is < 1 or > 120 ||
            Enabled && (!Uri.TryCreate(S3Origin, UriKind.Absolute, out var origin) ||
                origin.Scheme is not ("http" or "https") || origin.UserInfo.Length != 0 ||
                origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0))
        {
            throw new InvalidOperationException("Invalid Orientation limits or S3 origin.");
        }
    }
}
