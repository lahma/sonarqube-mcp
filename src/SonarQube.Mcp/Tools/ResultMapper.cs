using System.Globalization;
using System.Text;

using SonarQube.Mcp.Http;
using SonarQube.Mcp.Http.Models;
using SonarQube.Mcp.Tools.Models;

namespace SonarQube.Mcp.Tools;

/// <summary>
/// Turns SonarQube's wire shapes into the tool results.
/// </summary>
/// <remarks>
/// <para>
/// The mapping is where the context budget is actually won. A SonarQube issue carries the same
/// severity twice in two vocabularies, a component key that repeats the project key on every row, a
/// line hash, an SCM author, a debt estimate under two names and — for a data-flow rule — a dozen
/// flows of secondary locations. What survives is what somebody triaging the issue would ask for.
/// </para>
/// <para>
/// It is also the boundary that keeps the wire DTOs out of the tool schemas: the result records are
/// camelCase and ours, the DTOs carry explicit property names and are SonarQube's, and no type
/// serialises through both contexts.
/// </para>
/// </remarks>
internal static class ResultMapper
{
    /// <summary>
    /// SonarQube's own per-facet value cap. It is applied with no marker in the response, so a facet
    /// that comes back at exactly this size is reported as truncated.
    /// </summary>
    private const int FacetValueCap = 100;

    /// <summary>The lookup for a response that carried no <c>rules[]</c> sidecar.</summary>
    private static readonly IReadOnlyDictionary<string, string> NoRuleNames =
        new Dictionary<string, string>(StringComparer.Ordinal);

    // -----------------------------------------------------------------------------------------
    // Projects, components, branches, pull requests, quality gates
    // -----------------------------------------------------------------------------------------

    /// <summary>Maps one page of projects.</summary>
    internal static ProjectListResult Projects(
        ComponentsSearchResponseDto response,
        int requestedPage,
        int requestedPageSize,
        string baseUrl,
        bool authenticated = true)
    {
        ArgumentNullException.ThrowIfNull(response);

        var page = PagedResult.From(response, response.Components, requestedPage, requestedPageSize);
        var projects = new List<ProjectSummary>(page.Items.Count);

        foreach (var component in page.Items)
        {
            projects.Add(new ProjectSummary
            {
                Key = component.Key,
                Name = component.Name,
                Qualifier = component.Qualifier,
                Url = ComponentKeys.ProjectUrl(baseUrl, component.Key, default),
            });
        }

        return new ProjectListResult
        {
            Projects = projects,
            Page = page.Page,
            PageSize = page.PageSize,
            TotalCount = page.Total,
            HasMore = HasMore(page),

            // An empty list from a tokenless server is the single most misleading answer this
            // server can give: it looks like confirmation that a project key was wrong, when it is
            // the same anonymity that made the key look wrong in the first place.
            Note = projects.Count == 0 && !authenticated
                ? "No projects, but this server has no SONARQUBE_TOKEN configured, so it can only see " +
                  "public ones - an empty list here is not evidence that a project key is wrong. Set " +
                  "SONARQUBE_TOKEN in the environment the MCP client launches this server with and " +
                  "restart it; `sonarqube-mcp status` reports what it currently reads."
                : CapNote(page.Total),
        };
    }

    /// <summary>Maps one page of components.</summary>
    internal static ComponentListResult Components(
        ComponentsTreeResponseDto response,
        int requestedPage,
        int requestedPageSize)
    {
        ArgumentNullException.ThrowIfNull(response);

        var page = PagedResult.From(response, response.Components, requestedPage, requestedPageSize);
        var components = new List<ComponentSummary>(page.Items.Count);

        foreach (var component in page.Items)
        {
            components.Add(new ComponentSummary
            {
                Component = component.Key,
                Path = component.Path ?? component.LongName,
                Qualifier = component.Qualifier,
                Language = component.Language,
            });
        }

        return new ComponentListResult
        {
            Components = components,
            Page = page.Page,
            PageSize = page.PageSize,
            TotalCount = page.Total,
            HasMore = HasMore(page),
            Note = CapNote(page.Total),
        };
    }

    /// <summary>Maps the branch list. This endpoint has no paging at all.</summary>
    internal static BranchListResult Branches(BranchesListResponseDto response, string project, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var branches = new List<BranchSummary>(response.Branches?.Count ?? 0);

        foreach (var branch in response.Branches ?? [])
        {
            branches.Add(new BranchSummary
            {
                Name = branch.Name,
                IsMain = branch.IsMain ?? false,
                Type = branch.Type,
                AnalysisDate = branch.AnalysisDate,
                Bugs = branch.Status?.Bugs,
                Vulnerabilities = branch.Status?.Vulnerabilities,
                CodeSmells = branch.Status?.CodeSmells,
                QualityGateStatus = branch.Status?.QualityGateStatus,
                CommitSha = branch.Commit?.Sha,
                CommitMessage = branch.Commit?.Message,
                Url = ComponentKeys.ProjectUrl(baseUrl, project, new AnalysisScope(branch.Name, null)),
            });
        }

        return new BranchListResult { Branches = branches };
    }

    /// <summary>Maps the pull request list. This endpoint has no paging at all.</summary>
    internal static PullRequestListResult PullRequests(
        PullRequestsListResponseDto response,
        string project,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var pullRequests = new List<PullRequestSummary>(response.PullRequests?.Count ?? 0);

        foreach (var pullRequest in response.PullRequests ?? [])
        {
            pullRequests.Add(new PullRequestSummary
            {
                Key = pullRequest.Key,
                Title = pullRequest.Title,
                Branch = pullRequest.Branch,
                Base = pullRequest.Base ?? pullRequest.Target,
                QualityGateStatus = pullRequest.Status?.QualityGateStatus,
                Bugs = pullRequest.Status?.Bugs,
                Vulnerabilities = pullRequest.Status?.Vulnerabilities,
                CodeSmells = pullRequest.Status?.CodeSmells,
                AnalysisDate = pullRequest.AnalysisDate,
                CommitSha = pullRequest.Commit?.Sha,
                ScmUrl = pullRequest.Url,
                Url = ComponentKeys.ProjectUrl(baseUrl, project, new AnalysisScope(null, pullRequest.Key)),
            });
        }

        return new PullRequestListResult { PullRequests = pullRequests };
    }

    /// <summary>
    /// Maps a quality gate verdict, pre-filtering the failing conditions and explaining
    /// <c>NONE</c>.
    /// </summary>
    internal static QualityGateResult QualityGate(
        QualityGateDetailsDto gate,
        string project,
        AnalysisScope scope,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(gate);

        var conditions = new List<QualityGateCondition>(gate.Conditions?.Count ?? 0);
        var failing = new List<QualityGateCondition>();

        foreach (var condition in gate.Conditions ?? [])
        {
            var mapped = new QualityGateCondition
            {
                Metric = condition.Metric,
                Status = condition.Level,
                Comparator = condition.Op,
                Threshold = MeasureFormatting.Format(condition.Metric, condition.Error),
                ActualValue = MeasureFormatting.Format(condition.Metric, condition.Actual),
                OnNewCode = condition.Period == 1,
            };

            conditions.Add(mapped);

            if (string.Equals(condition.Level, "ERROR", StringComparison.Ordinal))
            {
                failing.Add(mapped);
            }
        }

        // A scope never measured against a gate has no gate measures at all, which is reported as
        // NONE - the word SonarQube itself used for it. Left unexplained it reads as a failure, and
        // the next thing a model does is retry the call.
        var status = gate.Level ?? "NONE";
        var note = string.Equals(status, "NONE", StringComparison.Ordinal) && conditions.Count == 0
            ? "No quality gate has been computed for this scope yet — this is normal for a project or pull " +
              "request that has not been analysed against a gate, not an error."
            : null;

        return new QualityGateResult
        {
            ProjectKey = project,
            Branch = scope.Branch,
            PullRequest = scope.PullRequest,
            Status = status,
            Conditions = conditions,
            FailingConditions = failing,
            Url = ComponentKeys.ProjectUrl(baseUrl, project, scope),
            Note = note,
        };
    }

    // -----------------------------------------------------------------------------------------
    // Issues, rules and hotspots
    // -----------------------------------------------------------------------------------------

    /// <summary>Maps one page of issues, joining component keys to paths and rule keys to names.</summary>
    internal static IssueSearchResult Issues(
        IssuesSearchResponseDto response,
        AnalysisScope scope,
        int requestedPage,
        int requestedPageSize,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var page = PagedResult.From(response, response.Issues, requestedPage, requestedPageSize);
        var paths = ComponentKeys.BuildPathMap(response.Components);
        var ruleNames = RuleNames(response.Rules);

        var issues = new List<IssueSummary>(page.Items.Count);

        foreach (var issue in page.Items)
        {
            issues.Add(Issue(issue, paths, ruleNames, scope, baseUrl));
        }

        return new IssueSearchResult
        {
            Issues = issues,
            Page = page.Page,
            PageSize = page.PageSize,
            TotalCount = page.Total,
            HasMore = HasMore(page),
            Note = CapNote(page.Total),
        };
    }

