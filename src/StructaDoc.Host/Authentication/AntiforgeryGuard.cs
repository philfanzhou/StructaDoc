using Microsoft.AspNetCore.Antiforgery;
using StructaDoc.Application.Authentication;

namespace StructaDoc.Host.Authentication;

internal static class AntiforgeryGuard
{
    internal static Task<IResult?> ValidateInteractiveRequestAsync(
        HttpContext context,
        IAntiforgery antiforgery,
        string? failureDetail = null) =>
        context.User.HasClaim(StructaDocClaimTypes.SubjectType, SubjectTypes.ApiClient)
            ? Task.FromResult<IResult?>(null)
            : ValidateAsync(context, antiforgery, failureDetail);

    /// <summary>
    /// Returns the failure result to send back, or <see langword="null"/> when the request carries a
    /// valid token.
    /// </summary>
    internal static async Task<IResult?> ValidateAsync(
        HttpContext context,
        IAntiforgery antiforgery,
        string? failureDetail = "A valid antiforgery token is required.")
    {
        try
        {
            await antiforgery.ValidateRequestAsync(context);
            return null;
        }
        catch (AntiforgeryValidationException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Antiforgery validation failed",
                detail: failureDetail);
        }
    }
}
