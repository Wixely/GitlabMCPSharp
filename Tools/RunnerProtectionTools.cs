using System.ComponentModel;
using System.Net.Http.Json;
using System.Text.Json;
using GitlabMCPSharp.Services;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace GitlabMCPSharp.Tools;

[McpServerToolType]
public static class RunnerProtectionTools
{
    private static readonly JsonSerializerOptions RunnerJson = new(JsonOpts.Default)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    [McpServerTool(Name = "gl_list_project_runners"),
     Description("List runners available to a project, including instance and group runners. Read-only.")]
    public static async Task<string> ListProjectRunners(
        GitlabService svc,
        [Description("Project namespaced path. Falls back to Gitlab:DefaultProject.")] string? project = null,
        [Description("First page to read. Use next_page from a previous result to continue.")] int page = 1,
        CancellationToken cancellationToken = default)
    {
        EnsurePipelinesEnabled(svc);
        if (page < 1)
            throw new McpException("Page must be a positive number.");

        var projectId = await GetProjectId(svc, project, cancellationToken);
        var pageSize = Math.Clamp(svc.Options.DefaultPageSize, 1, 100);
        var runners = new List<Runner>();
        int? nextPage = page;
        for (var index = 0; index < Math.Max(1, svc.Options.MaxPages) && nextPage is int currentPage; index++)
        {
            using var response = await Send(svc, HttpMethod.Get,
                $"projects/{projectId}/runners?per_page={pageSize}&page={currentPage}", null, cancellationToken);
            var batch = await Read<Runner[]>(response, cancellationToken);
            runners.AddRange(batch);

            if (response.Headers.TryGetValues("X-Next-Page", out var values))
                nextPage = int.TryParse(values.FirstOrDefault(), out var parsed) && parsed > currentPage ? parsed : null;
            else
                nextPage = batch.Length == pageSize && currentPage < int.MaxValue ? currentPage + 1 : null;
        }

        return JsonSerializer.Serialize(new { Runners = runners, NextPage = nextPage }, RunnerJson);
    }

    [McpServerTool(Name = "gl_get_runner"),
     Description("Inspect a runner by ID, including its scope, protected-ref setting and any project assignments GitLab returns. Requires runner administration opt-in.")]
    public static async Task<string> GetRunner(
        GitlabService svc,
        [Description("GitLab runner ID.")] long runnerId,
        CancellationToken cancellationToken = default)
    {
        EnsureRunnerAdministration(svc, global: true);
        using var response = await Send(svc, HttpMethod.Get, RunnerRoute(runnerId), null, cancellationToken);
        return JsonSerializer.Serialize(await Read<Runner>(response, cancellationToken), RunnerJson);
    }

    [McpServerTool(Name = "gl_protect_runner"),
     Description("Restrict a runner to protected refs across its scope. Protect required release branches first. Requires write mode and runner administration opt-in.")]
    public static async Task<string> ProtectRunner(
        GitlabService svc,
        [Description("GitLab runner ID.")] long runnerId,
        CancellationToken cancellationToken = default)
    {
        svc.EnsureWriteAllowed("protect_runner");
        EnsureRunnerAdministration(svc, global: true);
        using var response = await Send(svc, HttpMethod.Put, RunnerRoute(runnerId),
            new { access_level = "ref_protected" }, cancellationToken);
        return JsonSerializer.Serialize(await Read<Runner>(response, cancellationToken), RunnerJson);
    }

    [McpServerTool(Name = "gl_unassign_project_runner"),
     Description("Remove a project runner assignment from a named project. GitLab keeps the runner registered with its owner project. Requires write mode and runner administration opt-in.")]
    public static async Task<string> UnassignProjectRunner(
        GitlabService svc,
        [Description("Project runner ID.")] long runnerId,
        [Description("Exact namespaced path of the project to detach.")] string project,
        CancellationToken cancellationToken = default)
    {
        svc.EnsureWriteAllowed("unassign_project_runner");
        EnsureRunnerAdministration(svc, global: false);
        var runnerRoute = RunnerRoute(runnerId);
        if (string.IsNullOrWhiteSpace(project))
            throw new McpException("Specify the project to detach.");

        var projectId = await GetProjectId(svc, project, cancellationToken);
        using var response = await Send(svc, HttpMethod.Delete,
            $"projects/{projectId}/{runnerRoute}", null, cancellationToken);
        return JsonSerializer.Serialize(new { Project = project, RunnerId = runnerId, Unassigned = true }, JsonOpts.Default);
    }

