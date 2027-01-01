namespace StructaDoc.Host.Authentication;

public static class AuthorizationPolicies
{
    public const string Administrator = "administrator";
    public const string DocumentsRead = "documents:read";
    public const string DocumentsWrite = "documents:write";
    public const string ParsesRead = "parses:read";
    public const string ParsesWrite = "parses:write";
    public const string LayoutDetect = "layout:detect";
    public const string ImageOrient = "image:orient";
    public const string ImageRecognize = "image:recognize";
    public const string InteractiveUser = "interactive-user";
}
