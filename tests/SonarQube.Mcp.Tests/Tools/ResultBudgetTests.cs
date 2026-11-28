using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

using ModelContextProtocol.Protocol;

using NUnit.Framework;

using SonarQube.Mcp.Tests.Http;
using SonarQube.Mcp.Tools;

namespace SonarQube.Mcp.Tests.Tools;

/// <summary>
/// D35's result budget: which tools declare <c>anthropic/maxResultSizeChars</c>, and that a result
/// at each one's default ceiling, built from captured rows, stays inside what it declares.
/// </summary>
/// <remarks>
/// Every size is the larger of the text block and the <c>structuredContent</c> serialised the way a
/// client that decodes it shows it — Claude Code hands its model the second, other clients the first.
/// </remarks>
public class ResultBudgetTests
{
    /// <summary>
    /// The frozen table: the four tools that can outgrow Claude Code's inline limit at their default
    /// ceiling, and what each declares. Every other tool declares nothing.
    /// </summary>
    private static readonly Dictionary<string, int> Declared = new(StringComparer.Ordinal)
    {
        ["searchIssues"] = 126_000,
        ["listComponentMeasures"] = 96_000,
        ["listPullRequests"] = 128_500,
        ["getFileCoverage"] = 165_000,
    };

    /// <summary>The fifteen metrics a ceiling-sized listComponentMeasures asks for: ten overall, five new-code.</summary>
    private static readonly string[] FifteenMetrics =
    [
        "coverage", "line_coverage", "branch_coverage", "uncovered_lines", "uncovered_conditions",
        "lines_to_cover", "conditions_to_cover", "cognitive_complexity", "duplicated_lines_density", "sqale_rating",
        "new_coverage", "new_line_coverage", "new_uncovered_lines", "new_lines_to_cover", "new_violations",
    ];

    /// <summary>
    /// <c>tools/list</c>, which is where Claude Code reads a declaration, carries exactly the frozen
    /// table: the four bounds and no other tool's. Each is worth declaring — above the default — and
    /// under the 500,000 Claude Code caps it at.
    /// </summary>
    [Test]
    public async Task ToolsListPublishesTheDeclaredBoundsAndNoOthers()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        await using var session = await InMemorySession.StartAsync(
            ToolTestHost.CreateOptions(logLevel: "Warning"), cancellationToken);

        var published = await PublishedBoundsAsync(session, cancellationToken);