    /// <summary>Maps one issue as a list entry.</summary>
    internal static IssueSummary Issue(
        IssueDto issue,
        IReadOnlyDictionary<string, string> paths,
        IReadOnlyDictionary<string, string> ruleNames,
        AnalysisScope scope,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(ruleNames);

        return new IssueSummary
        {
            Key = issue.Key,
            Rule = issue.Rule,
            RuleName = RuleName(issue.Rule, ruleNames),
            RuleContext = issue.RuleDescriptionContextKey,
            Message = issue.Message,
            File = IssueFile(issue, paths),
            Line = issue.Line ?? issue.TextRange?.StartLine,
            EndLine = EndLine(issue),
            IssueStatus = issue.IssueStatus,
            Impacts = Impacts(issue.Impacts),
            CleanCodeAttribute = issue.CleanCodeAttribute,
            CleanCodeAttributeCategory = issue.CleanCodeAttributeCategory,
            Tags = issue.Tags ?? [],
            Assignee = issue.Assignee,
            Effort = issue.Effort ?? issue.Debt,
            CreationDate = issue.CreationDate,
            UpdateDate = issue.UpdateDate,
            Url = ComponentKeys.IssueUrl(baseUrl, issue.Project, issue.Key, scope),
        };
    }

    /// <summary>Maps one issue in full, including the transitions that are legal right now.</summary>
    internal static IssueDetail Detail(
        IssueDto issue,
        IReadOnlyDictionary<string, string> paths,
        IReadOnlyDictionary<string, string> ruleNames,
        AnalysisScope scope,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(issue);
        ArgumentNullException.ThrowIfNull(ruleNames);

        return new IssueDetail
        {
            Key = issue.Key,
            Rule = issue.Rule,
            RuleName = RuleName(issue.Rule, ruleNames),
            RuleContext = issue.RuleDescriptionContextKey,
            Message = issue.Message,
            File = IssueFile(issue, paths),
            Line = issue.Line ?? issue.TextRange?.StartLine,
            EndLine = EndLine(issue),
            Project = issue.Project,
            IssueStatus = issue.IssueStatus,
            Impacts = Impacts(issue.Impacts),
            CleanCodeAttribute = issue.CleanCodeAttribute,
            CleanCodeAttributeCategory = issue.CleanCodeAttributeCategory,
            Tags = issue.Tags ?? [],
            Assignee = issue.Assignee,
            Author = issue.Author,
            Effort = issue.Effort ?? issue.Debt,
            CreationDate = issue.CreationDate,
            UpdateDate = issue.UpdateDate,
            AvailableTransitions = issue.Transitions ?? [],
            Comments = Comments(issue.Comments),
            Flows = Flows(issue.Flows, paths),
            TextRange = TextRange(issue.TextRange),
            Url = ComponentKeys.IssueUrl(baseUrl, issue.Project, issue.Key, scope),
        };
    }

    /// <summary>
    /// Maps a rule, converting the requested description sections from HTML and saying so when
    /// there were none.
    /// </summary>
    /// <remarks>
    /// The section-less case is not a failure: an anonymous request comes back with the rule's name,
    /// impacts and clean-code attribute and no descriptions at all, which looks like an entitlement
    /// restriction. The tool degrades with a note rather than throwing, because the half it did get
    /// is still worth having.
    /// </remarks>
    /// <param name="rule">The rule as rules/search returned it.</param>
    /// <param name="requestedSections">The section keys to return, in the order to return them.</param>
    /// <param name="context">
    /// An issue's <c>ruleContext</c>: keeps only that variant of each section the rule documents per
    /// framework. Sections without a context are kept regardless, and a context the rule does not
    /// document filters nothing - the note names the ones it does.
    /// </param>
    /// <param name="baseUrl">The configured base URL, for the rule's link.</param>
    internal static RuleDetail Rule(
        RuleDto rule,
        IReadOnlyList<string> requestedSections,
        string? context,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(requestedSections);

        var sections = new List<RuleSection>();
        var truncated = false;

        var documented = (rule.DescriptionSections ?? [])
            .Select(section => section.Context?.Key)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var wanted = string.IsNullOrWhiteSpace(context) ? null : context.Trim();
        var filter = wanted is not null && documented.Contains(wanted, StringComparer.Ordinal) ? wanted : null;

        // Requested order, not response order: the caller asked for introduction before how_to_fix
        // because that is the order they are read in.
        foreach (var key in requestedSections)
        {
            foreach (var section in rule.DescriptionSections ?? [])
            {
                if (!string.Equals(section.Key, key, StringComparison.Ordinal))
                {
                    continue;
                }

                if (filter is not null && section.Context?.Key is { } variant &&
                    !string.Equals(variant, filter, StringComparison.Ordinal))
                {
                    continue;
                }

                var (content, cut) = HtmlToText.Convert(section.Content, ToolDefaults.MaxRuleSectionChars);
                truncated |= cut;

                sections.Add(new RuleSection
                {
                    Key = section.Key,
                    Content = content,
                    Context = section.Context?.DisplayName ?? section.Context?.Key,
                    ContextKey = section.Context?.Key,
                });
            }
        }

        // A rule that predates sections has one HTML blob instead. Rendering it as the root_cause
        // section is closer to the truth than reporting no description at all.
        if (sections.Count == 0 && !string.IsNullOrWhiteSpace(rule.HtmlDesc))
        {
            var (content, cut) = HtmlToText.Convert(rule.HtmlDesc, ToolDefaults.MaxRuleSectionChars);
            truncated |= cut;

            sections.Add(new RuleSection { Key = "root_cause", Content = content });
        }

        var note = sections.Count == 0
            ? "SonarQube returned this rule without any description sections, which is what an anonymous " +
              "request gets: rule descriptions are sent only to an authenticated one. Set SONARQUBE_TOKEN in " +
              "this server's environment and restart it. The rule's name, impacts and clean-code attribute " +
              "above are unaffected."
            : wanted is not null && filter is null
                ? documented.Length == 0
                    ? $"This rule documents no framework variants, so context '{wanted}' changed nothing."
                    : $"This rule documents no '{wanted}' variant, so every variant is returned. Its contexts " +
                      "are: " + string.Join(", ", documented) + "."
                : null;

        return new RuleDetail
        {
            Key = rule.Key,
            Name = rule.Name,
            Language = rule.LangName ?? rule.Lang,
            Repository = rule.Repo,
            CleanCodeAttribute = rule.CleanCodeAttribute,
            CleanCodeAttributeCategory = rule.CleanCodeAttributeCategory,
            Impacts = Impacts(rule.Impacts),
            Tags = rule.Tags ?? rule.SysTags ?? [],
            SecurityStandards = rule.SecurityStandards ?? [],
            Sections = sections,
            Truncated = truncated,
            Url = RuleUrl(baseUrl, rule.Key),
            Note = note,
        };
    }

    /// <summary>Maps one page of security hotspots.</summary>
    internal static HotspotSearchResult Hotspots(
        HotspotsSearchResponseDto response,
        string project,
        AnalysisScope scope,
        int requestedPage,
        int requestedPageSize,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var page = PagedResult.From(response, response.Hotspots, requestedPage, requestedPageSize);
        var paths = ComponentKeys.BuildPathMap(response.Components);

        var hotspots = new List<HotspotSummary>(page.Items.Count);

        foreach (var hotspot in page.Items)
        {
            hotspots.Add(new HotspotSummary
            {
                Key = hotspot.Key,
                File = ComponentKeys.PathFor(hotspot.Component, paths),
                Line = hotspot.Line ?? hotspot.TextRange?.StartLine,
                Message = hotspot.Message,
                SecurityCategory = hotspot.SecurityCategory,
                VulnerabilityProbability = hotspot.VulnerabilityProbability,
                Status = hotspot.Status,
                Resolution = hotspot.Resolution,
                RuleKey = hotspot.RuleKey,
                AssigneeId = hotspot.Assignee,
                CreationDate = hotspot.CreationDate,
                UpdateDate = hotspot.UpdateDate,
                Component = hotspot.Component,
                Url = ComponentKeys.HotspotUrl(baseUrl, hotspot.Project ?? project, hotspot.Key, scope),
            });
        }

        return new HotspotSearchResult
        {
            Hotspots = hotspots,
            Page = page.Page,
            PageSize = page.PageSize,
            TotalCount = page.Total,
            HasMore = HasMore(page),
            Note = CapNote(page.Total) ?? (page.Total == 0 ? HotspotMigrationNote : null),
        };
    }

    /// <summary>
    /// Attached to an empty hotspot search. SonarQube Cloud deprecated hotspots on 16 June 2026 and moves
    /// them into issues tagged <c>former-hotspot</c>, and one project can hold both forms, so an empty
    /// answer here can mean the project's hotspots have all moved - which, without this note, reads as
    /// a project with no security findings at all. It names the reviewed statuses because this search
    /// defaults to every hotspot and <c>searchIssues</c> to the open ones: a reviewed hotspot comes back
    /// as <c>ACCEPTED</c> or <c>FIXED</c>, which that default leaves out.
    /// </summary>
    internal const string HotspotMigrationNote =
        "No hotspots matched. SonarQube Cloud is migrating security hotspots into issues tagged " +
        "former-hotspot, each under the same key: searchIssues with tags=former-hotspot and the same branch or " +
        "pullRequest lists the ones already moved. It leaves out reviewed ones unless issueStatuses names " +
        "ACCEPTED and FIXED.";

