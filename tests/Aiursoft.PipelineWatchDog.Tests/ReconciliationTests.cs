using System.Net;
using System.Text.Json;
using Aiursoft.AlertCenter.SDK;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.PipelineWatchDog.Tests;

[TestClass]
public sealed class ReconciliationTests
{
    private TestEnvironment environment = null!;

    [TestInitialize]
    public void Initialize()
    {
        environment = new TestEnvironment();
        File.Delete(Program.HealthFile);
    }

    [TestCleanup]
    public void Cleanup()
    {
        File.Delete(Program.HealthFile);
        environment.Dispose();
    }

    private async Task<(Settings Settings, GitLabToken Token, GitLab GitLab, AlertCenterApiClient Api, ServiceProvider Provider)> BuildServicesAsync(string baseUrl)
    {
        var settings = new Settings(
            baseUrl,
            "initial-token",
            baseUrl,
            "alert-key",
            ["aiursoft"],
            environment.DirectoryPath,
            "https://docs.example/pipeline",
            "https://docs.example/ninja");

        await File.WriteAllTextAsync(
            Path.Combine(settings.TokenDirectory, "gitlab-token.json"),
            JsonSerializer.Serialize(new
            {
                Endpoint = settings.GitLabUrl,
                Token = "ready-token",
                RotatedAt = DateTimeOffset.UtcNow,
                RotationPending = false
            }));

        var services = new ServiceCollection();
        services.AddAlertCenterSdk(settings.AlertCenterUrl, settings.AlertCenterKey);
        var provider = services.BuildServiceProvider();
        var api = provider.GetRequiredService<AlertCenterApiClient>();
        var token = new GitLabToken(settings, NullLogger<GitLabToken>.Instance);
        await token.Refresh(CancellationToken.None);
        var gitlab = new GitLab(settings, token);
        return (settings, token, gitlab, api, provider);
    }

    private sealed class ReporterMockState
    {
        public string PipelineStatus { get; set; } = "failed";
        public long LatestPipelineId { get; set; } = 200L;
        public int CreatedCount { get; set; }
        public int MitigatedCount { get; set; }
        public int EscalatedCount { get; set; }
        public int PatchedCount { get; set; }
        public string ActiveIncidentsJson { get; set; } = "[]";
        public Guid IncidentId { get; } = Guid.NewGuid();
        public string CurrentLevel { get; set; } = "sev4";
        public Guid CurrentVersion { get; set; } = Guid.NewGuid();
        public JObject CurrentMetadata { get; set; } = new();
    }

    private sealed class NinjaMockState
    {
        public bool HasOpenMr { get; set; } = true;
        public DateTimeOffset? LatestMergedAt { get; set; }
        public Guid IncidentId { get; } = Guid.NewGuid();
        public int CreatedCount { get; set; }
        public int EscalatedCount { get; set; }
        public int PatchedCount { get; set; }
        public int MitigatedCount { get; set; }
        public JArray ActiveIncidents { get; set; } = [];
        public string CurrentLevel { get; set; } = "sev3";
        public Guid CurrentVersion { get; set; } = Guid.NewGuid();
        public JObject CurrentMetadata { get; set; } = new();
    }

