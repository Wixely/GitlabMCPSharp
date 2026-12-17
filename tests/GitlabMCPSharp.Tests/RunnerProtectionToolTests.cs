using System.Net;
using System.Text.Json;
using GitlabMCPSharp.Tools;
using ModelContextProtocol;

namespace GitlabMCPSharp.Tests;

public sealed class RunnerProtectionToolTests
{
    [Fact]
    public async Task ProjectRunnerListResolvesProjectAndReturnsContinuationInReadOnlyMode()
    {
        using var handler = new FakeGitlabHandler(request => request.Uri.Query switch
        {
            "" => Project(),
            "?per_page=1&page=2" => RunnerPage(),
            _ => throw new InvalidOperationException("Unexpected request."),
        });
        var service = FakeGitlabHandler.CreateService(handler, options =>
        {
            options.ReadOnly = true;
            options.DefaultPageSize = 1;
            options.MaxPages = 1;
            options.AllowedProjects.Add("group/project");
        });

        using var json = JsonDocument.Parse(await RunnerProtectionTools.ListProjectRunners(service, page: 2));

        Assert.Equal(3, json.RootElement.GetProperty("next_page").GetInt32());
        var runner = Assert.Single(json.RootElement.GetProperty("runners").EnumerateArray());
        Assert.Equal(42, runner.GetProperty("id").GetInt64());
        Assert.False(runner.TryGetProperty("token", out _));
        Assert.Collection(handler.Requests,
            request => Assert.Equal("/api/v4/projects/group%2Fproject", request.Uri.AbsolutePath),
            request => Assert.Equal("/api/v4/projects/8/runners", request.Uri.AbsolutePath));
    }