    /// <summary>Maps one security hotspot in full, converting the rule's three explanations from HTML.</summary>
    internal static HotspotDetail Hotspot(HotspotShowResponseDto response, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var comments = new List<HotspotComment>(response.Comment?.Count ?? 0);

        // The wire property really is "comment", singular — every other collection in this API is
        // plural, and the obvious spelling deserialises to null with no error.
        foreach (var comment in response.Comment ?? [])
        {
            comments.Add(new HotspotComment
            {
                Key = comment.Key,
                Author = comment.Login,
                Text = comment.Markdown ?? comment.HtmlText,
                CreatedAt = comment.CreatedAt,
            });
        }

        var changelog = new List<HotspotChangelogEntry>(response.Changelog?.Count ?? 0);

        foreach (var entry in response.Changelog ?? [])
        {
            var changes = new List<HotspotChange>(entry.Diffs?.Count ?? 0);

            foreach (var diff in entry.Diffs ?? [])
            {
                changes.Add(new HotspotChange
                {
                    Field = diff.Key,
                    OldValue = diff.OldValue,
                    NewValue = diff.NewValue,
                });
            }

            changelog.Add(new HotspotChangelogEntry
            {
                User = entry.User,
                UserName = entry.UserName,
                CreationDate = entry.CreationDate,
                Changes = changes,
            });
        }

        var rule = response.Rule is null ? null : new HotspotRule
        {
            Key = response.Rule.Key,
            Name = response.Rule.Name,
            RiskDescription = Prose(response.Rule.RiskDescription),
            VulnerabilityDescription = Prose(response.Rule.VulnerabilityDescription),
            FixRecommendations = Prose(response.Rule.FixRecommendations),
        };

        return new HotspotDetail
        {
            Key = response.Key,
            File = response.Component?.Path ?? ComponentKeys.PathFor(response.Component?.Key, ComponentKeys.NoComponents),
            Line = response.Line ?? response.TextRange?.StartLine,
            Message = response.Message,
            Status = response.Status,
            Resolution = response.Resolution,
            SecurityCategory = response.Rule?.SecurityCategory,
            VulnerabilityProbability = response.Rule?.VulnerabilityProbability,

            // A login here, unlike the UUID the search endpoint reports under the same name.
            Assignee = response.Assignee,
            Rule = rule,
            Comments = comments,
            Changelog = changelog,
            CanChangeStatus = response.CanChangeStatus,
            Url = ComponentKeys.HotspotUrl(baseUrl, response.Project?.Key, response.Key, default),
        };
    }

    // -----------------------------------------------------------------------------------------
    // Measures, metrics and coverage
    // -----------------------------------------------------------------------------------------

    /// <summary>Maps one component's measures and diffs them against what was asked for.</summary>
    internal static MeasuresResult Measures(
        MeasuresComponentResponseDto response,
        IReadOnlyList<string> requestedMetrics,
        string project,
        AnalysisScope scope,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var component = response.Component;
        var returned = new HashSet<string>(StringComparer.Ordinal);
        MeasureFormatting.CollectMetrics(component?.Measures, returned);
        var period = Period(response.Periods);

        return new MeasuresResult
        {
            Component = component?.Key,
            Path = component?.Path,
            ProjectKey = component?.Project ?? project,
            Branch = scope.Branch,
            PullRequest = scope.PullRequest,
            NewCodePeriod = period,
            Measures = MeasureFormatting.Values(component?.Measures),
            MissingMetrics = MeasureFormatting.MissingMetrics(requestedMetrics, returned),
            Url = ComponentKeys.ComponentUrl(baseUrl, project, component?.Key, scope),
            Note = NewCodeNote(requestedMetrics, returned, period, scope),
        };
    }

    /// <summary>Maps one page of components with their measures.</summary>
    /// <remarks>
    /// <paramref name="sortByMetric"/> is the resolved rank-by metric, or <see langword="null"/> when
    /// the caller asked for no ranking. It changes how an <em>empty</em> page reads: sorting sends
    /// <c>metricSortFilter=withMeasuresOnly</c>, which drops every component that has no value for
    /// that one metric, so zero rows is a statement about it alone. Without this the missing-metric
    /// diff would name every requested metric — including ones the project measures in the hundreds
    /// of thousands — because none of them appeared on a page that has nothing on it.
    /// </remarks>
    internal static ComponentMeasuresResult TreeMeasures(
        MeasuresComponentTreeResponseDto response,
        IReadOnlyList<string> requestedMetrics,
        string? sortByMetric,
        AnalysisScope scope,
        int requestedPage,
        int requestedPageSize)
    {
        ArgumentNullException.ThrowIfNull(response);

        var page = PagedResult.From(response, response.Components, requestedPage, requestedPageSize);
        var returned = new HashSet<string>(StringComparer.Ordinal);
        var components = new List<ComponentMeasures>(page.Items.Count);

        foreach (var component in page.Items)
        {
            MeasureFormatting.CollectMetrics(component.Measures, returned);

            // The same formatting as every other measure (D25) - letters for ratings, the new-code
            // value lifted out of the period - and then split by which of the two it is.
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            Dictionary<string, string>? newCodeValues = null;

            foreach (var measure in MeasureFormatting.Values(component.Measures))
            {
                if (measure.Value is { } value)
                {
                    values[measure.Metric!] = value;
                }

                if (measure.NewCodeValue is { } newCodeValue)
                {
                    (newCodeValues ??= new Dictionary<string, string>(StringComparer.Ordinal))[measure.Metric!] = newCodeValue;
                }
            }

            components.Add(new ComponentMeasures
            {
                Component = component.Key,
                Path = component.Path ?? component.LongName,
                Qualifier = component.Qualifier,
                Values = values,
                NewCodeValues = newCodeValues,
            });
        }

        // The ranking filter matched nothing, which is not the same as the scope being empty.
        var emptyRanking = page.Total is 0 && !string.IsNullOrEmpty(sortByMetric) ? sortByMetric : null;
        var period = Period(response.Periods);

        return new ComponentMeasuresResult
        {
            Components = components,
            Page = page.Page,
            PageSize = page.PageSize,
            TotalCount = page.Total,
            HasMore = HasMore(page),
            Note = JoinNotes(
                emptyRanking is null ? CapNote(page.Total) : EmptyRankingNote(emptyRanking),
                NewCodeNote(requestedMetrics, returned, period, scope)),
            MissingMetrics = emptyRanking is null
                ? MeasureFormatting.MissingMetrics(requestedMetrics, returned)
                : [emptyRanking],
            NewCodePeriod = period,
        };
    }

    /// <summary>Maps a measure history, saying what its total actually counts.</summary>
    internal static MeasuresHistoryResult History(
        MeasuresHistoryResponseDto response,
        string component,
        int requestedPage,
        int requestedPageSize)
    {
        ArgumentNullException.ThrowIfNull(response);

        var page = PagedResult.From(response, response.Measures, requestedPage, requestedPageSize);
        var metrics = new List<MetricHistory>(page.Items.Count);

        foreach (var measure in page.Items)
        {
            var history = new List<MeasureHistoryPoint>(measure.History?.Count ?? 0);

            foreach (var entry in measure.History ?? [])
            {
                history.Add(new MeasureHistoryPoint
                {
                    Date = entry.Date,
                    Value = MeasureFormatting.Format(measure.Metric, entry.Value),
                });
            }

            metrics.Add(new MetricHistory { Metric = measure.Metric, History = history });
        }

        // The paging on this endpoint is over analyses, and every requested metric shares the page.
        // Left unsaid, a totalCount of 29 for two metrics reads as a wrong item count.
        return new MeasuresHistoryResult
        {
            Component = component,
            Metrics = metrics,
            Page = page.Page,
            PageSize = page.PageSize,
            TotalCount = page.Total,
            HasMore = page.Total is { } total && (long) page.Page * page.PageSize < total,
            Note = "totalCount is the number of analyses in the project's history, not the number of measures; " +
                   "each metric's series is paged over the same analyses.",
        };
    }

