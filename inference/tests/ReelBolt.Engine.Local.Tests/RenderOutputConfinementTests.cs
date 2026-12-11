using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ReelBolt.Shared.Data.Models;
using Xunit;

namespace ReelBolt.Engine.Local.Tests;

public sealed class RenderOutputConfinementTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "reelbolt-render-out-" + Guid.NewGuid().ToString("N"));
    private readonly string _projectFolder;
    private readonly ProjectRecord _project;

    public RenderOutputConfinementTests()
    {
        _projectFolder = Path.Combine(_root, "trip");
        Directory.CreateDirectory(_projectFolder);
        _project = new LocalStore(_root).UpsertProject("trip", _projectFolder);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void An_absent_renders_folder_is_created_inside_the_project()
    {
        var renders = LocalTimelineRender.RenderDirectory(_project);

        Directory.Exists(renders).Should().BeTrue();
        Path.GetFileName(renders).Should().Be("renders");
        ResolvedPath.IsInside(_projectFolder, renders).Should().BeTrue();
    }

    [SymlinkFact]
    public void A_symlinked_renders_folder_is_refused()
    {
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        Directory.CreateSymbolicLink(Path.Combine(_projectFolder, "renders"), outside);

        var act = () => LocalTimelineRender.RenderDirectory(_project);

        var error = act.Should().Throw<LocalRenderException>();
        error.Which.Code.Should().Be(LocalRenderCodes.OutputUnsafe);
        Directory.EnumerateFileSystemEntries(outside).Should().BeEmpty();
    }

    [Fact]
    public void A_renders_path_that_is_a_file_is_refused()
    {
        File.WriteAllText(Path.Combine(_projectFolder, "renders"), "not a folder");

        var act = () => LocalTimelineRender.RenderDirectory(_project);

        act.Should().Throw<LocalRenderException>().Which.Code.Should().Be(LocalRenderCodes.OutputUnsafe);
    }
}
