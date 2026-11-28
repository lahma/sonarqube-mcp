using System.Globalization;

using Microsoft.Extensions.Logging;

namespace SonarQube.Mcp.Configuration;

/// <summary>
/// Every knob the server has, read once from environment variables. There are deliberately no
/// configuration files and no <c>Microsoft.Extensions.Configuration</c> providers (D3): an MCP
/// client launches the binary with an environment block and nothing else.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="FromEnvironment()"/> never throws. A malformed or out-of-range flag, number, log
/// level or base URL falls back to the documented default, because failing startup over a typo
/// would leave the MCP client with a dead server and no way to see why — stdout is the protocol
/// channel, so there is nowhere to complain. Anything genuinely unusable (a missing token) surfaces
/// on first use as an actionable error instead.
/// </para>
/// <para>
/// Every such fallback is recorded in <see cref="RejectedValues"/> rather than logged here, because
/// this type is constructed before the logging pipeline exists (D12). <c>McpServerSetup</c> logs each
/// to stderr at the first moment a logger is available and <c>status</c> lists them, which also makes
/// a rejection observable in a test without capturing console output. Only a variable this type
/// parses can be rejected; <see cref="RejectedValue"/> says why that keeps the token out of them.
/// </para>
/// </remarks>
internal sealed record SonarQubeMcpOptions
{
    /// <summary>
    /// The default SonarQube Cloud origin. Ends with <c>/</c> because it is used as an
    /// <see cref="HttpClient.BaseAddress"/>, against which every request URL is resolved as a
    /// relative one — a base address without the trailing slash would drop its last segment.
    /// </summary>
    internal static readonly Uri DefaultBaseUrl = new("https://sonarcloud.io/");

    /// <summary>Default minimum log level.</summary>
    internal const LogLevel DefaultLogLevel = LogLevel.Information;

    /// <summary>Default ceiling on a tool's <c>pageSize</c>.</summary>
    internal const int DefaultMaxPageSize = 100;

    /// <summary>Hard ceiling on <see cref="MaxPageSize"/> — SonarQube Cloud's own <c>ps</c> limit.</summary>
    internal const int PageSizeLimit = 500;

    /// <summary>Default page size a tool sends when the caller omits one.</summary>
    internal const int DefaultDefaultPageSize = 50;

    /// <summary>Default cap on the line span <c>getFileCoverage</c> will ask for.</summary>
    internal const int DefaultMaxSourceLines = 2000;

    /// <summary>Default whole-request timeout, in seconds.</summary>
    internal const int DefaultHttpTimeoutSeconds = 100;

    /// <summary>
    /// The prefix the Claude Code plugin launcher's values arrive under.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A plugin manifest maps each declared option into the server's environment through a
    /// <c>${user_config.KEY}</c> placeholder, and an option the user never filled in substitutes as
    /// the <b>empty string</b> rather than being omitted. Mapping such an option straight onto
    /// <c>SONARQUBE_TOKEN</c> therefore sets that variable to <c>""</c> in the child process, which
    /// <em>shadows</em> a perfectly good value the user already had in their environment — and the
    /// server then runs anonymously, which against a private project is reported by SonarQube as
    /// <c>404 Project doesn't exist</c> rather than as an authentication problem.
    /// </para>
    /// <para>
    /// So the manifest writes to <c>CLAUDE_PLUGIN_OPTION_*</c> instead, and these are read
    /// <b>first, in preference to</b> the plain names, with blank treated as absent. A user who
    /// fills the option in gets their value; a user who leaves it blank falls through to whatever
    /// their environment already said. Nobody sets these by hand — they are the plugin launcher's
    /// half of the contract, and the prefix is Claude Code's own convention for the same values.
    /// </para>
    /// </remarks>
    internal const string PluginOptionPrefix = "CLAUDE_PLUGIN_OPTION_";

    /// <summary>
    /// The only hosts <c>SONARQUBE_URL</c> may name. SonarQube Cloud runs on exactly these; a URL
    /// anywhere else is either a SonarQube Server instance (out of scope — the API surface differs)
    /// or an attempt to point a configured token at a host that is not SonarSource's.
    /// </summary>
    /// <remarks>
    /// <c>api.sonarcloud.io</c>, the v2 API host, is deliberately absent: nothing here speaks v2.
    /// </remarks>
    internal static readonly IReadOnlyList<string> AllowedHosts =
    [
        "sonarcloud.io",
        "www.sonarcloud.io",
        "sonarqube.us",
    ];