    /// <summary>
    /// Filters the metric catalogue client-side.
    /// </summary>
    /// <remarks>
    /// The endpoint has no query parameter of its own, and it returns every metric in one call — so
    /// filtering here is both cheaper than paging and more useful, because a substring match over
    /// key, name and description finds <c>duplicated_lines_density</c> from the word "duplication".
    /// <c>DATA</c> and <c>DISTRIB</c> metrics are dropped by default: their values are multi-kilobyte
    /// blobs of per-line data that no model can act on.
    /// </remarks>
    internal static MetricListResult Metrics(
        MetricsSearchResponseDto response,
        string? query,
        string? domain,
        bool includeDataMetrics)
    {
        ArgumentNullException.ThrowIfNull(response);

        var metrics = new List<MetricSummary>();
        var dropped = 0;

        foreach (var metric in response.Metrics ?? [])
        {
            if (string.IsNullOrEmpty(metric.Key))
            {
                continue;
            }

            if (!includeDataMetrics && IsBulkMetric(metric.Type))
            {
                dropped++;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(domain)
                && !string.Equals(metric.Domain, domain.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(query) && !MatchesQuery(metric, query.Trim()))
            {
                continue;
            }

            metrics.Add(new MetricSummary
            {
                Key = metric.Key,
                Name = metric.Name,
                Type = metric.Type,
                Domain = metric.Domain,
                Description = metric.Description,

                // direction, not a boolean the API sends: 1 means higher is better, -1 means lower
                // is, 0 means the metric is neither good nor bad.
                HigherIsBetter = metric.Direction switch
                {
                    > 0 => true,
                    < 0 => false,
                    _ => null,
                },
            });
        }

        var note = dropped > 0
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"{dropped} metric(s) of type DATA or DISTRIB were left out because their values are " +
                $"multi-kilobyte per-line blobs; pass includeDataMetrics=true to include them.")
            : null;

        return new MetricListResult
        {
            Metrics = metrics,
            TotalCount = metrics.Count,
            Note = note,
        };
    }

    /// <summary>
    /// Maps a file's per-line coverage facts, dropping the source text.
    /// </summary>
    /// <param name="response">The lines SonarQube returned.</param>
    /// <param name="component">The component key that was read.</param>
    /// <param name="project">The project, for the deep link.</param>
    /// <param name="from">First line requested.</param>
    /// <param name="to">Last line requested.</param>
    /// <param name="onlyUncovered">Whether <c>lines</c> keeps only the lines worth writing a test for.</param>
    /// <param name="scope">The branch or pull request the call was scoped to.</param>
    /// <param name="baseUrl">The configured origin, for the deep link.</param>
    internal static FileCoverageResult Coverage(
        SourcesLinesResponseDto response,
        string component,
        string project,
        int from,
        int to,
        bool onlyUncovered,
        AnalysisScope scope,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var uncovered = new List<int>();
        var partial = new List<int>();
        var newLines = new List<int>();
        var duplicated = new List<int>();
        var lines = new List<FileCoverageLine>();
        var measured = false;
        var lastLine = 0;

        foreach (var line in response.Sources ?? [])
        {
            if (line.Line is not { } number)
            {
                continue;
            }

            lastLine = Math.Max(lastLine, number);

            var hits = line.LineHits;
            var conditions = line.Conditions;
            var covered = line.CoveredConditions;

            measured |= hits is not null;

            var isUncovered = hits == 0;

            // `covered ?? 0` rather than the lifted comparison: an absent coveredConditions beside a
            // present conditions would make `covered < conditions` false and hide a branch line that
            // nothing exercised. SonarQube has never been seen to omit it — 39 branch lines across
            // five files all carried both — but the cost of being wrong is a line the caller is told
            // is fully covered, and the cost of hardening it is one operator.
            var isPartial = hits > 0 && conditions > 0 && (covered ?? 0) < conditions;

            if (isUncovered)
            {
                uncovered.Add(number);
            }

            if (isPartial)
            {
                partial.Add(number);
            }

            if (line.IsNew == true)
            {
                newLines.Add(number);
            }

            if (line.Duplicated == true)
            {
                duplicated.Add(number);
            }

            // An entry only for a line that has something the lists above cannot say (D35): a hit
            // count on a covered line, a branch count on a branching one. A line with no coverage
            // data, or uncovered with no branches, is fully described by the lists already, and so
            // is whether a line is new or duplicated. The source text is never returned: it arrives
            // as syntax-highlighted HTML, the agent already has the file, and it would be most of the
            // payload.
            var hasBranches = conditions > 0;
            var wanted = onlyUncovered ? isUncovered || isPartial : hits is not null;

            if (wanted && (hits > 0 || hasBranches))
            {
                lines.Add(new FileCoverageLine
                {
                    Line = number,
                    Hits = hits,
                    Conditions = conditions,
                    CoveredConditions = covered,
                });
            }
        }

        return new FileCoverageResult
        {
            Component = component,
            Path = ComponentKeys.PathIn(component, project),
            From = from,
            To = to,
            UncoveredLines = uncovered,
            PartiallyCoveredLines = partial,
            NewLines = newLines,
            DuplicatedLines = duplicated,
            Lines = lines,
            // sources/lines stops at the file's last line, so an answer that ends before `to` has
            // reached the end of the file, and from 1 that is the whole of it. An answer that reaches
            // `to` may have more file after it, which is all a file of exactly that length can say.
            Note = CoverageNote(
                measured,
                wholeFile: from == 1 && lastLine < to,
                uncovered.Count == 0 && partial.Count == 0,
                onlyUncovered,
                from,
                to),
            Url = ComponentKeys.ComponentUrl(baseUrl, project, component, scope),
        };
    }

    /// <summary>
    /// Joins a file's duplicated blocks to the files they are in (C21): each duplication becomes the
    /// file read's own blocks and its copies elsewhere, every block a line range and every file a path.
    /// </summary>
    /// <remarks>
    /// Two caps keep the result inline (D35, D37): the duplications holding the file's first
    /// <see cref="ResultBudget.DuplicationBlocks"/> blocks are listed and the rest are counted, and at
    /// most <see cref="ResultBudget.DuplicationCopies"/> copies are listed, shared evenly between the
    /// duplications, each counting the rest of its own in <c>moreCopies</c>.
    /// </remarks>
    /// <param name="response">What SonarQube returned.</param>
    /// <param name="component">The component key that was read.</param>
    /// <param name="project">The project, for the deep link and for telling a copy's project apart.</param>
    /// <param name="scope">The branch or pull request the call was scoped to.</param>
    /// <param name="baseUrl">The configured origin, for the deep link.</param>
    internal static DuplicationsResult Duplications(
        DuplicationsShowResponseDto response,
        string component,
        string project,
        AnalysisScope scope,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var files = response.Files ?? new Dictionary<string, DuplicationFileDto>();

        // The file read is the entry carrying its key. SonarQube resolves the file by that key, so it
        // comes back spelled the same.
        var ownReference = files
            .FirstOrDefault(file => string.Equals(file.Value.Key, component, StringComparison.Ordinal))
            .Key;
        var ownProject = ownReference is not null ? files[ownReference].Project ?? project : project;

        var listed = new List<(List<DuplicatedBlock> Blocks, List<DuplicationCopy> Copies)>();
        var duplications = 0;
        var listedBlocks = 0;
        var full = false;

        foreach (var duplication in response.Duplications ?? [])
        {
            var blocks = new List<DuplicatedBlock>();
            var copies = new List<DuplicationCopy>();

            foreach (var block in duplication.Blocks ?? [])
            {
                if (block.From is not { } from || block.Ref is not { } reference)
                {
                    continue;
                }

                // A block is `size` lines from `from`, so its last line is one less than their sum.
                var to = from + Math.Max(block.Size ?? 1, 1) - 1;

                if (string.Equals(reference, ownReference, StringComparison.Ordinal))
                {
                    blocks.Add(new DuplicatedBlock { From = from, To = to });
                }
                else if (files.TryGetValue(reference, out var file))
                {
                    // On a pull request, a file the pull request did not change comes back with no
                    // project at all; it is in the pull request's project, which is the file read's.
                    copies.Add(new DuplicationCopy
                    {
                        Path = file.Key is null ? file.Name : ComponentKeys.PathIn(file.Key, file.Project ?? ownProject),
                        From = from,
                        To = to,
                        Project = file.Project is not null && !string.Equals(file.Project, ownProject, StringComparison.Ordinal)
                            ? file.Project
                            : null,
                    });
                }
            }

            if (blocks.Count == 0 && copies.Count == 0)
            {
                continue;
            }

            duplications++;

            // Whole duplications past the block cap are left out rather than thinned: a duplication
            // listed without some of the file's own blocks would misstate what to edit. The first one
            // is always listed.
            full |= listed.Count > 0 && listedBlocks + blocks.Count > ResultBudget.DuplicationBlocks;

            if (!full)
            {
                listed.Add((blocks, copies));
                listedBlocks += blocks.Count;
            }
        }

        var perDuplication = listed.Count == 0 ? 0 : Math.Max(1, ResultBudget.DuplicationCopies / listed.Count);
        var copyBudget = ResultBudget.DuplicationCopies;
        var unlistedCopies = 0;
        var result = new List<Duplication>(listed.Count);

        foreach (var (blocks, copies) in listed)
        {
            var take = Math.Min(copies.Count, Math.Min(perDuplication, copyBudget));
            var more = copies.Count - take;

            copyBudget -= take;
            unlistedCopies += more;

            result.Add(new Duplication
            {
                Blocks = blocks,
                Copies = more == 0 ? copies : copies.GetRange(0, take),
                MoreCopies = more > 0 ? more : null,
            });
        }

        return new DuplicationsResult
        {
            Path = ComponentKeys.PathIn(component, ownProject),
            Duplications = result,
            Note = DuplicationsNote(duplications, result.Count, listedBlocks, unlistedCopies, perDuplication),
            Url = ComponentKeys.ComponentUrl(baseUrl, project, component, scope),
        };
    }

