using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.PipelineWatchDog.Tests;

[TestClass]
public sealed class RuntimeContractTests
{
    private TestEnvironment environment = null!;

    [TestInitialize]
    public void Initialize()
    {
        environment = new TestEnvironment();
        environment.Set("GITLAB_URL", "https://gitlab.example/");
        environment.Set("GITLAB_ACCESS_TOKEN", "initial-test-token");
        environment.Set("ALERTCENTER_URL", "https://alerts.example/");
        environment.Set("ALERTCENTER_API_KEY", "test-key");
        environment.Set("GITLAB_GROUPS", "aiursoft, aiursoft, aiursoft/team");
        environment.Set("TOKEN_DIRECTORY", environment.DirectoryPath);
        environment.Set("PIPELINE_REFERENCE_URL", null);
        environment.Set("NINJA_REFERENCE_URL", null);
        File.Delete(Program.HealthFile);
    }

    [TestCleanup]
    public void Cleanup()
    {
        File.Delete(Program.HealthFile);
        environment.Dispose();
    }

    [TestMethod]
    public void SettingsNormalizeEndpointsAndDeduplicateExactGroups()
    {
        var settings = Settings.Load();
        Assert.AreEqual("https://gitlab.example", settings.GitLabUrl);
        Assert.AreEqual("https://alerts.example", settings.AlertCenterUrl);
        CollectionAssert.AreEqual(new[] { "aiursoft", "aiursoft/team" }, settings.Groups);
        Assert.AreEqual(environment.DirectoryPath, settings.TokenDirectory);
        Assert.IsNull(settings.PipelineReferenceUrl);
        Assert.IsNull(settings.NinjaReferenceUrl);
    }

    [TestMethod]
    public void OptionalReferenceUrlsAreTrimmedAndPreserveQueryAndFragment()
    {
        environment.Set("PIPELINE_REFERENCE_URL", "  https://docs.example/runbooks/pipeline.html?lang=en#triage  ");
        environment.Set("NINJA_REFERENCE_URL", "\thttps://docs.example/runbooks/ninja.html#recovery\n");
        var settings = Settings.Load();
        Assert.AreEqual("https://docs.example/runbooks/pipeline.html?lang=en#triage", settings.PipelineReferenceUrl);
        Assert.AreEqual("https://docs.example/runbooks/ninja.html#recovery", settings.NinjaReferenceUrl);
    }

    [TestMethod]
    public void WhitespaceReferenceUrlsAreTreatedAsUnset()
    {
        environment.Set("PIPELINE_REFERENCE_URL", "   ");
        environment.Set("NINJA_REFERENCE_URL", "\t\n");
        var settings = Settings.Load();
        Assert.IsNull(settings.PipelineReferenceUrl);
        Assert.IsNull(settings.NinjaReferenceUrl);
    }

    [TestMethod]
    [DataRow("PIPELINE_REFERENCE_URL", "ftp://docs.example/runbook.html")]
    [DataRow("PIPELINE_REFERENCE_URL", "https://user:pass@docs.example/runbook.html")]
    [DataRow("PIPELINE_REFERENCE_URL", "/relative/runbook.html")]
    [DataRow("NINJA_REFERENCE_URL", "javascript:alert(1)")]
    [DataRow("NINJA_REFERENCE_URL", "https://token@docs.example/runbook.html")]
    public void RejectInvalidReferenceUrls(string variable, string value)
    {
        environment.Set(variable, value);
        Assert.ThrowsExactly<InvalidOperationException>(() => Settings.Load());
    }

    [TestMethod]
    public void RejectOverlongReferenceUrl()
    {
        environment.Set("PIPELINE_REFERENCE_URL", "https://docs.example/" + new string('a', 2040));
        Assert.ThrowsExactly<InvalidOperationException>(() => Settings.Load());
    }