    /// <summary>
    /// <c>SONARQUBE_TOKEN</c> — the user token sent as <c>Authorization: Bearer</c>. Absent is legal
    /// at startup: the handshake completes and the first tool call fails with an actionable message
    /// naming this variable.
    /// </summary>
    internal string? Token { get; init; }

    /// <summary>
    /// The environment variable <see cref="Token"/> came from, or <see langword="null"/> when there
    /// is no token. Reported by <c>status</c>; nothing else reads it.
    /// </summary>
    internal string? TokenVariable { get; init; }

    /// <summary>
    /// <c>SONARQUBE_ORG</c> — the organization key, the <c>/organizations/{key}</c> segment of a
    /// sonarcloud.io URL. Required only by the endpoints that take an <c>organization</c> parameter.
    /// </summary>
    internal string? Organization { get; init; }

    /// <summary>
    /// <c>SONARQUBE_URL</c> — the SonarQube Cloud origin, always with a trailing slash so it can be
    /// used directly as an <see cref="HttpClient.BaseAddress"/>.
    /// </summary>
    internal Uri BaseUrl { get; init; } = DefaultBaseUrl;

    /// <summary>
    /// Every value the server could not use, in the order the variables are documented. Purely
    /// diagnostic: every other property has already fallen back.
    /// </summary>
    internal IReadOnlyList<RejectedValue> RejectedValues { get; init; } = [];

    /// <summary>
    /// <c>SONARQUBE_MCP_DEFAULT_PROJECT</c> — makes the <c>projectKey</c> tool parameter optional.
    /// </summary>
    internal string? DefaultProject { get; init; }

    /// <summary>
    /// <c>SONARQUBE_MCP_READ_ONLY</c> — when true the write-tool class is never registered, so the
    /// four write tools do not appear in <c>tools/list</c> at all.
    /// </summary>
    internal bool ReadOnly { get; init; }

    /// <summary>
    /// <c>SONARQUBE_MCP_SKILLS</c> — whether the shipped skill is served over MCP, through the Skills
    /// extension (D34). On unless turned off. The Claude Code plugin turns it off with a fixed value,
    /// because the plugin installs the same file as a plugin skill and a client would otherwise list
    /// it twice.
    /// </summary>
    internal bool ServeSkills { get; init; } = true;

    /// <summary><c>SONARQUBE_MCP_LOG_LEVEL</c> — minimum level for the stderr logger.</summary>
    internal LogLevel LogLevel { get; init; } = DefaultLogLevel;

    /// <summary>
    /// <c>SONARQUBE_MCP_MAX_PAGE_SIZE</c> — the ceiling a tool clamps <c>pageSize</c> to. Bounded by
    /// <see cref="PageSizeLimit"/>, which is the API's own hard limit.
    /// </summary>
    internal int MaxPageSize { get; init; } = DefaultMaxPageSize;

    /// <summary>
    /// <c>SONARQUBE_MCP_DEFAULT_PAGE_SIZE</c> — what a tool sends when <c>pageSize</c> is omitted.
    /// Never greater than <see cref="MaxPageSize"/>: it is re-clamped after both are read, so
    /// lowering the maximum alone cannot leave the default above it.
    /// </summary>
    internal int DefaultPageSize { get; init; } = DefaultDefaultPageSize;

    /// <summary><c>SONARQUBE_MCP_MAX_SOURCE_LINES</c> — cap on a requested <c>from</c>–<c>to</c> span.</summary>
    internal int MaxSourceLines { get; init; } = DefaultMaxSourceLines;

    /// <summary><c>SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS</c> — whole-request timeout.</summary>
    internal int HttpTimeoutSeconds { get; init; } = DefaultHttpTimeoutSeconds;

    /// <summary>
    /// The base URL without its trailing slash, which is the form a human-readable message wants —
    /// <c>https://sonarcloud.io/account/security</c>, not <c>https://sonarcloud.io//account/…</c>.
    /// </summary>
    internal string BaseUrlText => BaseUrl.AbsoluteUri.TrimEnd('/');

    /// <summary>Reads the options from the process environment.</summary>
    internal static SonarQubeMcpOptions FromEnvironment() =>
        FromEnvironment(static name => Environment.GetEnvironmentVariable(name));