    // -----------------------------------------------------------------------------------------
    // Write results
    // -----------------------------------------------------------------------------------------

    /// <summary>Maps the result of a transition, with the transitions that are legal afterwards.</summary>
    internal static IssueTransitionResult Transition(
        IssueOperationResponseDto response,
        IReadOnlyList<string>? availableTransitions,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var issue = response.Issue;
        var paths = ComponentKeys.BuildPathMap(response.Components);

        return new IssueTransitionResult
        {
            Key = issue?.Key,
            IssueStatus = issue?.IssueStatus,
            Status = issue?.Status,
            Resolution = issue?.Resolution,
            Message = issue?.Message,
            File = ComponentKeys.PathFor(issue?.Component, paths),
            Line = issue?.Line ?? issue?.TextRange?.StartLine,
            AvailableTransitions = availableTransitions ?? issue?.Transitions ?? [],
            Url = ComponentKeys.IssueUrl(baseUrl, issue?.Project, issue?.Key, default),
        };
    }

    /// <summary>
    /// Maps a transition SonarQube applied when the issue could not be read back for the transitions
    /// that are legal next (D38): the new state the operation answered with, and no list.
    /// </summary>
    /// <param name="response">The operation's answer, which carries the issue's new state.</param>
    /// <param name="reason">Why the read-back failed, from <see cref="FollowUpFailure.Describe"/>.</param>
    /// <param name="baseUrl">The server base URL.</param>
    internal static IssueTransitionResult TransitionNotReadBack(
        IssueOperationResponseDto response,
        string reason,
        string baseUrl) =>
        Transition(response, availableTransitions: null, baseUrl) with
        {
            AvailableTransitions = null,
            Note = "The transition was applied: SonarQube answered with the issue's new state, which this result " +
                   "reports. The transitions legal from that state could not be read back (" + reason + "), so " +
                   "availableTransitions is absent, not empty. Do not apply the transition again; call getIssue for " +
                   "what is legal next.",
        };

    /// <summary>Maps the result of an assignment.</summary>
    internal static IssueAssignResult Assign(IssueOperationResponseDto response, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var issue = response.Issue;
        var paths = ComponentKeys.BuildPathMap(response.Components);

        return new IssueAssignResult
        {
            Key = issue?.Key,
            Assignee = issue?.Assignee,
            Message = issue?.Message,
            File = ComponentKeys.PathFor(issue?.Component, paths),
            Line = issue?.Line ?? issue?.TextRange?.StartLine,
            Url = ComponentKeys.IssueUrl(baseUrl, issue?.Project, issue?.Key, default),
        };
    }

    /// <summary>Maps the result of a comment, picking the newest comment as the one just posted.</summary>
    internal static IssueCommentResult Comment(IssueOperationResponseDto response, string fallbackText, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var issue = response.Issue;
        var paths = ComponentKeys.BuildPathMap(response.Components);
        var newest = NewestComment(issue?.Comments);

        return new IssueCommentResult
        {
            Key = issue?.Key,
            CommentKey = newest?.Key,
            Text = newest?.Markdown ?? newest?.HtmlText ?? fallbackText,
            CreatedAt = newest?.CreatedAt,
            Message = issue?.Message,
            File = ComponentKeys.PathFor(issue?.Component, paths),
            Url = ComponentKeys.IssueUrl(baseUrl, issue?.Project, issue?.Key, default),
        };
    }

    /// <summary>Maps a hotspot's state after a status change, read back from <c>hotspots/show</c>.</summary>
    internal static HotspotStatusResult HotspotStatus(HotspotShowResponseDto response, string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        return new HotspotStatusResult
        {
            Key = response.Key,
            Status = response.Status,
            Resolution = response.Resolution,
            Message = response.Message,
            File = response.Component?.Path ?? ComponentKeys.PathFor(response.Component?.Key, ComponentKeys.NoComponents),
            Line = response.Line ?? response.TextRange?.StartLine,
            Url = ComponentKeys.HotspotUrl(baseUrl, response.Project?.Key, response.Key, default),
        };
    }

    /// <summary>
    /// Maps a status change SonarQube recorded when the hotspot could not be read back (D38): the
    /// status and resolution that were requested, and nothing only the read-back knows — not even the
    /// link, which needs the hotspot's project.
    /// </summary>
    /// <param name="hotspotKey">The hotspot.</param>
    /// <param name="status">The status that was set.</param>
    /// <param name="resolution">The resolution that was set, if any.</param>
    /// <param name="reason">Why the read-back failed, from <see cref="FollowUpFailure.Describe"/>.</param>
    internal static HotspotStatusResult HotspotStatusNotReadBack(
        string hotspotKey,
        string status,
        string? resolution,
        string reason) => new()
        {
            Key = hotspotKey,
            Status = status,
            Resolution = resolution,
            Note = "SonarQube Cloud recorded status " + status +
                   (resolution is null ? "," : " with resolution " + resolution + ",") +
                   " but the hotspot could not be read back afterwards (" + reason + "), so this reports the status " +
                   "as it was requested, without the hotspot's message, file, line and link. Setting it again changes " +
                   "nothing but would append any comment a second time; call getHotspot to read it.",
        };

    // -----------------------------------------------------------------------------------------
    // Shared helpers
    // -----------------------------------------------------------------------------------------

    /// <summary>
    /// Whether another page exists. Both halves matter: an empty page is the last one whatever the
    /// total says, and a total SonarQube did not report is not one this server may invent.
    /// </summary>
    private static bool HasMore<T>(PagedResult<T> page) =>
        page.Items.Count > 0 && page.Total is { } total && (long) page.Page * page.PageSize < total;

    /// <summary>
    /// Explains a ranking that came back empty, which is a fact about one metric and not about the
    /// scope.
    /// </summary>
    /// <remarks>
    /// Sorting sends <c>metricSortFilter=withMeasuresOnly</c>, so "rank these files by coverage" in a
    /// project that publishes no coverage answers with zero components — and every other metric the
    /// caller asked for goes unreported too, having had no row to appear on. Saying which metric
    /// emptied the page is what stops that being read as "this project measures nothing".
    /// </remarks>
    private static string EmptyRankingNote(string sortByMetric) =>
        "No component under this scope has a value for " + sortByMetric + ", so the ranking is empty and " +
        "missingMetrics names that metric alone — the other requested metrics were not reported because " +
        "there was no row to report them on. " + sortByMetric + " is not measured here; it is not measured " +
        "as zero. Read one component with getComponentMeasures to see what is measured, or call listMetrics " +
        "to check the key exists.";

    /// <summary>The scope's new-code period, from the period definitions on the response envelope.</summary>
    private static NewCodePeriod? Period(IReadOnlyList<MeasurePeriodDto>? periods)
    {
        var period = MeasureFormatting.FirstNewCodePeriod(periods);

        return period is null || (period.Mode is null && period.Date is null && period.Parameter is null)
            ? null
            : new NewCodePeriod { Mode = period.Mode, Since = period.Date, Parameter = period.Parameter };
    }

    /// <summary>
    /// Says what new code is where the response leaves it unsaid: on a pull request, and on a branch
    /// that has no new-code period.
    /// </summary>
    /// <remarks>
    /// Both are silent on the wire. A pull request's response never carries a period, because its new
    /// code is its own diff; and a branch with none answers every <c>new_*</c> metric by leaving it
    /// out, which <c>missingMetrics</c> alone reads as "not measured" rather than as "this branch has
    /// no new code to measure". Nothing is said when no <c>new_*</c> metric was asked for.
    /// </remarks>
    private static string? NewCodeNote(
        IReadOnlyList<string> requestedMetrics,
        IReadOnlyCollection<string> returned,
        NewCodePeriod? period,
        AnalysisScope scope)
    {
        if (period is not null)
        {
            return null;
        }

        if (scope.PullRequest is not null)
        {
            return requestedMetrics.Any(MeasureFormatting.IsNewCode)
                ? "On a pull request, new code is the pull request's diff against its target branch, so there " +
                  "is no newCodePeriod and every newCodeValue measures that diff."
                : null;
        }

        var missing = requestedMetrics
            .Where(metric => MeasureFormatting.IsNewCode(metric) && !returned.Contains(metric))
            .ToArray();

        return missing.Length == 0
            ? null
            : "SonarQube reported no new-code period for this branch, and without one it computes no new_* " +
              "metric: " + string.Join(", ", missing) + (missing.Length == 1
                  ? " is missing for that reason, not because its value is zero."
                  : " are missing for that reason, not because their values are zero.");
    }

    /// <summary>Puts two optional notes into one, in the order given.</summary>
    private static string? JoinNotes(string? first, string? second) =>
        first is null ? second : second is null ? first : first + " " + second;