    [McpServerTool(Name = "gl_protect_branch"),
     Description("Create a GitLab branch protection rule with explicit push and merge access. Force pushes are disabled. Requires write mode.")]
    public static async Task<string> ProtectBranch(
        GitlabService svc,
        [Description("Exact existing branch name.")] string branch,
        [Description("Push access level: 0 (no one), 30 (Developer), or 40 (Maintainer).")] int pushAccessLevel,
        [Description("Merge access level: 0 (no one), 30 (Developer), or 40 (Maintainer).")] int mergeAccessLevel,
        [Description("Project namespaced path. Falls back to Gitlab:DefaultProject.")] string? project = null,
        CancellationToken cancellationToken = default)
    {
        svc.EnsureWriteAllowed("protect_branch");
        if (!svc.Options.EnableRepository)
            throw new McpException("Repository tools are disabled.");
        if (string.IsNullOrWhiteSpace(branch) || branch is "." or ".." ||
            branch.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '*' or '?' or '[' or '\\'))
            throw new McpException("Specify an exact branch name without wildcards.");
        if (pushAccessLevel is not (0 or 30 or 40) || mergeAccessLevel is not (0 or 30 or 40))
            throw new McpException("Push and merge access levels must be 0, 30, or 40.");

        var projectId = await GetProjectId(svc, project, cancellationToken);
        using (var branchResponse = await Send(svc, HttpMethod.Get,
            $"projects/{projectId}/repository/branches/{Uri.EscapeDataString(branch)}", null, cancellationToken))
        {
            var existing = await Read<RepositoryBranch>(branchResponse, cancellationToken);
            if (existing.Name != branch)
                throw new McpException("GitLab did not return the requested branch.");
            if (existing.Protected)
                throw new McpException("The branch is already protected. Existing protection rules were left in place.");
        }

        using var response = await Send(svc, HttpMethod.Post, $"projects/{projectId}/protected_branches", new
        {
            name = branch,
            push_access_level = pushAccessLevel,
            merge_access_level = mergeAccessLevel,
            allow_force_push = false,
        }, cancellationToken);
        return (await Read<JsonElement>(response, cancellationToken)).GetRawText();
    }

    private static void EnsurePipelinesEnabled(GitlabService svc)
    {
        if (!svc.Options.EnablePipelines)
            throw new McpException("Pipeline tools are disabled.");
    }

    private static void EnsureRunnerAdministration(GitlabService svc, bool global)
    {
        EnsurePipelinesEnabled(svc);
        if (!svc.Options.EnableRunnerAdministration)
            throw new McpException("Set Gitlab:EnableRunnerAdministration=true to use runner administration tools.");
        if (global && (svc.Options.AllowedProjects.Count != 0 || svc.Options.BlockedProjects.Count != 0 ||
            svc.Options.AllowedGroups.Count != 0))
            throw new McpException("Runner-ID tools can span multiple projects and are disabled when project or group restrictions are configured.");
    }

    private static string RunnerRoute(long runnerId)
    {
        if (runnerId <= 0)
            throw new McpException("Runner ID must be a positive number.");
        return $"runners/{runnerId}";
    }

    private static async Task<long> GetProjectId(GitlabService svc, string? project, CancellationToken cancellationToken)
    {
        var path = svc.ResolveProject(project);
        var segments = path.Split('/');
        if (segments.Length < 2 || segments.Any(segment => segment is "" or "." or ".." ||
            segment.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))))
            throw new McpException("Use the project's current namespaced path, such as group/project.");
        using var response = await Send(svc, HttpMethod.Get, $"projects/{Uri.EscapeDataString(path)}", null, cancellationToken);
        var target = await Read<ProjectReference>(response, cancellationToken);
        if (target.Id <= 0 || !string.Equals(path, target.PathWithNamespace, StringComparison.OrdinalIgnoreCase))
            throw new McpException("Use the project's current namespaced path. Numeric IDs and redirects are not accepted.");
        return target.Id;
    }

    private static async Task<HttpResponseMessage> Send(
        GitlabService svc, HttpMethod method, string route, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, route);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        var response = await svc.Http.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
            return response;

        using (response)
            throw new McpException($"GitLab {method} {route} failed with HTTP {(int)response.StatusCode} ({response.StatusCode}).");
    }

    private static async Task<T> Read<T>(HttpResponseMessage response, CancellationToken cancellationToken)
        => await response.Content.ReadFromJsonAsync<T>(RunnerJson, cancellationToken)
            ?? throw new McpException("GitLab returned an empty response.");

    private sealed record ProjectReference(long Id, string? PathWithNamespace);
    private sealed record RepositoryBranch(string? Name, bool Protected);

    private sealed record Runner(
        long Id,
        string? Description,
        string? RunnerType,
        string? Status,
        bool? Online,
        bool? Paused,
        bool? Locked,
        bool? RunUntagged,
        string? AccessLevel,
        string[]? TagList,
        ProjectReference[]? Projects);
}
