using System.Diagnostics;

namespace MiruPlay.Windows.Tests;

public sealed class ReleasePackagingTests
{
    [Fact]
    public void InstallerUsesTheSingleInstallIdentityAndDirectory()
    {
        var installer = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "installer", "MiruPlay.iss"));
        Assert.Contains("{{9A0FC862-354F-4D39-958B-26DCAB4B2235}}", installer, StringComparison.Ordinal);
        Assert.Contains("{localappdata}\\Programs\\MiruPlay", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("MiruPlay Full", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("MyEdition", installer, StringComparison.Ordinal);
        Assert.DoesNotContain("edition.txt", installer, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleasePipelinePacksTheNetEaseBridgeFromSourceInsteadOfCommittingTheArtifact()
    {
        var root = FindRepositoryRoot();
        var publish = File.ReadAllText(Path.Combine(root, "tools", "Publish-Release.ps1"));
        var validator = File.ReadAllText(Path.Combine(root, "tools", "Test-ReleaseArtifacts.ps1"));
        var ci = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        var readme = File.ReadAllText(Path.Combine(root, "integrations", "netease-betterncm-miruplay", "README.md"));
        Assert.False(File.Exists(Path.Combine(root, "integrations", "netease-betterncm-miruplay", "MiruPlayBridge.plugin")));
        Assert.True(File.Exists(Path.Combine(root, "tools", "Pack-NeteaseBridgePlugin.ps1")));
        Assert.Contains("Pack-NeteaseBridgePlugin.ps1", publish, StringComparison.Ordinal);
        Assert.Contains("neteaseBridge = [ordered]@{", publish, StringComparison.Ordinal);
        Assert.Contains("manualAsset = $bridgeManualAssetName", publish, StringComparison.Ordinal);
        Assert.Contains("betterNcm = [ordered]@{", publish, StringComparison.Ordinal);
        Assert.Contains("integrations/netease-bridge/MiruPlayBridge.plugin", publish, StringComparison.Ordinal);
        Assert.Contains("NetEase bridge plugin", validator, StringComparison.Ordinal);
        Assert.Contains("node --test integrations/netease-betterncm-miruplay/tests/core.test.mjs", ci, StringComparison.Ordinal);
        Assert.Contains("Pack-NeteaseBridgePlugin.ps1 -Verify", ci, StringComparison.Ordinal);
        Assert.Contains("一键安装", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void ReleasePipelineBuildsOnePackageWithoutBundlingTheEnhancementPack()
    {
        var root = FindRepositoryRoot();
        var publish = File.ReadAllText(Path.Combine(root, "tools", "Publish-Release.ps1"));
        var project = File.ReadAllText(Path.Combine(root, "src", "MiruPlay.Windows", "MiruPlay.Windows.csproj"));
        var ci = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        Assert.DoesNotContain("-Edition", publish, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IncludeRifeEnhancement", publish, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("IncludeRifeEnhancement", project, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("-Edition", ci, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Fetch-ReleaseEnhancement", ci, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolvedReleaseVersionIsStampedIntoThePublishedApplicationAndValidated()
    {
        var root = FindRepositoryRoot();
        var publish = File.ReadAllText(Path.Combine(root, "tools", "Publish-Release.ps1"));
        var ci = File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml"));
        var validator = File.ReadAllText(Path.Combine(root, "tools", "Test-ReleaseArtifacts.ps1"));
        Assert.Contains("$parameters = @{ Version = $version }", ci, StringComparison.Ordinal);
        Assert.Contains(".\\tools\\Publish-Release.ps1 @parameters", ci, StringComparison.Ordinal);
        Assert.Contains("-p:Version=$Version", publish, StringComparison.Ordinal);
        Assert.Contains("$portableProductVersion -notmatch $versionPattern", validator, StringComparison.Ordinal);
        Assert.Contains("$installedProductVersion -notmatch $versionPattern", validator, StringComparison.Ordinal);
    }

    [Fact]
    public void EnhancementPackWorkflowKeepsReleaseNotesHereStringInsideTheRunBlock()
    {
        var workflow = File.ReadAllLines(Path.Combine(FindRepositoryRoot(), ".github", "workflows", "enhancement-pack.yml"));
        var opening = Array.FindIndex(workflow, line => line.Trim() == "$notes = @\"");
        Assert.True(opening >= 0, "The enhancement pack publish step must define its release notes here-string.");
        var indent = workflow[opening].Length - workflow[opening].TrimStart().Length;
        var closing = Array.FindIndex(workflow, opening + 1, line => line == new string(' ', indent) + "\"@");
        Assert.True(closing > opening, "The release notes here-string must close at the YAML block content indentation.");
        for (var index = opening + 1; index <= closing; index++)
        {
            if (workflow[index].Length == 0)
                continue;
            Assert.True(workflow[index].Length - workflow[index].TrimStart().Length >= indent,
                $"Release notes line {index + 1} must stay inside the workflow run block scalar.");
        }
    }

    [Fact]
    public void CiExposesAutomaticManualReleaseAfterValidation()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepositoryRoot(), ".github", "workflows", "ci.yml"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("  workflow_dispatch:\n", workflow, StringComparison.Ordinal);
        var dispatchStart = workflow.IndexOf("  workflow_dispatch:\n", StringComparison.Ordinal);
        var dispatchEnd = workflow.IndexOf("\npermissions:", dispatchStart, StringComparison.Ordinal);
        Assert.True(dispatchStart >= 0 && dispatchEnd > dispatchStart, "CI must expose a workflow_dispatch input block.");
        var dispatchInputs = workflow[dispatchStart..dispatchEnd];
        Assert.Contains("      publish_release:\n", workflow, StringComparison.Ordinal);
        Assert.Contains("      publish_release:\n", dispatchInputs, StringComparison.Ordinal);
        Assert.Contains("        type: boolean\n", workflow, StringComparison.Ordinal);
        Assert.Contains("        default: false\n", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("      version:\n", dispatchInputs, StringComparison.Ordinal);
        Assert.DoesNotContain("inputs.version", workflow, StringComparison.Ordinal);
        Assert.Contains("      release_version: ${{ steps.release_version.outputs.version }}\n", workflow, StringComparison.Ordinal);
        Assert.Contains("RELEASE_VERSION: ${{ needs.build-test.outputs.release_version }}", workflow, StringComparison.Ordinal);
        Assert.Contains(@"tools\Resolve-ReleaseVersion.ps1 -ProjectVersion $projectVersion -LatestTag $latestTag", workflow, StringComparison.Ordinal);
        Assert.Contains("if ($env:PUBLISH_RELEASE -ne 'true')", workflow, StringComparison.Ordinal);
        Assert.Contains("        if: github.event_name == 'workflow_dispatch'\n", workflow, StringComparison.Ordinal);
        Assert.Contains("if: startsWith(github.ref, 'refs/tags/v') || (github.event_name == 'workflow_dispatch' && inputs.publish_release == true)", workflow, StringComparison.Ordinal);
        Assert.Contains("if ($null -eq $latest -or $candidate -gt $latest)", workflow, StringComparison.Ordinal);
        Assert.Contains("Project.PropertyGroup.VersionPrefix", workflow, StringComparison.Ordinal);
        Assert.DoesNotContain("BangumiOAuthClient.cs", workflow, StringComparison.Ordinal);
        Assert.Contains("if ($existingTag.Count -gt 0)", workflow, StringComparison.Ordinal);
        Assert.Contains("if ($env:GITHUB_REF -ne 'refs/heads/master')", workflow, StringComparison.Ordinal);
        Assert.Contains("gh release create $tag @files --target $env:GITHUB_SHA --title \"MiruPlay $tag\" --generate-notes", workflow, StringComparison.Ordinal);
        Assert.Contains("    needs: [build-test, libmpv-integration]\n", workflow, StringComparison.Ordinal);
        var validateArtifacts = workflow.IndexOf("      - name: Validate portable and installer artifacts", StringComparison.Ordinal);
        var publishRelease = workflow.IndexOf("      - name: Publish GitHub Release", StringComparison.Ordinal);
        Assert.True(validateArtifacts > 0 && publishRelease > validateArtifacts,
            "The manual release path must validate the built artifacts before publication.");
    }

    [Theory]
    [InlineData("0.1.9", "v0.1.9", "0.1.10")]
    [InlineData("0.1.8", "v0.1.9", "0.1.10")]
    [InlineData("0.1.9", "v0.1.99", "0.1.100")]
    [InlineData("0.2.0", "v0.1.9", "0.2.0")]
    [InlineData("0.2.0", "v0.2.0", "0.2.1")]
    [InlineData("0.1.9", "", "0.1.9")]
    [InlineData("0.1.9", "refs/tags/v0.1.9", "0.1.10")]
    public void ReleaseVersionResolverAdvancesPastTheNewestReleasedVersion(string projectVersion, string latestTag, string expected)
    {
        var result = RunReleaseVersionResolver(projectVersion, latestTag);
        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.Equal(expected, result.StandardOutput.Trim());
    }

    [Theory]
    [InlineData("v0.1.9", "v0.1.8")]
    [InlineData("0.1.09", "v0.1.8")]
    [InlineData("0.1.9", "v0.2.0-rc.1")]
    public void ReleaseVersionResolverRejectsNonStableSemVer(string projectVersion, string latestTag)
    {
        var result = RunReleaseVersionResolver(projectVersion, latestTag);
        Assert.NotEqual(0, result.ExitCode);
        Assert.Contains("is not stable SemVer", result.StandardError, StringComparison.Ordinal);
    }

    private static (int ExitCode, string StandardOutput, string StandardError) RunReleaseVersionResolver(string projectVersion, string latestTag)
    {
        var script = Path.Combine(FindRepositoryRoot(), "tools", "Resolve-ReleaseVersion.ps1");
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, "-ProjectVersion", projectVersion, "-LatestTag", latestTag })
            startInfo.ArgumentList.Add(argument);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start PowerShell to test the release version resolver.");
        var standardOutput = process.StandardOutput.ReadToEnd();
        var standardError = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(15_000), "The release version resolver test timed out.");
        return (process.ExitCode, standardOutput, standardError);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "installer", "MiruPlay.iss")))
                return directory.FullName;
        }
        throw new DirectoryNotFoundException("Could not locate the repository root.");
    }
}
