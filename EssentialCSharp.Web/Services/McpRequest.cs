namespace EssentialCSharp.Web.Services;

/// <summary>The one place that decides whether a request is for the MCP server.</summary>
internal static class McpRequest
{
    /// <summary>Marks the endpoints mapped by <c>MapMcp</c>: the MCP transport, where a bearer token acts as its user.</summary>
    internal sealed class TransportEndpointMetadata;

    internal static readonly TransportEndpointMetadata TransportMetadata = new();

    /// <summary>
    /// True for any request under <c>/mcp</c>. Use it for presentation choices (status codes instead of redirects,
    /// CORS, JSON-RPC error bodies), not for deciding who the caller is.
    /// </summary>
    public static bool IsMcpPath(HttpRequest request) => request.Path.StartsWithSegments("/mcp");

    /// <summary>
    /// True when routing selected an MCP transport endpoint. Decided by endpoint metadata rather than by comparing the
    /// path, so variants routing accepts (such as a trailing slash) are treated the same as <c>POST /mcp</c>.
    /// Requires endpoint routing to have run.
    /// </summary>
    public static bool IsTransport(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<TransportEndpointMetadata>() is not null;
}
