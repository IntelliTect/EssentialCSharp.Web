using EssentialCSharp.Web.Areas.Identity.Data;
using EssentialCSharp.Web.Services.Referrals;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace EssentialCSharp.Web.Middleware;

/// <summary>
/// Counts a referral for every page view that carries <c>?rid=</c>. It runs after the rate limiter, so a request the
/// limiter rejects is never counted.
/// </summary>
public sealed class ReferralMiddleware
{
    private readonly RequestDelegate _Next;

    public ReferralMiddleware(RequestDelegate next)
    {
        _Next = next;
    }

    public async Task InvokeAsync(HttpContext context, IReferralService referralService, UserManager<EssentialCSharpWebUser> userManager)
    {
        string? referralId = context.Request.Query["rid"];
        if (string.IsNullOrWhiteSpace(referralId) || !IsPageView(context))
        {
            await _Next(context);
            return;
        }

        if (context.User is { Identity.IsAuthenticated: true } claimsUser)
        {
            referralService.TrackReferralAsync(referralId, claimsUser);
        }
        else
        {
            referralService.TrackReferralAsync(referralId, null);
        }

        await _Next(context);
    }

    /// <summary>
    /// Only page views count: GET requests routed to a Razor Page or an MVC (non-API) controller action. Health checks,
    /// <c>/version</c>, <c>/.well-known</c>, the MCP endpoints and API controllers are not page views.
    /// </summary>
    internal static bool IsPageView(HttpContext context)
    {
        if (!HttpMethods.IsGet(context.Request.Method) || context.GetEndpoint() is not { } endpoint)
        {
            return false;
        }

        return endpoint.Metadata.GetMetadata<PageActionDescriptor>() is not null
            || (endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null
                && endpoint.Metadata.GetMetadata<ApiControllerAttribute>() is null);
    }
}