    /// <summary>Warns when the 10,000-result window is in reach, before the caller pages into it.</summary>
    private static string? CapNote(int? total) =>
        total >= SonarApiClient.MaxResultWindow
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"totalCount is {total}, and SonarQube Cloud only lets the first {SonarApiClient.MaxResultWindow} " +
                $"results be paged through. Narrow the filter to reach the rest.")
            : null;

    private static List<Impact> Impacts(IReadOnlyList<ImpactDto>? impacts)
    {
        if (impacts is null || impacts.Count == 0)
        {
            return [];
        }

        var mapped = new List<Impact>(impacts.Count);

        foreach (var impact in impacts)
        {
            mapped.Add(new Impact
            {
                SoftwareQuality = impact.SoftwareQuality,
                Severity = impact.Severity,
            });
        }

        return mapped;
    }

    private static List<IssueComment> Comments(IReadOnlyList<IssueCommentDto>? comments)
    {
        if (comments is null || comments.Count == 0)
        {
            return [];
        }

        var mapped = new List<IssueComment>(comments.Count);

        foreach (var comment in comments)
        {
            mapped.Add(new IssueComment
            {
                Key = comment.Key,
                Author = comment.Login,
                Text = comment.Markdown ?? comment.HtmlText,
                CreatedAt = comment.CreatedAt,
            });
        }

        return mapped;
    }

    private static List<IssueFlow> Flows(
        IReadOnlyList<FlowDto>? flows,
        IReadOnlyDictionary<string, string> paths)
    {
        if (flows is null || flows.Count == 0)
        {
            return [];
        }

        var mapped = new List<IssueFlow>(flows.Count);

        foreach (var flow in flows)
        {
            var locations = new List<IssueFlowLocation>(flow.Locations?.Count ?? 0);

            foreach (var location in flow.Locations ?? [])
            {
                locations.Add(new IssueFlowLocation
                {
                    File = ComponentKeys.PathFor(location.Component, paths),
                    Line = location.TextRange?.StartLine,
                    Message = location.Msg,
                });
            }

            mapped.Add(new IssueFlow { Locations = locations });
        }

        return mapped;
    }

    private static IssueTextRange? TextRange(TextRangeDto? range) =>
        range is null
            ? null
            : new IssueTextRange
            {
                StartLine = range.StartLine,
                EndLine = range.EndLine,
                StartOffset = range.StartOffset,
                EndOffset = range.EndOffset,
            };

    /// <summary>
    /// The issue's file path, or nothing for an issue raised on the project itself: the sidecar's
    /// "path" for a project is its display name, which would read as a file that does not exist.
    /// </summary>
    private static string? IssueFile(IssueDto issue, IReadOnlyDictionary<string, string> paths) =>
        string.IsNullOrEmpty(issue.Component) || string.Equals(issue.Component, issue.Project, StringComparison.Ordinal)
            ? null
            : ComponentKeys.PathFor(issue.Component, paths);

    /// <summary>The issue's last line, when it covers more than one — otherwise nothing to say.</summary>
    private static int? EndLine(IssueDto issue)
    {
        var start = issue.Line ?? issue.TextRange?.StartLine;
        var end = issue.TextRange?.EndLine;

        return end is not null && end != start ? end : null;
    }

    /// <summary>Builds the rule-key-to-name map the issue mappers join on.</summary>
    /// <summary>
    /// Turns the facet arrays into grouped counts a model can read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Three translations happen here and each one exists because the raw shape is misleading. The
    /// <c>fileUuids</c> facet reports internal UUIDs, joined back to paths through the response's own
    /// component sidecar. The <c>rules</c> facet reports rule keys, labelled with rule names from the
    /// <c>rules</c> sidecar when it was asked for. And the <c>assignees</c> facet uses the
    /// <b>empty string</b> for unassigned issues, which would otherwise render as a nameless bucket.
    /// </para>
    /// <para>
    /// The facets come back in the order they were requested rather than the order SonarQube listed
    /// them, and each is marked truncated at the endpoint's hundred-value cap — a cap SonarQube
    /// applies with no marker of its own.
    /// </para>
    /// </remarks>
    /// <param name="response">The search response, which carried <c>facets</c>.</param>
    /// <param name="requested">The groupings that were asked for, in the caller's vocabulary.</param>
    /// <param name="scope">The branch or pull request the counts are for.</param>
    /// <param name="project">The project the counts are for.</param>
    /// <param name="effortMode">Whether the counts are remediation minutes rather than issues.</param>
    /// <param name="baseUrl">The server base URL, for the composed link.</param>
    internal static IssueSummaryResult IssueSummary(
        IssuesSearchResponseDto response,
        IReadOnlyList<string> requested,
        AnalysisScope scope,
        string project,
        bool effortMode,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(requested);

        var paths = ComponentKeys.BuildUuidPathMap(response.Components);
        var ruleNames = RuleNames(response.Rules);
        var facets = new List<IssueFacet>(requested.Count);

        foreach (var groupBy in requested)
        {
            var wireName = ToolDefaults.FacetWireName(groupBy);
            var facet = response.Facets?.FirstOrDefault(candidate =>
                string.Equals(candidate.Property, wireName, StringComparison.Ordinal));

            var values = facet?.Values ?? [];
            var buckets = new List<IssueFacetBucket>(values.Count);

            foreach (var value in values)
            {
                buckets.Add(new IssueFacetBucket
                {
                    Value = FacetValue(groupBy, value.Val, paths),
                    Label = FacetLabel(groupBy, value.Val, ruleNames),
                    Count = value.Count.GetValueOrDefault(),
                });
            }

            buckets.Sort(static (left, right) => right.Count.CompareTo(left.Count));

            facets.Add(new IssueFacet
            {
                GroupBy = groupBy,
                Buckets = buckets,
                Truncated = buckets.Count >= FacetValueCap,
            });
        }

        return new IssueSummaryResult
        {
            ProjectKey = project,
            Branch = scope.Branch,
            PullRequest = scope.PullRequest,
            MatchingIssues = response.Total.GetValueOrDefault(),
            TotalEffortMinutes = response.EffortTotal,
            CountedIn = effortMode ? "remediationMinutes" : "issues",
            Facets = facets,
            Note = SummaryNote(facets, effortMode),
            Url = ComponentKeys.ProjectUrl(baseUrl, project, scope),
        };
    }

    /// <summary>Renders one facet value, translating the ones that are not human-readable as sent.</summary>
    private static string FacetValue(
        string groupBy,
        string? value,
        IReadOnlyDictionary<string, string> paths)
    {
        if (string.IsNullOrEmpty(value))
        {
            // The assignees facet buckets unassigned issues under the empty string.
            return string.Equals(groupBy, "assignees", StringComparison.Ordinal) ? "(unassigned)" : "(none)";
        }

        return string.Equals(groupBy, "files", StringComparison.Ordinal)
            ? paths.TryGetValue(value, out var path) ? path : value
            : value;
    }

    /// <summary>The human-readable expansion of a facet value, when the response carried one.</summary>
    private static string? FacetLabel(
        string groupBy,
        string? value,
        IReadOnlyDictionary<string, string> ruleNames)
    {
        if (!string.Equals(groupBy, "rules", StringComparison.Ordinal) || string.IsNullOrEmpty(value))
        {
            return null;
        }

        return ruleNames.TryGetValue(value, out var name) ? name : null;
    }

    /// <summary>
    /// Says the two things about these numbers a caller cannot see: that a truncated facet is not
    /// the whole list, and that a facet ignores its own filter.
    /// </summary>
    private static string SummaryNote(IReadOnlyList<IssueFacet> facets, bool effortMode)
    {
        var notes = new List<string>(3);

        var truncated = facets.Where(facet => facet.Truncated).Select(facet => facet.GroupBy).ToArray();

        if (truncated.Length > 0)
        {
            notes.Add(
                "SonarQube caps a grouping at " + FacetValueCap.ToString(CultureInfo.InvariantCulture) +
                " values and " + string.Join(", ", truncated) + " reached it, so the smallest buckets are " +
                "missing; narrow the search to see them.");
        }

        notes.Add(
            "Each grouping is computed with its own filter removed, so counts under a field the search " +
            "also filtered on describe the search without that one filter and will not add up to " +
            "matchingIssues.");

        if (effortMode)
        {
            notes.Add("Counts are estimated remediation minutes, not issue counts.");
        }

        return string.Join(" ", notes);
    }

    /// <summary>
    /// Maps an issue's changelog, oldest first.
    /// </summary>
    /// <param name="response">The changelog response.</param>
    /// <param name="issueKey">The issue the history belongs to.</param>
    /// <param name="project">The project, for the composed link.</param>
    /// <param name="authenticated">Whether a credential is configured; an empty list means different things without one.</param>
    /// <param name="baseUrl">The server base URL.</param>
    internal static IssueChangelogResult Changelog(
        IssueChangelogResponseDto response,
        string issueKey,
        string? project,
        bool authenticated,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var entries = new List<IssueChangeEntry>(response.Changelog?.Count ?? 0);

        foreach (var entry in response.Changelog ?? [])
        {
            var diffs = new List<IssueChangeDiff>(entry.Diffs?.Count ?? 0);

            foreach (var diff in entry.Diffs ?? [])
            {
                diffs.Add(new IssueChangeDiff
                {
                    Field = diff.Key,
                    From = diff.OldValue,
                    To = diff.NewValue,
                });
            }

            entries.Add(new IssueChangeEntry
            {
                Date = entry.CreationDate,
                Author = entry.User,
                AuthorName = entry.UserName,
                Changes = diffs,
            });
        }

        string? note = null;

        if (entries.Count == 0)
        {
            note = authenticated
                ? "No recorded changes: nobody has transitioned, assigned or re-tagged this issue since it was raised."
                : "No recorded changes - but this server has no token configured, and SonarQube answers an " +
                  "anonymous changelog request with an empty list rather than refusing it, so this cannot be " +
                  "read as nothing having happened. Set SONARQUBE_TOKEN and restart to see the history.";
        }

        return new IssueChangelogResult
        {
            IssueKey = issueKey,
            Entries = entries,
            Note = note,
            Url = ComponentKeys.IssueUrl(baseUrl, project, issueKey, default),
        };
    }

    /// <summary>
    /// Maps the Compute Engine's queue and last task, and says what the state means.
    /// </summary>
    /// <param name="response">The <c>ce/component</c> response.</param>
    /// <param name="project">The project the tasks belong to.</param>
    /// <param name="baseUrl">The server base URL.</param>
    internal static AnalysisStatusResult AnalysisStatus(
        CeComponentResponseDto response,
        string project,
        string baseUrl)
    {
        ArgumentNullException.ThrowIfNull(response);

        var pending = (response.Queue ?? []).Select(MapTask).ToArray();
        var latest = response.Current is null ? null : MapTask(response.Current);

        return new AnalysisStatusResult
        {
            ProjectKey = project,
            AnalysisInProgress = pending.Length > 0,
            Pending = pending,
            Latest = latest,
            Note = AnalysisNote(pending, latest),
            Url = ComponentKeys.ProjectUrl(baseUrl, project, default),
        };
    }

    /// <summary>
    /// Maps how a <c>waitForAnalysis</c> call ended, and says what to do next.
    /// </summary>
    /// <param name="outcome">The wait's end state and its last observation.</param>
    /// <param name="commit">The commit waited for.</param>
    /// <param name="project">The project waited on.</param>
    /// <param name="scope">The scope waited on.</param>
    /// <param name="gate">The quality gate, read once the analysis succeeded.</param>
    /// <param name="baseUrl">The server base URL.</param>
    /// <param name="gateUnread">
    /// Why the gate of a successful analysis could not be read, from <see cref="FollowUpFailure.Describe"/>,
    /// or <see langword="null"/> when it was read or was not to be.
    /// </param>
    internal static AnalysisWaitResult WaitedAnalysis(
        AnalysisWaitOutcome outcome,
        string commit,
        string project,
        AnalysisScope scope,
        QualityGateResult? gate,
        string baseUrl,
        string? gateUnread = null)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        var last = outcome.Last;
        var lastTask = last.LastTask is null ? null : MapTask(last.LastTask);
        var waitedSeconds = (int) Math.Round(outcome.Waited.TotalSeconds, MidpointRounding.AwayFromZero);

        return new AnalysisWaitResult
        {
            Done = outcome.State is AnalysisWait.Analysed or AnalysisWait.Failed,
            Outcome = outcome.State,
            Commit = commit,
            ProjectKey = project,
            Branch = scope.Branch,
            PullRequest = scope.PullRequest,
            WaitedSeconds = waitedSeconds,
            CommitSha = last.CommitSha,
            PendingTasks = last.Pending.Count,
            LastTask = lastTask,
            QualityGate = gate,
            Note = WaitNote(outcome.State, last, lastTask, commit, scope, gate, gateUnread, waitedSeconds),
            Url = ComponentKeys.ProjectUrl(baseUrl, project, scope),
        };
    }

    /// <summary>Turns a wait's end state into the caller's next move.</summary>
    private static string WaitNote(
        string state,
        AnalysisObservation last,
        AnalysisTask? lastTask,
        string commit,
        AnalysisScope scope,
        QualityGateResult? gate,
        string? gateUnread,
        int waitedSeconds)
    {
        var name = ScopeOf(scope);
        var waited = waitedSeconds.ToString(CultureInfo.InvariantCulture);

        switch (state)
        {
            case AnalysisWait.Analysed:
            {
                var warnings = lastTask?.WarningCount.GetValueOrDefault() > 0
                    ? " The analysis raised " + lastTask.WarningCount.GetValueOrDefault().ToString(CultureInfo.InvariantCulture) +
                      " scanner warning(s); the CI log has their text."
                    : string.Empty;

                var verdict = gateUnread is null
                    ? " The gate is " + (gate?.Status ?? "NONE") + "."
                    : " Its quality gate could not be read (" + gateUnread + "), so qualityGate is absent; " +
                      "getQualityGateStatus reads it, and the wait need not be repeated.";

                return "SonarQube has finished analysing " + commit + " on " + name + ", so the quality gate, issues " +
                       "and measures now describe that commit." + verdict + warnings;
            }

            case AnalysisWait.Failed:
                return "The analysis of " + name + " " + (lastTask?.Status == "CANCELED" ? "was cancelled" : "FAILED") +
                       ", so every read for it still describes its previous analysis" +
                       (last.CommitSha is { } previous ? " (commit " + previous + ")" : string.Empty) + ". " +
                       (lastTask?.ErrorMessage is { Length: > 0 } message
                           ? "SonarQube reported: " + message
                           : "SonarQube reported no message; the scanner log in CI has the detail.");

            case AnalysisWait.Analysing:
                var queued = last.Pending.Count > 0 && string.Equals(last.Pending[0].Status, "PENDING", StringComparison.Ordinal);

                return "An analysis of " + name + " is still " + (queued ? "queued" : "running") + " after " + waited +
                       " s. Reads answer from the previous analysis until it finishes; call waitForAnalysis again to " +
                       "keep waiting.";

            default:
                var seen = !last.ScopeFound
                    ? "SonarQube has no processed analysis of " + name
                    : last.CommitSha is { } sha
                        ? name + " was last analysed at commit " + sha +
                          (last.AnalysisDate is { } date ? " (" + date.ToString("u", CultureInfo.InvariantCulture) + ")" : string.Empty) +
                          ", not " + commit
                        : name + "'s last analysis recorded no commit, so " + commit + " cannot be matched against it";

                var earlierFailure = lastTask is not null && (lastTask.Status is "FAILED" or "CANCELED")
                    ? " Its last analysis task " + (lastTask.Status == "CANCELED" ? "was cancelled" : "FAILED") +
                      " before this wait began" +
                      (lastTask.ErrorMessage is { Length: > 0 } reason ? " (" + reason + ")" : string.Empty) +
                      "; if that was this commit's report, the commit will not appear."
                    : string.Empty;

                return seen + ", and nothing is queued for it after " + waited + " s. Either the CI has not uploaded " +
                       "this commit's report yet, or it is analysed under another branch or pull request - " +
                       "listPullRequests and listBranches report each scope's commitSha. Call waitForAnalysis again " +
                       "once the CI's scanner step has run." + earlierFailure;
        }
    }

    /// <summary>Names a scope the way the notes do, main branch included.</summary>
    private static string ScopeOf(AnalysisScope scope) =>
        scope.PullRequest is { } pullRequest ? "pull request " + pullRequest
        : scope.Branch is { } branch ? "branch " + branch
        : "the main branch";

    /// <summary>Maps one Compute Engine task, reconciling the two names for its finish time.</summary>
    private static AnalysisTask MapTask(CeTaskDto task) => new()
    {
        Id = task.Id,
        Status = task.Status,
        Branch = task.Branch,
        PullRequest = task.PullRequest,
        AnalysisId = task.AnalysisId,
        SubmittedAt = task.SubmittedAt,
        StartedAt = task.StartedAt,

        // Cloud sends executedAt; the endpoint's published example calls the same field finishedAt.
        FinishedAt = task.ExecutedAt ?? task.FinishedAt,
        ExecutionTimeMs = task.ExecutionTimeMs,
        SubmittedBy = task.SubmitterLogin,
        ErrorMessage = task.ErrorMessage,
        ErrorType = task.ErrorType,
        WarningCount = task.WarningCount,
        Warnings = task.Warnings ?? [],
    };

    /// <summary>Turns the task state into the caller's next move, which is the point of the tool.</summary>
    private static string AnalysisNote(AnalysisTask[] pending, AnalysisTask? latest)
    {
        if (pending.Length > 0)
        {
            var queued = string.Equals(pending[0].Status, "PENDING", StringComparison.Ordinal);

            return "An analysis of " + ScopeOf(pending[0]) + " is " + (queued ? "queued" : "running") +
                   ". Quality gate, issue and measure reads answer from the previous analysis until it " +
                   "finishes, so call this again before trusting them.";
        }

        if (latest is null)
        {
            return "This project has never been analysed, so there are no issues, measures or gate to read yet.";
        }

        if (string.Equals(latest.Status, "FAILED", StringComparison.Ordinal))
        {
            return "The last analysis of " + ScopeOf(latest) + " FAILED, so every measure and gate for it is " +
                   "stale rather than merely bad. " + (latest.ErrorMessage is { Length: > 0 } message
                       ? "SonarQube reported: " + message
                       : "SonarQube reported no message; the scanner log in CI has the detail.");
        }

        var warnings = latest.WarningCount.GetValueOrDefault() > 0
            ? " It raised " + latest.WarningCount.GetValueOrDefault().ToString(CultureInfo.InvariantCulture) +
              " scanner warning(s); reading the texts needs Execute Analysis rights, so look in the CI log."
            : string.Empty;

        return "Nothing is queued. The last analysis of " + ScopeOf(latest) + " finished with status " +
               (latest.Status ?? "unknown") + ", so reads reflect it." + warnings;
    }

    /// <summary>Names the scope a task analysed, main branch included.</summary>
    private static string ScopeOf(AnalysisTask task) =>
        task.PullRequest is { Length: > 0 } pullRequest ? "pull request " + pullRequest
        : task.Branch is { Length: > 0 } branch ? "branch " + branch
        : "the main branch";

    /// <summary>
    /// Maps a bulk change's counts, and says what to do about the ones that did not move.
    /// </summary>
    /// <param name="response">The <c>bulk_change</c> response.</param>
    /// <param name="issueKeys">The keys the change was asked for.</param>
    /// <param name="applied">What was asked for, in the tool's vocabulary.</param>
    internal static BulkUpdateResult BulkUpdate(
        BulkChangeResponseDto response,
        IReadOnlyList<string> issueKeys,
        IReadOnlyList<string> applied)
    {
        ArgumentNullException.ThrowIfNull(response);

        var ignored = response.Ignored.GetValueOrDefault();
        var failed = response.Failures.GetValueOrDefault();

        string? note = null;

        if (ignored > 0 || failed > 0)
        {
            note = "SonarQube reports counts and names no issue, so it cannot say which keys these were. " +
                   "An ignored issue is usually one the requested transition is not legal from - read the " +
                   "keys back with getIssue to see each one's availableTransitions.";
        }

        return new BulkUpdateResult
        {
            IssueKeys = issueKeys,
            Applied = applied,
            Total = response.Total.GetValueOrDefault(),
            Changed = response.Success.GetValueOrDefault(),
            Ignored = ignored,
            Failed = failed,
            Note = note,
        };
    }

    internal static IReadOnlyDictionary<string, string> RuleNames(IReadOnlyList<RuleRefDto>? rules)
    {
        if (rules is null || rules.Count == 0)
        {
            return NoRuleNames;
        }

        var names = new Dictionary<string, string>(rules.Count, StringComparer.Ordinal);

        foreach (var rule in rules)
        {
            if (!string.IsNullOrEmpty(rule.Key) && !string.IsNullOrEmpty(rule.Name))
            {
                names[rule.Key] = rule.Name;
            }
        }

        return names;
    }

    private static string? RuleName(string? ruleKey, IReadOnlyDictionary<string, string> names) =>
        ruleKey is not null && names.TryGetValue(ruleKey, out var name) ? name : null;

    /// <summary>A rule's page. The rule key travels whole, colon included, as one query value.</summary>
    private static string RuleUrl(string baseUrl, string? ruleKey) =>
        baseUrl + "/coding_rules?open=" + Uri.EscapeDataString(ruleKey ?? string.Empty) +
        "&rule_key=" + Uri.EscapeDataString(ruleKey ?? string.Empty);

    /// <summary>Converts a hotspot's HTML prose, dropping it entirely when there was none.</summary>
    private static string? Prose(string? html)
    {
        var (text, _) = HtmlToText.Convert(html, ToolDefaults.MaxRuleSectionChars);
        return text.Length == 0 ? null : text;
    }

    private static IssueCommentDto? NewestComment(IReadOnlyList<IssueCommentDto>? comments)
    {
        if (comments is null || comments.Count == 0)
        {
            return null;
        }

        IssueCommentDto? newest = null;

        foreach (var comment in comments)
        {
            // By timestamp rather than by position: the response's order is not contractual, and the
            // comment just posted is the one with the latest createdAt. A comment with no timestamp
            // still wins over nothing at all.
            if (newest is null
                || (comment.CreatedAt is { } created && (newest.CreatedAt is null || created > newest.CreatedAt)))
            {
                newest = comment;
            }
        }

        return newest;
    }

    private static bool IsBulkMetric(string? type) =>
        string.Equals(type, "DATA", StringComparison.Ordinal) ||
        string.Equals(type, "DISTRIB", StringComparison.Ordinal);

    private static bool MatchesQuery(MetricDto metric, string query) =>
        Contains(metric.Key, query) || Contains(metric.Name, query) || Contains(metric.Description, query);

    private static bool Contains(string? value, string query) =>
        value is not null && value.Contains(query, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Says which lines the result contains, and tells the two ways of arriving at empty arrays
    /// apart.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A file with no coverage data and a range where every line is covered both answer with an empty
    /// <c>uncoveredLines</c> and an empty <c>partiallyCoveredLines</c>, and they mean opposite things.
    /// The unmeasured case has always said so; the clean case used to say nothing, leaving the caller
    /// to infer success from an absence — which is the inference this whole tool exists to prevent.
    /// So it is stated outright.
    /// </para>
    /// <para>
    /// A range with no coverage data is a fact about the file only when the range is the whole file.
    /// Inside a measured file, the lines without executable code — a license header, imports,
    /// declarations — carry no coverage data either, so the top sixty lines of a file with seventeen
    /// uncovered lines further down read exactly like a file nobody measured. Such a range is reported
    /// as itself, with the call that answers for the whole file.
    /// </para>
    /// </remarks>
    /// <param name="measured">Whether any line in the range carried coverage data at all.</param>
    /// <param name="wholeFile">Whether the range started at line 1 and the file ended inside it.</param>
    /// <param name="clean">Whether the range was measured and nothing in it is uncovered or partial.</param>
    /// <param name="onlyUncovered">Whether <c>lines</c> was filtered.</param>
    /// <param name="from">First line read.</param>
    /// <param name="to">Last line read.</param>
    private static string CoverageNote(bool measured, bool wholeFile, bool clean, bool onlyUncovered, int from, int to)
    {
        const string CoveredLinesNote =
            "lines gives the hit and branch counts of every covered or branching line; a line in neither lines " +
            "nor uncoveredLines has no coverage data, which is a comment, a blank line or a declaration.";

        var range = string.Create(CultureInfo.InvariantCulture, $"Lines {from}–{to} were read. ");

        if (!measured && wholeFile)
        {
            return range +
                "SonarQube has no coverage data for this file, so uncoveredLines being empty does not mean the " +
                "file is covered — it means coverage was never measured. Check that the analysis publishes a " +
                "coverage report, or read the project's coverage metric with getComponentMeasures.";
        }

        if (!measured)
        {
            return range +
                "No line in this range has coverage data, which is what a range with no executable line looks " +
                "like: a license header, imports, declarations. It does not say whether the file is measured; " +
                "getComponentMeasures with metricKeys [\"coverage\"] on this file does.";
        }

        if (clean)
        {
            return range +
                "Coverage is measured for this file and no line in this range is uncovered or partially " +
                "covered, so the empty arrays mean covered rather than unmeasured. " +
                (onlyUncovered
                    ? "lines is empty for the same reason; pass onlyUncovered=false for the hit count of every covered line."
                    : CoveredLinesNote);
        }

        return onlyUncovered
            ? range + "lines gives the branch counts of the uncovered and partially covered lines that branch; " +
              "pass onlyUncovered=false for the hit counts of covered lines too."
            : range + CoveredLinesNote;
    }

    /// <summary>
    /// Says that an empty list is SonarQube's answer rather than a gap, and what the two caps left out.
    /// </summary>
    /// <param name="duplications">How many duplications SonarQube sent.</param>
    /// <param name="listed">How many the result lists.</param>
    /// <param name="listedBlocks">How many of the file's own blocks those hold.</param>
    /// <param name="unlistedCopies">How many copies the listed duplications leave out, in all.</param>
    /// <param name="perDuplication">The most copies one duplication lists.</param>
    private static string? DuplicationsNote(
        int duplications, int listed, int listedBlocks, int unlistedCopies, int perDuplication)
    {
        if (duplications == 0)
        {
            return "SonarQube reports no duplicated block in this file. It answers the same for a directory or a " +
                "project, which have no blocks of their own.";
        }

        var note = new StringBuilder();

        if (listed < duplications)
        {
            note.Append(CultureInfo.InvariantCulture,
                $"{duplications - listed} of the file's {duplications} duplications are not listed: the list stops " +
                $"after the ones holding its first {listedBlocks} blocks. getFileCoverage's duplicatedLines has " +
                $"every duplicated line. ");
        }

        if (unlistedCopies > 0)
        {
            note.Append(CultureInfo.InvariantCulture,
                $"{unlistedCopies} copies are not listed: a duplication lists at most {perDuplication}, and " +
                $"moreCopies counts the rest of its own. Every copy has the same code, so the listed ones are " +
                $"enough to see what repeats.");
        }

        return note.Length == 0 ? null : note.ToString().TrimEnd();
    }
}
