namespace StructaDoc.Host.ParseRuns;

internal static class ResultMode
{
    public static bool Valid(HttpContext context, string? mode)
    {
        if (context.Request.Query["mode"].Count > 1 || mode is not (null or "original" or "clean"))
            return false;
        context.Response.Headers["X-StructaDoc-Mode"] = mode ?? "original";
        return true;
    }

    public static IResult Invalid() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["mode"] = ["Use original or clean. PDF only supports original."]
    });
}