    /// <summary>
    /// Reads the options from an arbitrary variable source. Tests use this overload so they never
    /// have to mutate the (process-wide, test-parallelism-hostile) real environment.
    /// </summary>
    /// <param name="read">Returns the raw value of a variable, or <see langword="null"/> if unset.</param>
    internal static SonarQubeMcpOptions FromEnvironment(Func<string, string?> read)
    {
        ArgumentNullException.ThrowIfNull(read);

        // In the order the variables are documented, which is the order their rejections are
        // reported in.
        var rejected = new List<RejectedValue>();

        var token = ReadConfiguredWithSource(read, "SONARQUBE_TOKEN");
        var organization = ReadConfigured(read, "SONARQUBE_ORG");
        var baseUrl = ReadBaseUrl(read, rejected);
        var defaultProject = ReadConfigured(read, "SONARQUBE_MCP_DEFAULT_PROJECT");
        var readOnly = ReadBoolean(read, "SONARQUBE_MCP_READ_ONLY", defaultValue: false, rejected);

        // Layered like the read-only flag, so the value the plugin fixes (D34) wins over the
        // environment it is launched in.
        var serveSkills = ReadBoolean(read, "SONARQUBE_MCP_SKILLS", defaultValue: true, rejected);
        var logLevel = ReadLogLevel(read, "SONARQUBE_MCP_LOG_LEVEL", DefaultLogLevel, rejected);
        var maxPageSize = ReadInt32(read, "SONARQUBE_MCP_MAX_PAGE_SIZE", DefaultMaxPageSize, 1, PageSizeLimit, rejected);
        var defaultPageSize = ReadDefaultPageSize(read, maxPageSize, rejected);
        var maxSourceLines = ReadInt32(read, "SONARQUBE_MCP_MAX_SOURCE_LINES", DefaultMaxSourceLines, 1, 20_000, rejected);
        var httpTimeoutSeconds = ReadInt32(
            read,
            "SONARQUBE_MCP_HTTP_TIMEOUT_SECONDS",
            DefaultHttpTimeoutSeconds,
            5,
            600,
            rejected);

        return new SonarQubeMcpOptions
        {
            Token = token?.Value,
            TokenVariable = token?.Variable,
            Organization = organization,
            BaseUrl = baseUrl,
            DefaultProject = defaultProject,
            ReadOnly = readOnly,
            ServeSkills = serveSkills,
            LogLevel = logLevel,
            MaxPageSize = maxPageSize,
            DefaultPageSize = defaultPageSize,
            MaxSourceLines = maxSourceLines,
            HttpTimeoutSeconds = httpTimeoutSeconds,
            RejectedValues = [.. rejected],
        };
    }

    /// <summary>
    /// Reads <c>SONARQUBE_URL</c>, falling back to <see cref="DefaultBaseUrl"/> for a value the
    /// allowlist refuses, and records the refusal with the URL's user-info masked.
    /// </summary>
    /// <param name="read">The environment reader.</param>
    /// <param name="rejected">Where a refused value is recorded.</param>
    private static Uri ReadBaseUrl(Func<string, string?> read, List<RejectedValue> rejected)
    {
        if (ReadConfiguredWithSource(read, "SONARQUBE_URL") is not { } setting)
        {
            return DefaultBaseUrl;
        }

        if (TryParseBaseUrl(setting.Value) is { } baseUrl)
        {
            return baseUrl;
        }

        rejected.Add(new RejectedValue(
            setting.Variable,
            MaskUserInfo(setting.Value),
            "an https URL on a SonarQube Cloud host (" + string.Join(", ", AllowedHosts) + ")",
            DefaultBaseUrl.AbsoluteUri.TrimEnd('/')));

        return DefaultBaseUrl;
    }