        Assert.That(published, Is.EquivalentTo(Declared));
        Assert.That(published.Values, Has.All.GreaterThan(ResultBudget.InlineLimit).And.LessThan(500_000));
    }

    // ------------------------------------------------------------------ results at the ceiling

    [Test]
    public async Task AHundredIssuePageStaysInsideItsBound()
    {
        var (size, bound) = await MeasureAsync("searchIssues", """{"pageSize":100}""", Issues(100));

        Assert.That(size, Is.LessThanOrEqualTo(bound));
    }

    /// <summary>The default page, fifty issues, stays under the inline limit with a fifth to spare.</summary>
    [Test]
    public async Task TheDefaultIssuePageStaysWellUnderTheInlineLimit()
    {
        var (size, _) = await MeasureAsync("searchIssues", "{}", Issues(50));

        Assert.That(size, Is.LessThanOrEqualTo(ResultBudget.InlineLimit * 4 / 5));
    }

    [Test]
    public async Task AHundredComponentsOfFifteenMetricsStayInsideTheirBound()
    {
        var arguments = new JsonObject
        {
            ["pageSize"] = 100,
            ["metricKeys"] = new JsonArray([.. FifteenMetrics.Select(metric => (JsonNode)metric)]),
        }.ToJsonString();

        var (size, bound) = await MeasureAsync("listComponentMeasures", arguments, TreeMeasures(100));

        Assert.That(size, Is.LessThanOrEqualTo(bound));
    }

    [Test]
    public async Task OneHundredAndFiftyPullRequestsStayInsideTheirBound()
    {
        var (size, bound) = await MeasureAsync("listPullRequests", "{}", PullRequests(150));

        Assert.That(size, Is.LessThanOrEqualTo(bound));
    }

    /// <summary>
    /// The largest a 2,000-line window can be: every line covered, branching, new and duplicated,
    /// with six-digit hit counts. This is what the bound is computed from.
    /// </summary>
    [Test]
    public async Task TheLargestTwoThousandLineWindowStaysInsideItsBound()
    {
        var (size, bound) = await MeasureAsync(
            "getFileCoverage",
            """{"component":"src/A.cs","onlyUncovered":false}""",
            SourceLines(2_000, number => new JsonObject
            {
                ["line"] = number,
                ["code"] = "<span class=\"k\">return</span> value;",
                ["lineHits"] = 999_999,
                ["conditions"] = 99,
                ["coveredConditions"] = 98,
                ["isNew"] = true,
                ["duplicated"] = true,
            }));

        Assert.That(size, Is.LessThanOrEqualTo(bound));
    }

    /// <summary>
    /// A real file read whole, 2,000 lines of it, stays inline without the declaration — even when
    /// every line is new, which is what a pull request adding the file looks like. The lines repeat
    /// the live fifteen-line window from <c>apache_creadur-rat</c>, a third of whose lines carry data.
    /// </summary>
    [Test]
    public async Task ABrandNewTwoThousandLineFileReadWholeStaysUnderTheInlineLimit()
    {
        var window = JsonNode.Parse(SonarFixtures.Read("sources-lines-with-coverage.json"))!["sources"]!.AsArray();

        var (size, _) = await MeasureAsync(
            "getFileCoverage",
            """{"component":"src/A.cs","onlyUncovered":false}""",
            SourceLines(2_000, number =>
            {
                var line = window[(number - 1) % window.Count]!.DeepClone().AsObject();
                line["line"] = number;
                line["isNew"] = true;
                return line;
            }));

        Assert.That(size, Is.LessThan(ResultBudget.InlineLimit));
    }

    /// <summary>
    /// getDuplications declares no bound and has no argument that narrows it (D37), so its caps are
    /// what keep it inline. This is the largest answer they allow: a hundred duplications — the most
    /// one file had on 2026-11-28 — holding the file's 500 blocks between them, each repeated in a
    /// hundred other files whose paths are 163 characters, the longest measured, and every line number
    /// six digits long.
    /// </summary>
    [Test]
    public async Task TheLargestDuplicationAnswerTheCapsAllowStaysUnderTheInlineLimit()
    {
        const int Duplications = 100;

        var longPath = "src/" + new string('p', 151);
        var files = new List<(string Project, string Path)> { (ToolTestHost.Project, longPath + "/Own.java") };
        files.AddRange(Enumerable.Range(0, 100)
            .Select(index => (ToolTestHost.Project, longPath + "/" + index.ToString("D5", CultureInfo.InvariantCulture) + ".x")));

        var duplications = Enumerable.Range(0, Duplications)
            .Select(group => (IReadOnlyList<(int File, int From, int Size)>)
            [
                .. Enumerable.Range(0, 5).Select(block => (1, 100_000 + (group * 10) + block, 99)),
                .. Enumerable.Range(0, 100).Select(copy => (2 + copy, 500_000 + group, 99)),
            ])
            .ToArray();

        Assert.That(files[1].Path.Length, Is.EqualTo(163));

        var (size, bound) = await MeasureAsync(
            "getDuplications",
            $$"""{"component":"{{longPath}}/Own.java"}""",
            ToolBehaviourTests.DuplicationsPayload(files, duplications));

        Assert.That(bound, Is.EqualTo(ResultBudget.InlineLimit));
        Assert.That(size, Is.LessThan(ResultBudget.InlineLimit));
    }

    /// <summary>
    /// waitForAnalysis declares no bound (D36): its result is one record and, once the analysis
    /// succeeded, the gate. Built far past anything seen live - a gate of forty failing conditions, where
    /// the red gate captured from <c>apache_creadur-rat</c> has six, and a last task carrying twenty
    /// scanner warnings of 300 characters - it stays under the inline limit with half of it to spare.
    /// </summary>
    [Test]
    public async Task AFinishedWaitWithAFortyConditionGateStaysWellUnderTheInlineLimit()
    {
        const string Sha = "3f2a9c41d07b6e58a1c2f4e9b0d3a6c7e8f91b2d";

        var (size, bound) = await MeasureAsync(
            "waitForAnalysis",
            $$"""{"commit":"{{Sha}}","pullRequest":"749"}""",
            FinishedTask(pullRequest: "749", warnings: 20, warningLength: 300),
            PullRequestAt("749", Sha),
            RedGate(conditions: 40));

        Assert.That(bound, Is.EqualTo(ResultBudget.InlineLimit));
        Assert.That(size, Is.LessThanOrEqualTo(ResultBudget.InlineLimit / 2));
    }

    // ------------------------------------------------------------------ measurement

    /// <summary>
    /// Calls the tool over the protocol against stubbed responses, served in the order given, and
    /// returns the larger of its two renderings with the bound the tool publishes: Claude Code's default
    /// when it publishes none.
    /// </summary>
    private static async Task<(int Size, int Bound)> MeasureAsync(string tool, string arguments, params string[] responses)
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;

        using var handler = new StubHttpMessageHandler();

        foreach (var response in responses)
        {
            handler.EnqueueJson(response);
        }

        await using var session = await InMemorySession.StartAsync(
            ToolTestHost.CreateOptions(logLevel: "Warning"), cancellationToken, transport: handler);

        using var parsed = JsonDocument.Parse(arguments);

        var result = await session.Client.CallToolAsync(
            new CallToolRequestParams
            {
                Name = tool,
                Arguments = parsed.RootElement.EnumerateObject().ToDictionary(
                    property => property.Name, property => property.Value.Clone(), StringComparer.Ordinal),
            },
            cancellationToken);

        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(block => block.Text));

        Assert.That(result.IsError, Is.Not.True, text);
        Assert.That(result.StructuredContent, Is.Not.Null);

        var structured = AsAClientShowsIt(result.StructuredContent!.Value).Length;
        var bound = (await PublishedBoundsAsync(session, cancellationToken)).GetValueOrDefault(tool, ResultBudget.InlineLimit);

        // In the test log, so a bound that is about to be outgrown shows before it fails.
        await TestContext.Out.WriteLineAsync($"{tool}: text {text.Length}, structuredContent {structured}, bound {bound}");

        return (Math.Max(text.Length, structured), bound);
    }

    /// <summary>The <c>anthropic/maxResultSizeChars</c> of every tool that declares one, as <c>tools/list</c> publishes it.</summary>
    private static async Task<Dictionary<string, int>> PublishedBoundsAsync(InMemorySession session, CancellationToken cancellationToken)
    {
        var tools = await session.Client.ListToolsAsync(cancellationToken: cancellationToken);

        return tools
            .Where(tool => tool.ProtocolTool.Meta?.ContainsKey(ResultBudget.MaxResultSizeChars) == true)
            .ToDictionary(
                tool => tool.Name,
                tool => tool.ProtocolTool.Meta![ResultBudget.MaxResultSizeChars]!.GetValue<int>(),
                StringComparer.Ordinal);
    }

    /// <summary>
    /// The structured result as a client that decodes it renders it: JSON with nothing escaped that
    /// a JSON string does not require — what JavaScript's <c>JSON.stringify</c> writes.
    /// </summary>
    private static string AsAClientShowsIt(JsonElement element)
    {
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            element.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    // ------------------------------------------------------------------ ceiling-sized responses

    /// <summary>
    /// <c>ce/component</c> with nothing queued and the pull request's analysis finished, carrying
    /// <paramref name="warnings"/> warning texts - the most a task reports, to a token allowed to read them.
    /// </summary>
    private static string FinishedTask(string pullRequest, int warnings, int warningLength) =>
        new JsonObject
        {
            ["queue"] = new JsonArray(),
            ["current"] = new JsonObject
            {
                ["id"] = "AaIhl2attKbJNLyCqiS2",
                ["type"] = "REPORT",
                ["componentKey"] = ToolTestHost.Project,
                ["analysisId"] = "0aebdb2f-1bb6-4058-9667-9a54f357d24a",
                ["status"] = "SUCCESS",
                ["submittedAt"] = "2026-11-28T09:58:20+0000",
                ["startedAt"] = "2026-11-28T09:58:20+0000",
                ["executedAt"] = "2026-11-28T09:58:29+0000",
                ["executionTimeMs"] = 9073,
                ["pullRequest"] = pullRequest,
                ["warningCount"] = warnings,
                ["warnings"] = new JsonArray([.. Enumerable.Range(1, warnings).Select(index =>
                    (JsonNode)(index.ToString(CultureInfo.InvariantCulture) + ": " + new string('w', warningLength)))]),
            },
        }.ToJsonString();

    /// <summary><c>project_pull_requests/list</c> holding the one pull request, analysed at <paramref name="sha"/>.</summary>
    private static string PullRequestAt(string key, string sha)
    {
        var pullRequest = JsonNode.Parse(SonarFixtures.Read("project-pull-requests-list.json"))!["pullRequests"]![0]!.DeepClone();
        pullRequest["key"] = key;
        pullRequest["commit"] = new JsonObject { ["sha"] = sha };

        return new JsonObject { ["pullRequests"] = new JsonArray(pullRequest) }.ToJsonString();
    }

    /// <summary>The captured red gate, its conditions repeated to <paramref name="conditions"/>, every one failing.</summary>
    private static string RedGate(int conditions)
    {
        var response = JsonNode.Parse(SonarFixtures.Read("measures-component-quality-gate-error.json"))!;
        var details = response["component"]!["measures"]!.AsArray()
            .Single(measure => measure!["metric"]!.GetValue<string>() == "quality_gate_details")!;
        var gate = JsonNode.Parse(details["value"]!.GetValue<string>())!;

        gate["conditions"] = Repeat(gate["conditions"]!.AsArray(), conditions, (condition, _) => condition["level"] = "ERROR");
        details["value"] = gate.ToJsonString();

        return response.ToJsonString();
    }

    /// <summary>The captured issue page, its rows repeated to <paramref name="count"/> with distinct keys.</summary>
    private static string Issues(int count)
    {
        var page = JsonNode.Parse(SonarFixtures.Read("issues-search-page.json"))!.AsObject();
        page["ps"] = count;
        page["paging"]!["pageSize"] = count;
        page["issues"] = Repeat(page["issues"]!.AsArray(), count, (issue, index) => issue["key"] = Key(issue["key"], index));

        return page.ToJsonString();
    }

    /// <summary>
    /// The captured coverage ranking — Java paths, the longest in the fixtures — repeated to
    /// <paramref name="count"/> components, each carrying all fifteen metrics.
    /// </summary>
    private static string TreeMeasures(int count)
    {
        var page = JsonNode.Parse(SonarFixtures.Read("measures-component-tree-coverage-sorted.json"))!.AsObject();
        page["paging"]!["pageSize"] = count;
        page["components"] = Repeat(page["components"]!.AsArray(), count, (component, index) =>
        {
            component["key"] = Key(component["key"], index);

            var measures = new JsonArray();

            foreach (var metric in FifteenMetrics)
            {
                measures.Add(metric.StartsWith("new_", StringComparison.Ordinal)
                    ? new JsonObject
                    {
                        ["metric"] = metric,
                        ["periods"] = new JsonArray(new JsonObject { ["index"] = 1, ["value"] = "87.5", ["bestValue"] = false }),
                    }
                    : new JsonObject { ["metric"] = metric, ["value"] = "1234.5", ["bestValue"] = false });
            }

            component["measures"] = measures;
        });

        return page.ToJsonString();
    }

    /// <summary>The captured pull-request list, repeated to <paramref name="count"/> with distinct keys.</summary>
    private static string PullRequests(int count)
    {
        var list = JsonNode.Parse(SonarFixtures.Read("project-pull-requests-list.json"))!.AsObject();
        list["pullRequests"] = Repeat(
            list["pullRequests"]!.AsArray(),
            count,
            (pullRequest, index) => pullRequest["key"] = (10_000 + index).ToString(CultureInfo.InvariantCulture));

        return list.ToJsonString();
    }

    /// <summary>A <c>sources/lines</c> response of <paramref name="count"/> lines.</summary>
    private static string SourceLines(int count, Func<int, JsonObject> line)
    {
        var sources = new JsonArray();

        for (var number = 1; number <= count; number++)
        {
            sources.Add(line(number));
        }

        return new JsonObject { ["sources"] = sources }.ToJsonString();
    }

    private static JsonArray Repeat(JsonArray templates, int count, Action<JsonObject, int> vary)
    {
        var rows = new JsonArray();

        for (var index = 0; index < count; index++)
        {
            var row = templates[index % templates.Count]!.DeepClone().AsObject();
            vary(row, index);
            rows.Add(row);
        }

        return rows;
    }

    private static string Key(JsonNode? key, int index) =>
        key!.GetValue<string>() + index.ToString(CultureInfo.InvariantCulture);
}
