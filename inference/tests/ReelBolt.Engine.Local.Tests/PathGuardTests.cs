using AwesomeAssertions;
using ReelBolt.Engine.Host.Local;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class PathGuardTests
{
    [SymlinkFact]
    public async Task Opening_a_file_whose_handle_resolves_outside_the_project_is_refused()
    {
        string root = Path.Combine(Path.GetTempPath(), "reelbolt-pathguard-" + Guid.NewGuid().ToString("N"));
        string project = Path.Combine(root, "p");
        Directory.CreateDirectory(project);
        try
        {
            string inside = Path.Combine(project, "a.mp4");
            await File.WriteAllTextAsync(inside, "inside");
            string outside = Path.Combine(root, "outside.mp4");
            await File.WriteAllTextAsync(outside, "outside");
            File.CreateSymbolicLink(Path.Combine(project, "link.mp4"), Path.Combine("..", "outside.mp4"));

            using (FileStream? accepted = PathGuard.OpenRead(project, inside))
            {
                accepted.Should().NotBeNull();
            }

            PathGuard.OpenRead(project, outside).Should().BeNull();
            PathGuard.OpenRead(project, Path.Combine(project, "link.mp4")).Should().BeNull();
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
