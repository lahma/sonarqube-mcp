namespace SonarQube.Mcp.Configuration;

/// <summary>
/// A variable whose value the server could not use: what it was set to, what it would have taken,
/// and what is used instead (D12).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SonarQubeMcpOptions.FromEnvironment()"/> records these rather than logging them,
/// because the options exist before the logging pipeline does. <c>McpServerSetup</c> logs one warning
/// for each at the first moment a logger exists, and <c>status</c> lists them.
/// </para>
/// <para>
/// <b>A rejected value is echoed</b>, to stderr and by <c>status</c>, so only a variable the server
/// parses can be rejected: the base URL, the two flags, the log level and the four numbers. The
/// token, the organization and the default project are free strings that are never validated, and
/// none of them ever appears here; a check of the token's shape would have to report without its
/// value. The one parsed variable a credential can ride in is <c>SONARQUBE_URL</c>, as the URL's
/// user-info, and that part is masked before the value is recorded.
/// </para>
/// </remarks>
/// <param name="Variable">
/// The variable the value was read from: the plugin's <c>CLAUDE_PLUGIN_OPTION_</c> name when that is
/// the one that supplied it (D31), because that is the one to change.
/// </param>
/// <param name="Value">The value as read, trimmed.</param>
/// <param name="Expected">What the variable takes, phrased to follow "which is not".</param>
/// <param name="Fallback">The value used instead, as <c>status</c> would print it.</param>
internal sealed record RejectedValue(string Variable, string Value, string Expected, string Fallback)
{
    /// <summary>The one sentence the log and <c>status</c> both print.</summary>
    internal string Message =>
        $"{Variable} was set to '{Value}', which is not {Expected}; it was ignored, and {Fallback} is used instead.";
}