    [TestMethod]
    public async Task ReporterCreatesEscalatesPatchesAndMitigatesPipelineIncidents()
    {
        var failedSince = DateTimeOffset.UtcNow.AddHours(-9);
        var state = new ReporterMockState();

        await using var server = new FakeHttpServer((req, body) =>
        {
            var url = req.RawUrl ?? string.Empty;
            if (url == "/api/v4/projects/10")
            {
                return FakeResponse.Json("""{"builds_access_level":"enabled","ci_config_path":"ci.yml","auto_devops_enabled":false,"path_with_namespace":"aiursoft/app"}""");
            }

            if (url.Contains("/api/v4/projects/10/pipelines?"))
            {
                if (!url.Contains("&page=1")) return FakeResponse.Json("[]");
                return FakeResponse.Json($$"""
                [
                  {"id":{{state.LatestPipelineId}},"status":"{{state.PipelineStatus}}","ref":"master","source":"push","web_url":"http://gl/p/{{state.LatestPipelineId}}","finished_at":"{{failedSince:O}}","tag":false},
                  {"id":190,"status":"success","ref":"master","source":"push","web_url":"http://gl/p/190","finished_at":"{{failedSince.AddHours(-1):O}}","tag":false}
                ]
                """);
            }

            if (url == $"/api/v4/projects/10/pipelines/{state.LatestPipelineId}")
            {
                return FakeResponse.Json($$"""{"id":{{state.LatestPipelineId}},"status":"{{state.PipelineStatus}}","ref":"master","source":"push","web_url":"http://gl/p/{{state.LatestPipelineId}}","finished_at":"{{failedSince:O}}","tag":false}""");
            }

            if (url == "/api/v4/projects/10/pipelines/190")
            {
                return FakeResponse.Json($$"""{"id":190,"status":"success","ref":"master","source":"push","web_url":"http://gl/p/190","finished_at":"{{failedSince.AddHours(-1):O}}","tag":false}""");
            }

            if (req.HttpMethod == "GET" && url.StartsWith("/api/v1/incidents?", StringComparison.Ordinal))
            {
                var items = JArray.Parse(state.ActiveIncidentsJson);
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 0,
                    ["message"] = "ok",
                    ["totalCount"] = items.Count,
                    ["items"] = items
                }.ToString());
            }

            if (req.HttpMethod == "POST" && url == "/api/v1/incidents")
            {
                state.CreatedCount++;
                var reqJson = JObject.Parse(body);
                state.CurrentLevel = "sev4";
                state.CurrentVersion = Guid.NewGuid();
                state.CurrentMetadata = (JObject)reqJson["metadata"]!.DeepClone();
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "created",
                    ["incident"] = BuildIncident(state.IncidentId, reqJson["reportId"]!.Value<string>()!, "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "POST" && url == $"/api/v1/incidents/{state.IncidentId}/severity")
            {
                state.EscalatedCount++;
                state.CurrentLevel = JObject.Parse(body)["level"]!.Value<string>()!;
                state.CurrentVersion = Guid.NewGuid();
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "escalated",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "GET" && url == $"/api/v1/incidents/{state.IncidentId}")
            {
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 0,
                    ["message"] = "ok",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "PATCH" && url == $"/api/v1/incidents/{state.IncidentId}/metadata")
            {
                state.PatchedCount++;
                var reqJson = JObject.Parse(body);
                state.CurrentMetadata[reqJson["property"]!.Value<string>()!] = reqJson["value"]!;
                state.CurrentVersion = Guid.NewGuid();
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "patched",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "POST" && url == $"/api/v1/incidents/{state.IncidentId}/mitigate")
            {
                state.MitigatedCount++;
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "mitigated",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "mitigated", state.CurrentLevel, Guid.NewGuid(), state.CurrentMetadata)
                }.ToString());
            }

