using System.IO;
using System.Threading.Tasks;

namespace Unlimotion.Test;

public sealed class NuGetCliWorkflowContractTests
{
    private static Task<string> Read(string path) =>
        File.ReadAllTextAsync(PlatformShellProjectContracts.GetRepositoryPath(path));

    [Test]
    public async Task ReleaseTag_IsPassedToTheShellAsEnvironmentData()
    {
        var signal = await Read(".github/workflows/nuget-release.yml");
        var workflow = await Read(".github/workflows/publish-nuget.yml");

        await Assert.That(signal).Contains("types: [published]");
        await Assert.That(signal).Contains("TAG: ${{ github.event.release.tag_name }}");
        await Assert.That(signal).Contains("\"$TAG\"");
        await Assert.That(signal).DoesNotContain("run: ${{");
        await Assert.That(workflow).Contains("TAG: ${{ needs.plan.outputs.tag }}");
        await Assert.That(workflow).DoesNotContain("'${{ needs.plan.outputs.tag }}'");
    }

    [Test]
    public async Task PublishedCli_UsesTheValidatedStableTagVersion()
    {
        var plan = await Read("eng/nuget-release/plan.py");
        var workflow = await Read(".github/workflows/publish-nuget.yml");
        var project = await Read("src/Unlimotion.Cli/Unlimotion.Cli.csproj");

        await Assert.That(project).DoesNotContain("<Version>");
        await Assert.That(plan).Contains("tag, sha = run[\"head_branch\"], run[\"head_sha\"]");
        await Assert.That(plan).Contains("re.fullmatch(");
        await Assert.That(plan).Contains("version = match[1]");
        await Assert.That(plan).Contains("not tag.startswith(\"v\") or release[\"prerelease\"]");
        await Assert.That(workflow).Contains("STABLE_V_ONLY: 'true'");
        await Assert.That(workflow).Contains("-p:PackageVersion=${{ needs.plan.outputs.version }}");
        await Assert.That(workflow).DoesNotContain("secrets.NUGET_API_KEY");
    }
}