    [TestMethod]
    [DataRow("ftp://gitlab.example")]
    [DataRow("https://token@gitlab.example")]
    [DataRow("https://gitlab.example/?token=secret")]
    [DataRow("https://gitlab.example/#fragment")]
    public void RejectCredentialBearingOrInvalidEndpoints(string endpoint)
    {
        environment.Set("GITLAB_URL", endpoint);
        Assert.ThrowsExactly<InvalidOperationException>(() => Settings.Load());
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("/aiursoft")]
    [DataRow("aiursoft/")]
    [DataRow("aiursoft//team")]
    public void RejectInvalidGroupPaths(string groups)
    {
        environment.Set("GITLAB_GROUPS", groups);
        Assert.ThrowsExactly<InvalidOperationException>(() => Settings.Load());
    }

    [TestMethod]
    public async Task HealthcheckDoesNotNeedCredentialsAndRejectsMissingEvidence()
    {
        environment.Set("GITLAB_ACCESS_TOKEN", null);
        environment.Set("ALERTCENTER_API_KEY", null);
        Assert.AreEqual(1, await Program.Main(["--healthcheck"]));
    }

    [TestMethod]
    [DataRow(1, 0)]
    [DataRow(16, 1)]
    public async Task HealthcheckKeepsItsExistingFreshnessBoundary(int minutesOld, int expected)
    {
        await File.WriteAllTextAsync(Program.HealthFile, "test");
        File.SetLastWriteTimeUtc(Program.HealthFile, DateTime.UtcNow.AddMinutes(-minutesOld));
        Assert.AreEqual(expected, await Program.Main(["--healthcheck"]));
    }

    [TestMethod]
    public async Task ExistingSavedCredentialWinsWithoutRotation()
    {
        await SaveCredential("https://gitlab.example", false);
        using var token = new GitLabToken(Settings.Load(), NullLogger<GitLabToken>.Instance);
        await token.Refresh(CancellationToken.None);
        Assert.AreEqual("saved-test-token", token.Current);
    }

    [TestMethod]
    public async Task InterruptedRotationRemainsBlocked()
    {
        await SaveCredential("https://gitlab.example", true);
        using var token = new GitLabToken(Settings.Load(), NullLogger<GitLabToken>.Instance);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => token.Refresh(CancellationToken.None));
    }

    [TestMethod]
    public async Task SavedCredentialForAnotherEndpointIsRejected()
    {
        await SaveCredential("https://other.example", false);
        using var token = new GitLabToken(Settings.Load(), NullLogger<GitLabToken>.Instance);
        await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => token.Refresh(CancellationToken.None));
    }

    [TestMethod]
    public async Task SavedTokenDirectoryKeepsOneWriter()
    {
        await SaveCredential("https://gitlab.example", false);
        using var first = new GitLabToken(Settings.Load(), NullLogger<GitLabToken>.Instance);
        using var second = new GitLabToken(Settings.Load(), NullLogger<GitLabToken>.Instance);
        await first.Refresh(CancellationToken.None);
        await Assert.ThrowsExactlyAsync<IOException>(() => second.Refresh(CancellationToken.None));
    }

    [TestMethod]
    public void GitLabFailedJobPayloadPreservesItsIdentity()
    {
        var job = JsonSerializer.Deserialize<PipelineJob>("""
            {"id":123,"name":"s360","status":"failed","allow_failure":false,"failure_reason":"script_failure","web_url":"https://gitlab.example/jobs/123"}
            """, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.IsNotNull(job);
        Assert.AreEqual(123L, job.Id);
        Assert.IsFalse(job.AllowFailure);
    }

    private Task SaveCredential(string endpoint, bool pending) => File.WriteAllTextAsync(
        Path.Combine(environment.DirectoryPath, "gitlab-token.json"),
        JsonSerializer.Serialize(new { Endpoint = endpoint, Token = "saved-test-token", RotatedAt = DateTimeOffset.UtcNow, RotationPending = pending }));
}
