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
    public void CiExposesGuardedManualReleaseAfterValidation()
    {
        var workflow = File.ReadAllText(Path.Combine(FindRepositoryRoot(), ".github", "workflows", "ci.yml"))
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("  workflow_dispatch:\n", workflow, StringComparison.Ordinal);
        Assert.Contains("      publish_release:\n", workflow, StringComparison.Ordinal);
        Assert.Contains("        type: boolean\n", workflow, StringComparison.Ordinal);
        Assert.Contains("        default: false\n", workflow, StringComparison.Ordinal);
        Assert.Contains("if: github.event_name == 'workflow_dispatch' && inputs.publish_release == true", workflow, StringComparison.Ordinal);
        Assert.Contains("if: startsWith(github.ref, 'refs/tags/v') || (github.event_name == 'workflow_dispatch' && inputs.publish_release == true)", workflow, StringComparison.Ordinal);
        Assert.Contains("if ($requested -le $latest)", workflow, StringComparison.Ordinal);
        Assert.Contains("Project.PropertyGroup.VersionPrefix", workflow, StringComparison.Ordinal);
        Assert.Contains("MiruPlay-Windows/$version (Windows)", workflow, StringComparison.Ordinal);
        Assert.Contains("if ($existingTag.Count -gt 0)", workflow, StringComparison.Ordinal);
        Assert.Contains("if ($env:GITHUB_REF -ne 'refs/heads/master')", workflow, StringComparison.Ordinal);
        Assert.Contains("gh release create $tag @files --target $env:GITHUB_SHA --title \"MiruPlay $tag\" --generate-notes", workflow, StringComparison.Ordinal);
        Assert.Contains("    needs: [build-test, libmpv-integration]\n", workflow, StringComparison.Ordinal);
        var validateArtifacts = workflow.IndexOf("      - name: Validate portable and installer artifacts", StringComparison.Ordinal);
        var publishRelease = workflow.IndexOf("      - name: Publish GitHub Release", StringComparison.Ordinal);
        Assert.True(validateArtifacts > 0 && publishRelease > validateArtifacts,
            "The manual release path must validate the built artifacts before publication.");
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
