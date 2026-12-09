namespace EssentialCSharp.Web.Extensions;

public static class HttpResponseExtensions
{
    /// <summary>The <c>Clear-Site-Data</c> value that removes this site's localStorage and sessionStorage.</summary>
    internal const string ClearStorageDirective = "\"storage\"";

    /// <summary>
    /// Asks the browser to remove what the signed-in user left in this site's browser storage (for example the AI chat
    /// history and its conversation token), so the next person to sign in on the same browser doesn't see or continue
    /// it. Call it whenever a user signs out. Browsers honor the header over HTTPS; the chat script also discards
    /// stored state that isn't the current user's.
    /// </summary>
    public static void ClearSiteStorage(this HttpResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        response.Headers["Clear-Site-Data"] = ClearStorageDirective;
    }
}
