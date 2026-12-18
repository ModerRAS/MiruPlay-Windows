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
