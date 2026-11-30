using StructaDoc.Application.Authentication;

namespace StructaDoc.Application.Documents;

public sealed record DocumentIngestionRequest(
    string OriginalFileName,
    Stream Content,
    CanonicalActor? CreatedBy = null,
    CanonicalActor? Owner = null);