            return new FakeResponse(HttpStatusCode.NotFound, "{}");
        });

        var (settings, token, gitlab, api, provider) = await BuildServicesAsync(server.BaseUrl);
        using var _1 = token;
        using var _2 = gitlab;
        await using var _3 = provider;

        var reporter = new Reporter(api, gitlab, settings, NullLogger<Reporter>.Instance);
        var project = new Project(10, "app", "master", new Namespace("group", "aiursoft"), false, null);

        // 1. Create incident on failing pipeline
        var state1 = await gitlab.Read(project, CancellationToken.None);
        Assert.IsNotNull(state1);
        await reporter.Reconcile(project, state1, CancellationToken.None);
        Assert.AreEqual(1, state.CreatedCount);

        // 2. Existing sev4 incident with older pipelineId -> escalates to sev2 & patches metadata
        state.LatestPipelineId = 205;
        var state2 = await gitlab.Read(project, CancellationToken.None);
        Assert.IsNotNull(state2);
        state.ActiveIncidentsJson = new JArray(
            BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", "sev4", state.CurrentVersion, state.CurrentMetadata)).ToString();
        await reporter.Reconcile(project, state2, CancellationToken.None);
        Assert.AreEqual(1, state.EscalatedCount);
        Assert.AreEqual(1, state.PatchedCount);

        // 3. Recovery on newer green pipeline -> mitigates incident
        state.PipelineStatus = "success";
        state.LatestPipelineId = 210;
        var state3 = await gitlab.Read(project, CancellationToken.None);
        Assert.IsNotNull(state3);
        state.ActiveIncidentsJson = new JArray(
            BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", "sev2", state.CurrentVersion, state.CurrentMetadata)).ToString();
        await reporter.Reconcile(project, state3, CancellationToken.None);
        Assert.AreEqual(1, state.MitigatedCount);
    }

    [TestMethod]
    public async Task NinjaReporterCreatesEscalatesAndMitigatesStalledMrIncidents()
    {
        var projectId = 20L;
        var mrCreated = DateTimeOffset.UtcNow.AddDays(-8);
        var state = new NinjaMockState();

        await using var server = new FakeHttpServer((req, body) =>
        {
            var url = req.RawUrl ?? string.Empty;
            if (url.Contains($"/projects/{projectId}/merge_requests?state=merged"))
            {
                if (state.LatestMergedAt == null)
                {
                    return FakeResponse.Json("[]");
                }

                return FakeResponse.Json($$"""
                [{"iid":50,"title":"Recovered","description":"ok","state":"merged","sha":"zzz","author":{"username":"nuget-ninja"},"target_project_id":{{projectId}},"created_at":"{{state.LatestMergedAt.Value.AddMinutes(-5):O}}","merged_at":"{{state.LatestMergedAt.Value:O}}","web_url":"http://gl/mr/50","detailed_merge_status":"mergeable","has_conflicts":false,"draft":false,"head_pipeline":null}]
                """);
            }

            if (url.Contains($"/projects/{projectId}/merge_requests?state=opened"))
            {
                if (!state.HasOpenMr || !url.Contains("&page=1"))
                {
                    return FakeResponse.Json("[]");
                }

                return FakeResponse.Json($$$"""
                [{"iid":42,"title":"Upgrade deps","description":"details","state":"opened","sha":"sha42","author":{"username":"nuget-ninja"},"target_project_id":{{{projectId}}},"created_at":"{{{mrCreated:O}}}","merged_at":null,"web_url":"http://gl/mr/42","detailed_merge_status":"ci_must_pass","has_conflicts":false,"draft":false,"head_pipeline":{"id":500,"status":"failed","sha":"sha42","web_url":"http://gl/p/500"}}]
                """);
            }

            if (url == $"/api/v4/projects/{projectId}/merge_requests/42")
            {
                return FakeResponse.Json($$$"""
                {"iid":42,"title":"Upgrade deps","description":"details","state":"opened","sha":"sha42","author":{"username":"nuget-ninja"},"target_project_id":{{{projectId}}},"created_at":"{{{mrCreated:O}}}","merged_at":null,"web_url":"http://gl/mr/42","detailed_merge_status":"ci_must_pass","has_conflicts":false,"draft":false,"head_pipeline":{"id":500,"status":"failed","sha":"sha42","web_url":"http://gl/p/500"}}
                """);
            }

            if (url.Contains($"/projects/{projectId}/merge_requests/42/diffs"))
            {
                if (!url.Contains("&page=1")) return FakeResponse.Json("[]");
                return FakeResponse.Json("""[{"new_path":"src/App.csproj"}]""");
            }

            if (url.Contains($"/projects/{projectId}/pipelines/500/jobs"))
            {
                if (!url.Contains("&page=1")) return FakeResponse.Json("[]");
                return FakeResponse.Json("""[{"id":1,"name":"test","status":"failed","allow_failure":false,"failure_reason":"script_failure","web_url":"http://gl/j/1"}]""");
            }

            if (req.HttpMethod == "GET" && url.StartsWith("/api/v1/incidents?", StringComparison.Ordinal))
            {
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 0,
                    ["message"] = "ok",
                    ["totalCount"] = state.ActiveIncidents.Count,
                    ["items"] = state.ActiveIncidents
                }.ToString());
            }

            if (req.HttpMethod == "POST" && url == "/api/v1/incidents")
            {
                state.CreatedCount++;
                var reqJson = JObject.Parse(body);
                state.CurrentMetadata = (JObject)reqJson["metadata"]!.DeepClone();
                state.CurrentLevel = "sev3";
                state.CurrentVersion = Guid.NewGuid();
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "created",
                    ["incident"] = BuildIncident(state.IncidentId, reqJson["reportId"]!.Value<string>()!, "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "POST" && url == $"/api/v1/incidents/{state.IncidentId}/severity")
            {
                state.EscalatedCount++;
                state.CurrentLevel = JObject.Parse(body)["level"]!.Value<string>()!;
                state.CurrentVersion = Guid.NewGuid();
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "escalated",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "GET" && url == $"/api/v1/incidents/{state.IncidentId}")
            {
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 0,
                    ["message"] = "ok",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "PATCH" && url == $"/api/v1/incidents/{state.IncidentId}/metadata")
            {
                state.PatchedCount++;
                state.CurrentVersion = Guid.NewGuid();
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "patched",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", state.CurrentLevel, state.CurrentVersion, state.CurrentMetadata)
                }.ToString());
            }

            if (req.HttpMethod == "POST" && url == $"/api/v1/incidents/{state.IncidentId}/mitigate")
            {
                state.MitigatedCount++;
                return FakeResponse.Json(new JObject
                {
                    ["code"] = 2,
                    ["message"] = "mitigated",
                    ["incident"] = BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "mitigated", state.CurrentLevel, Guid.NewGuid(), state.CurrentMetadata)
                }.ToString());
            }

            return new FakeResponse(HttpStatusCode.NotFound, "{}");
        });

        var (settings, token, gitlab, api, provider) = await BuildServicesAsync(server.BaseUrl);
        using var _1 = token;
        using var _2 = gitlab;
        await using var _3 = provider;

        var ninja = new NinjaReporter(api, gitlab, settings, NullLogger<NinjaReporter>.Instance);
        var project = new Project(projectId, "demo-repo", "master", new Namespace("group", "aiursoft"), false, null);

        // 1. Creates Sev3 incident for stalled MR > 24h
        await ninja.Reconcile(project, CancellationToken.None);
        Assert.AreEqual(1, state.CreatedCount);

        // 2. Existing Sev3 incident >= 7d escalates to Sev2; closed MR updates summary metadata
        state.HasOpenMr = false;
        state.ActiveIncidents = new JArray(
            BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", "sev3", state.CurrentVersion, state.CurrentMetadata));
        await ninja.Reconcile(project, CancellationToken.None);
        Assert.AreEqual(1, state.EscalatedCount);
        Assert.AreEqual(1, state.PatchedCount);

        // 3. Subsequent NugetNinja merge recovers and mitigates incident
        state.LatestMergedAt = DateTimeOffset.UtcNow.AddMinutes(-1);
        state.ActiveIncidents = new JArray(
            BuildIncident(state.IncidentId, Guid.NewGuid().ToString(), "active", "sev2", state.CurrentVersion, state.CurrentMetadata));
        await ninja.Reconcile(project, CancellationToken.None);
        Assert.AreEqual(1, state.MitigatedCount);
    }

    [TestMethod]
    public async Task ScannerRunsSingleHealthyPassAndWritesHealthFile()
    {
        await using var server = new FakeHttpServer((req, _) =>
        {
            var url = req.RawUrl ?? string.Empty;
            if (url == "/api/v4/groups/aiursoft")
            {
                return FakeResponse.Json("""{"id":10,"full_path":"aiursoft"}""");
            }

            if (url.Contains("/groups/10/projects"))
            {
                return FakeResponse.Json("[]");
            }

            return new FakeResponse(HttpStatusCode.NotFound, "{}");
        });

        var (_, token, gitlab, _, provider) = await BuildServicesAsync(server.BaseUrl);
        using var _1 = token;
        using var _2 = gitlab;
        await using var _3 = provider;

        var scanner = new Scanner(gitlab, token, provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<Scanner>.Instance);
        using var cts = new CancellationTokenSource();
        await scanner.StartAsync(cts.Token);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(Program.HealthFile) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        await cts.CancelAsync();
        await scanner.StopAsync(CancellationToken.None);
        Assert.IsTrue(File.Exists(Program.HealthFile));
    }

    private static JObject BuildIncident(Guid id, string reportId, string status, string level, Guid version, JObject metadata) =>
        new()
        {
            ["incidentId"] = id.ToString(),
            ["reportId"] = reportId,
            ["title"] = "t",
            ["content"] = "c",
            ["status"] = status,
            ["level"] = level,
            ["version"] = version.ToString(),
            ["metadata"] = metadata.DeepClone()
        };
}
