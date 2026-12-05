namespace EssentialCSharp.Web.Tools;

/// <summary>Input limits shared by the MCP tools.</summary>
internal static class McpToolLimits
{
    /// <summary>Longest free-text argument (query, topic, concept, diagnostic) a tool accepts.</summary>
    public const int MaxTextInputLength = 500;
}
