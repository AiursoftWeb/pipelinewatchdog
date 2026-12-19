using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.PipelineWatchDog.Tests;

[TestClass]
public sealed class GitLabAndTokenTests
{
    private TestEnvironment environment = null!;

    [TestInitialize]
    public void Initialize()
    {
        environment = new TestEnvironment();
    }

    [TestCleanup]
    public void Cleanup()
    {
        environment.Dispose();
    }

    private Settings CreateSettings(string baseUrl, params string[] groups) => new(
        baseUrl,
        "initial-token",
        baseUrl,
        "alert-key",
        groups.Length > 0 ? groups : ["aiursoft"],
        environment.DirectoryPath);

    private async Task<GitLabToken> CreateReadyTokenAsync(Settings settings, string tokenValue = "ready-token")
    {
        await File.WriteAllTextAsync(
            Path.Combine(settings.TokenDirectory, "gitlab-token.json"),
            JsonSerializer.Serialize(new
            {
                Endpoint = settings.GitLabUrl,
                Token = tokenValue,
                RotatedAt = DateTimeOffset.UtcNow,
                RotationPending = false
            }));
        var token = new GitLabToken(settings, NullLogger<GitLabToken>.Instance);
        await token.Refresh(CancellationToken.None);
        return token;
    }

    [TestMethod]
    public void TokenCurrentThrowsBeforeRefresh()
    {
        var settings = CreateSettings("http://127.0.0.1:1");
        Assert.ThrowsExactly<InvalidOperationException>(() =>
        {
            using var token = new GitLabToken(settings, NullLogger<GitLabToken>.Instance);
            _ = token.Current;
        });
    }

    [TestMethod]
    public async Task TokenRotatesOnInitialRunAndSkipsWithin24Hours()
    {
        var rotateCalls = 0;
        string? seenHeader = null;
        await using var server = new FakeHttpServer((req, _) =>
        {
            if (req.HttpMethod == "POST" && req.RawUrl == "/api/v4/personal_access_tokens/self/rotate")
            {
                rotateCalls++;
                seenHeader = req.Headers["PRIVATE-TOKEN"];
                return FakeResponse.Json("""{"token":"rotated-token-123"}""");
            }

            return new FakeResponse(HttpStatusCode.NotFound, "{}");
        });

        var settings = CreateSettings(server.BaseUrl);
        using (var token = new GitLabToken(settings, NullLogger<GitLabToken>.Instance))
        {
            await token.Refresh(CancellationToken.None);
            Assert.AreEqual("initial-token", seenHeader);
            Assert.AreEqual("rotated-token-123", token.Current);
            Assert.AreEqual(1, rotateCalls);

            // Second refresh within 24h must be a no-op.
            await token.Refresh(CancellationToken.None);
            Assert.AreEqual(1, rotateCalls);
        }

        // Persisted file should reload cleanly in a fresh instance after releasing lock.
        using var reloaded = new GitLabToken(settings, NullLogger<GitLabToken>.Instance);
        await reloaded.Refresh(CancellationToken.None);
        Assert.AreEqual("rotated-token-123", reloaded.Current);
        Assert.AreEqual(1, rotateCalls);
    }

    [TestMethod]
    public async Task TokenRotationHttpFailureMarksPendingAndThrows()
    {
        await using var server = new FakeHttpServer((_, _) =>
            new FakeResponse(HttpStatusCode.Forbidden, """{"message":"forbidden"}"""));

        var settings = CreateSettings(server.BaseUrl);
        using var token = new GitLabToken(settings, NullLogger<GitLabToken>.Instance);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => token.Refresh(CancellationToken.None));