    /// <summary>
    /// Parses <c>SONARQUBE_URL</c>, or returns <see langword="null"/> for anything that is not a
    /// bare <c>https</c> origin on an allowed SonarQube Cloud host.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The host allowlist is the load-bearing check: the base address is what every relative request
    /// URL is resolved against, so it is the one value that decides which host a configured token is
    /// sent to. An allowlist — rather than "any https URL" — means a mistyped or hostile value
    /// cannot redirect the credential to somebody else's server.
    /// </para>
    /// <para>
    /// A path, query, fragment, user-info or non-default port is rejected as well. All three allowed
    /// hosts serve the API from the origin root on 443, so any of those means the value was meant
    /// for something else — most likely a SonarQube Server instance, whose API this server does not
    /// speak.
    /// </para>
    /// </remarks>
    private static Uri? TryParseBaseUrl(string raw)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri))
        {
            return null;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal))
        {
            return null;
        }

        var allowed = false;

        foreach (var host in AllowedHosts)
        {
            if (string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
            {
                allowed = true;
                break;
            }
        }

        if (!allowed || !uri.IsDefaultPort || uri.UserInfo.Length != 0)
        {
            return null;
        }

        // "https://sonarcloud.io" and "https://sonarcloud.io/" both arrive with AbsolutePath "/",
        // which is the trailing-slash normalisation the design asks for; anything longer is a path.
        if (uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return null;
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/", UriKind.Absolute);
    }

    /// <summary>
    /// A refused <c>SONARQUBE_URL</c> as it may be echoed: what lies between the scheme and the last
    /// <c>@</c> ahead of any query or fragment is user-info, the one place a URL carries a credential,
    /// and it becomes <c>***</c>.
    /// </summary>
    /// <remarks>
    /// Done on the text rather than through <see cref="Uri"/>, because the value was refused and need
    /// not parse at all. An <c>@</c> in a path masks more than it has to, which costs a refused value
    /// some of its use in a diagnosis and nothing else.
    /// </remarks>
    /// <param name="raw">The refused value, trimmed.</param>
    private static string MaskUserInfo(string raw)
    {
        var end = raw.AsSpan().IndexOfAny('?', '#');
        var head = end < 0 ? raw.AsSpan() : raw.AsSpan(0, end);
        var at = head.LastIndexOf('@');

        if (at < 0)
        {
            return raw;
        }

        var scheme = head[..at].IndexOf("://", StringComparison.Ordinal);
        var start = scheme < 0 ? 0 : scheme + 3;

        return string.Concat(raw.AsSpan(0, start), "***", raw.AsSpan(at));
    }

    /// <summary>
    /// Reads a variable the Claude Code plugin manifest also writes, preferring the plugin's value
    /// and falling back to the plain name when the plugin left it blank.
    /// </summary>
    /// <remarks>
    /// Blank means <em>absent</em> here, not "configured as empty" — see
    /// <see cref="PluginOptionPrefix"/> for why that distinction is the whole point.
    /// </remarks>
    /// <param name="read">The environment reader.</param>
    /// <param name="name">The plain variable name, which is also the option's suffix.</param>
    private static string? ReadConfigured(Func<string, string?> read, string name) =>
        ReadConfiguredWithSource(read, name)?.Value;

    /// <summary>
    /// The same read, reporting <em>which</em> variable supplied the value.
    /// </summary>
    /// <remarks>
    /// The variable matters wherever it is reported, because the failure this whole layer exists to
    /// prevent is invisible: <c>sonarqube-mcp status</c> saying "set" without saying where from is
    /// exactly the report that made the original clobber take an afternoon to find. So the token
    /// reports it, and so does every rejected value read through this layer, which names the
    /// variable the user has to change.
    /// </remarks>
    /// <param name="read">The environment reader.</param>
    /// <param name="name">The plain variable name.</param>
    private static Setting? ReadConfiguredWithSource(Func<string, string?> read, string name) =>
        ReadPlain(read, PluginOptionPrefix + name) ?? ReadPlain(read, name);

    /// <summary>
    /// Reads one variable by its own name. The variables only read this way are not mapped by the
    /// plugin manifest.
    /// </summary>
    /// <param name="read">The environment reader.</param>
    /// <param name="name">The variable name.</param>
    private static Setting? ReadPlain(Func<string, string?> read, string name) =>
        ReadString(read, name) is { } value ? new Setting(value, name) : null;

    /// <summary>Trims and normalises an unset or all-whitespace variable to <see langword="null"/>.</summary>
    private static string? ReadString(Func<string, string?> read, string name)
    {
        var raw = read(name);
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    /// <summary>
    /// Parses an integer, falling back to <paramref name="defaultValue"/> when unparsable or out of
    /// range, and recording the fallback.
    /// </summary>
    private static int ReadInt32(
        Func<string, string?> read,
        string name,
        int defaultValue,
        int min,
        int max,
        List<RejectedValue> rejected) =>
        ParseInt32(ReadPlain(read, name), defaultValue, min, max, rejected);

    private static int ParseInt32(Setting? setting, int defaultValue, int min, int max, List<RejectedValue> rejected)
    {
        if (setting is not { } set)
        {
            return defaultValue;
        }

        if (int.TryParse(set.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value >= min
            && value <= max)
        {
            return value;
        }

        rejected.Add(new RejectedValue(
            set.Variable,
            set.Value,
            string.Create(CultureInfo.InvariantCulture, $"a whole number from {min} to {max}"),
            defaultValue.ToString(CultureInfo.InvariantCulture)));

        return defaultValue;
    }

    /// <summary>
    /// Reads <c>SONARQUBE_MCP_DEFAULT_PAGE_SIZE</c>, which is never greater than
    /// <paramref name="maxPageSize"/>.
    /// </summary>
    /// <remarks>
    /// Clamped rather than read against a bound that is not known yet: the two variables are
    /// independent, and <c>SONARQUBE_MCP_MAX_PAGE_SIZE=10</c> alone must not leave the default at 50
    /// and every omitted <c>pageSize</c> silently above the configured ceiling. A default nobody set
    /// is clamped without a word; a value that was set above the ceiling is reported, because the
    /// value used is not the one set.
    /// </remarks>
    /// <param name="read">The environment reader.</param>
    /// <param name="maxPageSize">The ceiling in effect.</param>
    /// <param name="rejected">Where a fallback or a clamp is recorded.</param>
    private static int ReadDefaultPageSize(Func<string, string?> read, int maxPageSize, List<RejectedValue> rejected)
    {
        var setting = ReadPlain(read, "SONARQUBE_MCP_DEFAULT_PAGE_SIZE");
        var value = ParseInt32(setting, Math.Min(DefaultDefaultPageSize, maxPageSize), 1, PageSizeLimit, rejected);

        if (value <= maxPageSize)
        {
            return value;
        }

        // Only a value that was set can be above the ceiling: the fallback is clamped already.
        if (setting is { } set)
        {
            rejected.Add(new RejectedValue(
                set.Variable,
                set.Value,
                string.Create(CultureInfo.InvariantCulture, $"within SONARQUBE_MCP_MAX_PAGE_SIZE ({maxPageSize})"),
                maxPageSize.ToString(CultureInfo.InvariantCulture)));
        }

        return maxPageSize;
    }

    /// <summary>
    /// Parses a boolean flag through the plugin-option layer. <c>1/true/yes/on</c> and
    /// <c>0/false/no/off</c> are accepted (either case); anything else falls back to
    /// <paramref name="defaultValue"/> and is recorded.
    /// </summary>
    private static bool ReadBoolean(Func<string, string?> read, string name, bool defaultValue, List<RejectedValue> rejected)
    {
        if (ReadConfiguredWithSource(read, name) is not { } setting)
        {
            return defaultValue;
        }

        bool? value = setting.Value.ToUpperInvariant() switch
        {
            "1" or "TRUE" or "YES" or "ON" => true,
            "0" or "FALSE" or "NO" or "OFF" => false,
            _ => null,
        };

        if (value is { } flag)
        {
            return flag;
        }

        rejected.Add(new RejectedValue(
            setting.Variable,
            setting.Value,
            "one of 1, true, yes, on, 0, false, no or off",
            defaultValue ? "on" : "off"));

        return defaultValue;
    }

    /// <summary>
    /// Parses a <see cref="Microsoft.Extensions.Logging.LogLevel"/> name, falling back to the default
    /// and recording the fallback.
    /// </summary>
    private static LogLevel ReadLogLevel(Func<string, string?> read, string name, LogLevel defaultValue, List<RejectedValue> rejected)
    {
        if (ReadPlain(read, name) is not { } setting)
        {
            return defaultValue;
        }

        // Enum.TryParse also accepts raw numbers, so IsDefined is what actually rejects "42".
        if (Enum.TryParse<LogLevel>(setting.Value, ignoreCase: true, out var level) && Enum.IsDefined(level))
        {
            return level;
        }

        var names = Enum.GetNames<LogLevel>();

        rejected.Add(new RejectedValue(
            setting.Variable,
            setting.Value,
            "one of " + string.Join(", ", names[..^1]) + " or " + names[^1],
            defaultValue.ToString()));

        return defaultValue;
    }

    /// <summary>A non-blank variable's value, trimmed, and the name it was read under.</summary>
    private readonly record struct Setting(string Value, string Variable);
}