    [Fact]
    public async Task ProjectRunnerListRejectsMovedProjectBeforeReadingRunners()
    {
        using var handler = new FakeGitlabHandler(_ => Reply("""{"id":8,"path_with_namespace":"group/restricted"}"""));
        var service = FakeGitlabHandler.CreateService(handler, options => options.AllowedProjects.Add("group/project"));

        await Assert.ThrowsAsync<McpException>(() => RunnerProtectionTools.ListProjectRunners(service));

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task RunnerProtectionPutsOnlyProtectedAccessLevel()
    {
        using var handler = new FakeGitlabHandler(_ => Reply("""
            {"id":42,"access_level":"ref_protected","projects":[{"id":8,"path_with_namespace":"group/project","token":"ignored"}]}
            """));
        var service = FakeGitlabHandler.CreateService(handler, options => options.EnableRunnerAdministration = true);

        using var json = JsonDocument.Parse(await RunnerProtectionTools.ProtectRunner(service, 42));

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Put, request.Method);
        Assert.Equal("/api/v4/runners/42", request.Uri.AbsolutePath);
        Assert.Equal("""{"access_level":"ref_protected"}""", request.BodyText);
        Assert.Equal("ref_protected", json.RootElement.GetProperty("access_level").GetString());
        var project = Assert.Single(json.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal("group/project", project.GetProperty("path_with_namespace").GetString());
        Assert.False(project.TryGetProperty("token", out _));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task RunnerProtectionRequiresOptInWriteModeAndUnrestrictedScope(
        bool enabled, bool readOnly, bool restricted)
    {
        using var handler = new FakeGitlabHandler(_ => throw new InvalidOperationException("Unexpected request."));
        var service = FakeGitlabHandler.CreateService(handler, options =>
        {
            options.EnableRunnerAdministration = enabled;
            options.ReadOnly = readOnly;
            if (restricted)
                options.BlockedProjects.Add("group/other");
        });

        await Assert.ThrowsAsync<McpException>(() => RunnerProtectionTools.ProtectRunner(service, 42));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task RunnerIdLookupHonoursGroupRestriction()
    {
        using var handler = new FakeGitlabHandler(_ => throw new InvalidOperationException("Unexpected request."));
        var service = FakeGitlabHandler.CreateService(handler, options =>
        {
            options.EnableRunnerAdministration = true;
            options.AllowedGroups.Add("group");
        });

        await Assert.ThrowsAsync<McpException>(() => RunnerProtectionTools.GetRunner(service, 42));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task UnassignmentDeletesOnlyTheProjectAssociation()
    {
        using var handler = new FakeGitlabHandler(request => request.Method == HttpMethod.Get
            ? Project()
            : new HttpResponseMessage(HttpStatusCode.NoContent));
        var service = FakeGitlabHandler.CreateService(handler, options =>
        {
            options.EnableRunnerAdministration = true;
            options.AllowedProjects.Add("group/project");
        });

        await RunnerProtectionTools.UnassignProjectRunner(service, 42, "group/project");

        Assert.Collection(handler.Requests,
            request => Assert.Equal(HttpMethod.Get, request.Method),
            request =>
            {
                Assert.Equal(HttpMethod.Delete, request.Method);
                Assert.Equal("/api/v4/projects/8/runners/42", request.Uri.AbsolutePath);
            });
    }

    [Fact]
    public async Task BranchProtectionUsesExactBranchAndExplicitAccessLevels()
    {
        using var handler = new FakeGitlabHandler(request => request.Uri.AbsolutePath switch
        {
            "/api/v4/projects/group%2Fproject" => Project(),
            "/api/v4/projects/8/repository/branches/release%2Fstable" => Reply("""{"name":"release/stable","protected":false}"""),
            "/api/v4/projects/8/protected_branches" => Reply("""{"name":"release/stable","allow_force_push":false}"""),
            _ => throw new InvalidOperationException("Unexpected request."),
        });
        var service = FakeGitlabHandler.CreateService(handler);

        await RunnerProtectionTools.ProtectBranch(service, "release/stable", 0, 40);

        Assert.Equal(3, handler.Requests.Count);
        var request = handler.Requests[2];
        Assert.Equal(HttpMethod.Post, request.Method);
        using var body = JsonDocument.Parse(request.Body);
        Assert.Equal("release/stable", body.RootElement.GetProperty("name").GetString());
        Assert.Equal(0, body.RootElement.GetProperty("push_access_level").GetInt32());
        Assert.Equal(40, body.RootElement.GetProperty("merge_access_level").GetInt32());
        Assert.False(body.RootElement.GetProperty("allow_force_push").GetBoolean());
    }

    [Fact]
    public async Task BranchProtectionDoesNotPostOverAnExistingRule()
    {
        using var handler = new FakeGitlabHandler(request => request.Uri.AbsolutePath.EndsWith("/release", StringComparison.Ordinal)
            ? Reply("""{"name":"release","protected":true}""")
            : Project());
        var service = FakeGitlabHandler.CreateService(handler);

        await Assert.ThrowsAsync<McpException>(() => RunnerProtectionTools.ProtectBranch(service, "release", 0, 40));
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request => Assert.Equal(HttpMethod.Get, request.Method));
    }

    [Fact]
    public async Task ProjectWritesRejectBlockedProjectsAndWildcardBranchesBeforeHttp()
    {
        using var handler = new FakeGitlabHandler(_ => throw new InvalidOperationException("Unexpected request."));
        var service = FakeGitlabHandler.CreateService(handler, options =>
        {
            options.EnableRunnerAdministration = true;
            options.BlockedProjects.Add("group/other");
        });

        await Assert.ThrowsAsync<McpException>(() => RunnerProtectionTools.UnassignProjectRunner(service, 42, "group/other"));
        await Assert.ThrowsAsync<McpException>(() => RunnerProtectionTools.ProtectBranch(service, "release*", 0, 40));
        Assert.Empty(handler.Requests);
    }

    private static HttpResponseMessage Project() => Reply("""{"id":8,"path_with_namespace":"group/project"}""");

    private static HttpResponseMessage RunnerPage()
    {
        var response = Reply("""[{"id":42,"runner_type":"project_type","token":"ignored"}]""");
        response.Headers.Add("X-Next-Page", "3");
        return response;
    }

    private static HttpResponseMessage Reply(string json) => FakeGitlabHandler.Json(HttpStatusCode.OK, json);
}