        var saved = await File.ReadAllTextAsync(Path.Combine(settings.TokenDirectory, "gitlab-token.json"));
        StringAssert.Contains(saved, "\"RotationPending\":true");
    }

    [TestMethod]
    public async Task TokenRotationEmptyTokenThrows()
    {
        await using var server = new FakeHttpServer((_, _) => FakeResponse.Json("""{"token":""}"""));
        var settings = CreateSettings(server.BaseUrl);
        using var token = new GitLabToken(settings, NullLogger<GitLabToken>.Instance);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => token.Refresh(CancellationToken.None));
    }

    [TestMethod]
    public async Task ProjectsFiltersNonMatchingAndHandlesPagination()
    {
        await using var server = new FakeHttpServer((req, _) =>
        {
            var url = req.RawUrl ?? string.Empty;
            if (url == "/api/v4/groups/aiursoft")
            {
                return FakeResponse.Json("""{"id":10,"full_path":"aiursoft"}""");
            }

            if (url.Contains("/groups/10/projects") && url.Contains("&page=1"))
            {
                return FakeResponse.Json("""
                [
                  {"id":2,"name":"good-sub","default_branch":"master","namespace":{"kind":"group","full_path":"aiursoft/sub"},"archived":false,"forked_from_project":null},
                  {"id":3,"name":"archived","default_branch":"master","namespace":{"kind":"group","full_path":"aiursoft"},"archived":true,"forked_from_project":null},
                  {"id":4,"name":"forked","default_branch":"master","namespace":{"kind":"group","full_path":"aiursoft"},"archived":false,"forked_from_project":{"id":99}},
                  {"id":5,"name":"no-branch","default_branch":null,"namespace":{"kind":"group","full_path":"aiursoft"},"archived":false,"forked_from_project":null},
                  {"id":6,"name":"user-ns","default_branch":"master","namespace":{"kind":"user","full_path":"aiursoft"},"archived":false,"forked_from_project":null},
                  {"id":7,"name":"other-ns","default_branch":"master","namespace":{"kind":"group","full_path":"other"},"archived":false,"forked_from_project":null}
                ]
                """, new Dictionary<string, string> { ["X-Next-Page"] = "2" });
            }

            if (url.Contains("/groups/10/projects") && url.Contains("&page=2"))
            {
                return FakeResponse.Json("""
                [
                  {"id":1,"name":"good-root","default_branch":"main","namespace":{"kind":"group","full_path":"aiursoft"},"archived":false,"forked_from_project":null}
                ]
                """);
            }

            if (url.Contains("/groups/10/projects") && url.Contains("&page=3"))
            {
                return FakeResponse.Json("[]");
            }

            return new FakeResponse(HttpStatusCode.NotFound, "{}");
        });

        var settings = CreateSettings(server.BaseUrl);
        using var token = await CreateReadyTokenAsync(settings);
        using var gitlab = new GitLab(settings, token);

        var projects = await gitlab.Projects(CancellationToken.None);
        Assert.HasCount(2, projects);
        Assert.AreEqual(1L, projects[0].Id);
        Assert.AreEqual(2L, projects[1].Id);
    }

    [TestMethod]
    public async Task ProjectsThrowsOnGroupPathMismatchAndInvalidPagination()
    {
        await using var mismatchServer = new FakeHttpServer((_, _) =>
            FakeResponse.Json("""{"id":10,"full_path":"wrong-group"}"""));
        var s1 = CreateSettings(mismatchServer.BaseUrl);
        using (var t1 = await CreateReadyTokenAsync(s1))
        using (var g1 = new GitLab(s1, t1))
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => g1.Projects(CancellationToken.None));
        }

        await using var badPageServer = new FakeHttpServer((req, _) =>
        {
            if (req.RawUrl == "/api/v4/groups/aiursoft")
            {
                return FakeResponse.Json("""{"id":10,"full_path":"aiursoft"}""");
            }

            return FakeResponse.Json("[]", new Dictionary<string, string> { ["X-Next-Page"] = "1" });
        });
        var s2 = CreateSettings(badPageServer.BaseUrl);
        using var t2 = await CreateReadyTokenAsync(s2);
        using var g2 = new GitLab(s2, t2);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => g2.Projects(CancellationToken.None));
    }

    [TestMethod]
    public async Task RateLimit429RetriesAndRecoversAndNonSuccessThrows()
    {
        var calls = 0;
        await using var server = new FakeHttpServer((req, _) =>
        {
            var url = req.RawUrl ?? string.Empty;
            if (url.Contains("/groups/10/projects"))
            {
                return FakeResponse.Json("[]");
            }

            if (url == "/api/v4/groups/aiursoft")
            {
                calls++;
                if (calls == 1)
                {
                    return new FakeResponse(
                        HttpStatusCode.TooManyRequests,
                        "{}",
                        new Dictionary<string, string> { ["Retry-After"] = "0" });
                }

                return FakeResponse.Json("""{"id":10,"full_path":"aiursoft"}""");
            }

            return new FakeResponse(HttpStatusCode.InternalServerError, "{}");
        });

        var settings = CreateSettings(server.BaseUrl);
        using var token = await CreateReadyTokenAsync(settings);
        using var gitlab = new GitLab(settings, token);

        var list = await gitlab.Projects(CancellationToken.None);
        Assert.AreEqual(2, calls);
        Assert.HasCount(0, list);

        var project = new Project(99, "p", "master", new Namespace("group", "aiursoft"), false, null);
        await Assert.ThrowsExactlyAsync<HttpRequestException>(() => gitlab.ReadMergeRequest(project, 1, CancellationToken.None));
    }

    [TestMethod]
    public async Task NinjaEndpointsAndValidationWorkCorrectly()
    {
        var now = DateTimeOffset.UtcNow;
        var created = now.AddHours(-5).ToString("O");
        var merged = now.AddHours(-1).ToString("O");

        await using var server = new FakeHttpServer((req, _) =>
        {
            var url = req.RawUrl ?? string.Empty;
            if (url.Contains("state=opened") && url.Contains("&page=1"))
            {
                return FakeResponse.Json($$"""
                [
                  {"iid":11,"title":"Update","description":"d","state":"opened","sha":"abc","author":{"username":"nuget-ninja"},"target_project_id":5,"created_at":"{{created}}","merged_at":null,"web_url":"http://x/11","detailed_merge_status":"mergeable","has_conflicts":false,"draft":false,"head_pipeline":null},
                  {"iid":12,"title":"OtherAuthor","description":"d","state":"opened","sha":"def","author":{"username":"someone"},"target_project_id":5,"created_at":"{{created}}","merged_at":null,"web_url":"http://x/12","detailed_merge_status":"mergeable","has_conflicts":false,"draft":false,"head_pipeline":null}
                ]
                """);
            }

            if (url.Contains("state=opened") && url.Contains("&page=2"))
            {
                return FakeResponse.Json("[]");
            }

            if (url.Contains("state=merged"))
            {
                return FakeResponse.Json($$"""
                [
                  {"iid":9,"title":"Merged","description":null,"state":"merged","sha":"aaa","author":{"username":"nuget-ninja"},"target_project_id":5,"created_at":"{{created}}","merged_at":"{{merged}}","web_url":"http://x/9","detailed_merge_status":"mergeable","has_conflicts":false,"draft":false,"head_pipeline":null}
                ]
                """);
            }

            if (url.Contains("/merge_requests/11/diffs"))
            {
                if (!url.Contains("page=1")) return FakeResponse.Json("[]");
                var files = Enumerable.Range(1, 15).Select(i => new { new_path = $"file{i}.cs" });
                return FakeResponse.Json(JsonSerializer.Serialize(files));
            }

            if (url.Contains("/pipelines/77/jobs"))
            {
                if (!url.Contains("&page=1")) return FakeResponse.Json("[]");
                return FakeResponse.Json("""
                [
                  {"id":1,"name":"test","status":"failed","allow_failure":false,"failure_reason":"script_failure","web_url":"http://x/j1"},
                  {"id":2,"name":"opt","status":"failed","allow_failure":true,"failure_reason":"script_failure","web_url":"http://x/j2"}
                ]
                """);
            }

            return new FakeResponse(HttpStatusCode.NotFound, "{}");
        });

        var settings = CreateSettings(server.BaseUrl);
        using var token = await CreateReadyTokenAsync(settings);
        using var gitlab = new GitLab(settings, token);
        var project = new Project(5, "demo", "master", new Namespace("group", "aiursoft"), false, null);

        var open = await gitlab.NinjaMergeRequests(project, CancellationToken.None);
        Assert.HasCount(1, open);
        Assert.AreEqual(11L, open[0].Iid);

        var latest = await gitlab.LatestNinjaMerge(project, CancellationToken.None);
        Assert.IsNotNull(latest);
        Assert.AreEqual(9L, latest.Iid);

        var files = await gitlab.ChangedFiles(project, 11, CancellationToken.None);
        Assert.HasCount(10, files);

        var jobs = await gitlab.FailedJobs(project, 77, CancellationToken.None);
        Assert.HasCount(1, jobs);
        Assert.AreEqual("test", jobs[0].Name);
    }

    [TestMethod]
    public async Task LatestNinjaMergeRejectsInvalidHistory()
    {
        var future = DateTimeOffset.UtcNow.AddHours(2).ToString("O");
        await using var server = new FakeHttpServer((_, _) => FakeResponse.Json($$"""
        [
          {"iid":9,"title":"Bad","description":null,"state":"merged","sha":"aaa","author":{"username":"nuget-ninja"},"target_project_id":5,"created_at":"{{future}}","merged_at":"{{future}}","web_url":"http://x/9","detailed_merge_status":null,"has_conflicts":false,"draft":false,"head_pipeline":null}
        ]
        """));

        var settings = CreateSettings(server.BaseUrl);
        using var token = await CreateReadyTokenAsync(settings);
        using var gitlab = new GitLab(settings, token);
        var project = new Project(5, "demo", "master", new Namespace("group", "aiursoft"), false, null);

        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => gitlab.LatestNinjaMerge(project, CancellationToken.None));
    }

    [TestMethod]
    public async Task ReadHandlesCiConfigurationModesAndFailureWindow()
    {
        var t1 = DateTimeOffset.UtcNow.AddHours(-5);
        var t2 = DateTimeOffset.UtcNow.AddHours(-2);

        await using var server = new FakeHttpServer((req, _) =>
        {
            var url = req.RawUrl ?? string.Empty;
            // Project 1: builds disabled -> null
            if (url == "/api/v4/projects/1")
            {
                return FakeResponse.Json("""{"builds_access_level":"disabled","ci_config_path":null,"auto_devops_enabled":false,"path_with_namespace":"aiursoft/p1"}""");
            }

            // Project 2: local .gitlab-ci.yml exists, 2 failed pipelines after a success
            if (url == "/api/v4/projects/2")
            {
                return FakeResponse.Json("""{"builds_access_level":"enabled","ci_config_path":null,"auto_devops_enabled":false,"path_with_namespace":"aiursoft/p2"}""");
            }

            if (url == "/api/v4/projects/2/repository/branches/master")
            {
                return FakeResponse.Json("""{"commit":{"id":"sha123"}}""");
            }

            if (url.StartsWith("/api/v4/projects/2/repository/files/.gitlab-ci.yml", StringComparison.Ordinal))
            {
                return FakeResponse.Json("""{"file_name":".gitlab-ci.yml"}""");
            }

            if (url.Contains("/projects/2/pipelines?"))
            {
                if (!url.Contains("&page=1")) return FakeResponse.Json("[]");
                return FakeResponse.Json($$"""
                [
                  {"id":104,"status":"running","ref":"master","source":"push","web_url":"http://x/104","finished_at":null,"tag":false},
                  {"id":103,"status":"failed","ref":"master","source":"merge_request_event","web_url":"http://x/103","finished_at":"{{t2:O}}","tag":false},
                  {"id":102,"status":"failed","ref":"master","source":"push","web_url":"http://x/102","finished_at":"{{t2:O}}","tag":false},
                  {"id":101,"status":"failed","ref":"master","source":"push","web_url":"http://x/101","finished_at":"{{t1:O}}","tag":false},
                  {"id":100,"status":"success","ref":"master","source":"push","web_url":"http://x/100","finished_at":"{{t1.AddHours(-1):O}}","tag":false}
                ]
                """);
            }

            if (url == "/api/v4/projects/2/pipelines/102")
            {
                return FakeResponse.Json($$"""{"id":102,"status":"failed","ref":"master","source":"push","web_url":"http://x/102","finished_at":"{{t2:O}}","tag":false}""");
            }

            if (url == "/api/v4/projects/2/pipelines/101")
            {
                return FakeResponse.Json($$"""{"id":101,"status":"failed","ref":"master","source":"push","web_url":"http://x/101","finished_at":"{{t1:O}}","tag":false}""");
            }

            if (url == "/api/v4/projects/2/pipelines/100")
            {
                return FakeResponse.Json($$"""{"id":100,"status":"success","ref":"master","source":"push","web_url":"http://x/100","finished_at":"{{t1.AddHours(-1):O}}","tag":false}""");
            }

            // Project 3: missing .gitlab-ci.yml -> graphql says REPOSITORY_SOURCE -> retired (null)
            if (url == "/api/v4/projects/3")
            {
                return FakeResponse.Json("""{"builds_access_level":"enabled","ci_config_path":null,"auto_devops_enabled":null,"path_with_namespace":"aiursoft/p3"}""");
            }

            if (url == "/api/v4/projects/3/repository/branches/master")
            {
                return FakeResponse.Json("""{"commit":{"id":"sha3"}}""");
            }

            if (url.StartsWith("/api/v4/projects/3/repository/files/.gitlab-ci.yml", StringComparison.Ordinal))
            {
                return new FakeResponse(HttpStatusCode.NotFound, "{}");
            }

            if (url.Contains("/projects/3/pipelines?"))
            {
                if (!url.Contains("&page=1")) return FakeResponse.Json("[]");
                return FakeResponse.Json($$"""[{"id":301,"status":"success","ref":"master","source":"push","web_url":"http://x/301","finished_at":"{{t2:O}}","tag":false}]""");
            }

            if (url.StartsWith("/api/graphql", StringComparison.Ordinal))
            {
                return FakeResponse.Json("""{"data":{"project":{"pipeline":{"configSource":"REPOSITORY_SOURCE"}}}}""");
            }

            // Project 4: explicit ci_config_path -> status flip throws
            if (url == "/api/v4/projects/4")
            {
                return FakeResponse.Json("""{"builds_access_level":"enabled","ci_config_path":"ci/custom.yml","auto_devops_enabled":false,"path_with_namespace":"aiursoft/p4"}""");
            }

            if (url.Contains("/projects/4/pipelines?"))
            {
                if (!url.Contains("&page=1")) return FakeResponse.Json("[]");
                return FakeResponse.Json($$"""[{"id":401,"status":"failed","ref":"master","source":"push","web_url":"http://x/401","finished_at":"{{t2:O}}","tag":false}]""");
            }

            if (url == "/api/v4/projects/4/pipelines/401")
            {
                return FakeResponse.Json($$"""{"id":401,"status":"success","ref":"master","source":"push","web_url":"http://x/401","finished_at":"{{t2:O}}","tag":false}""");
            }

            return new FakeResponse(HttpStatusCode.NotFound, "{}");
        });

        var settings = CreateSettings(server.BaseUrl);
        using var token = await CreateReadyTokenAsync(settings);
        using var gitlab = new GitLab(settings, token);

        var p1 = new Project(1, "p1", "master", new Namespace("group", "aiursoft"), false, null);
        Assert.IsNull(await gitlab.Read(p1, CancellationToken.None));

        var p2 = new Project(2, "p2", "master", new Namespace("group", "aiursoft"), false, null);
        var state = await gitlab.Read(p2, CancellationToken.None);
        Assert.IsNotNull(state);
        Assert.AreEqual(102L, state.Latest.Id);
        Assert.AreEqual(100L, state.SuccessBoundary);
        Assert.AreEqual(101L, state.FirstFailureId);
        Assert.IsNotNull(state.FailedSince);
        StringAssert.Contains(state.Fingerprint, "102:failed:100:");

        var p3 = new Project(3, "p3", "master", new Namespace("group", "aiursoft"), false, null);
        Assert.IsNull(await gitlab.Read(p3, CancellationToken.None));

        var p4 = new Project(4, "p4", "master", new Namespace("group", "aiursoft"), false, null);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => gitlab.Read(p4, CancellationToken.None));
    }
}
