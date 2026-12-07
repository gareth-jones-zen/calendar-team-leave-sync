using static TeamLeave.Tests.Fixtures;

namespace TeamLeave.Tests;

/// <summary>Every folder and file a test makes comes from TestTemp (background-tools-lib's tests/Shared/TestTemp.cs),
/// in the run's folder, which goes when the run ends: no test asks the system for its temp folder itself.</summary>
public sealed class TempUseTests
{
    [Fact]
    public void Only_TestTemp_asks_where_the_temp_folder_is() => TestTemp.AssertNoDirectTempUse(TestTemp.ProjectFolder);

    /// <summary>Fixtures.Config()'s folder has no owner to dispose it (about 197 a run were left in %TEMP% until
    /// 7 Dec 2026): it must be in the run's folder, which the run removes.</summary>
    [Fact]
    public void The_settings_helpers_folder_is_in_the_runs_folder()
    {
        var path = Path.GetFullPath(Config().Path);
        Assert.StartsWith(Path.GetFullPath(TestTemp.RunFolder).TrimEnd('\\') + "\\", path, StringComparison.OrdinalIgnoreCase);
    }
}
