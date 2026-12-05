namespace EssentialCSharp.Web.Tools;

/// <summary>Input limits shared by the MCP tools.</summary>
internal static class McpToolLimits
{
    /// <summary>Longest free-text argument (query, topic, concept, diagnostic) a tool accepts.</summary>
    public const int MaxTextInputLength = 500;

    /// <summary>True when a text argument is over <see cref="MaxTextInputLength"/>.</summary>
    public static bool IsTooLong(string? value) => value?.Length > MaxTextInputLength;

    /// <summary>The error for an over-long argument. It names the argument but never repeats its value.</summary>
    public static string TooLongMessage(string argumentName) =>
        $"{argumentName} is too long (maximum {MaxTextInputLength} characters).";
}
