using Aim;

namespace Aim.Tests;

public class VerboseOptionTests
{
    [Fact]
    public async Task CommitHelpListsVerbose()
    {
        using var capture = CliCapture.Hold();

        var code = await CliRoot.Create().Parse(["commit", "--help"]).InvokeAsync();

        Assert.Equal(0, code);
        var help = capture.Stdout.ToString();
        Assert.Contains("-v", help);
        Assert.Contains("--verbose", help);
        Assert.Contains("redacted", help, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReviewHelpListsVerbose()
    {
        using var capture = CliCapture.Hold();

        var code = await CliRoot.Create().Parse(["review", "--help"]).InvokeAsync();

        Assert.Equal(0, code);
        var help = capture.Stdout.ToString();
        Assert.Contains("-v", help);
        Assert.Contains("--verbose", help);
    }

    [Fact]
    public void VerboseParsesOnCommitAndReview()
    {
        var commit = CliRoot.Create().Parse(["commit", "-v"]);
        Assert.Empty(commit.Errors);
        Assert.True(commit.GetValue<bool>("--verbose"));

        var rooted = CliRoot.Create().Parse(["--verbose", "commit", "--amend"]);
        Assert.Empty(rooted.Errors);
        Assert.True(rooted.GetValue<bool>("--verbose"));

        var review = CliRoot.Create().Parse(["review", "--verbose", "--preview"]);
        Assert.Empty(review.Errors);
        Assert.True(review.GetValue<bool>("--verbose"));

        var off = CliRoot.Create().Parse(["commit"]);
        Assert.Empty(off.Errors);
        Assert.False(off.GetValue<bool>("--verbose"));

        var both = CliRoot.Create().Parse(["commit", "-a", "-v"]);
        Assert.Empty(both.Errors);
        Assert.True(both.GetValue<bool>("--verbose"));
        Assert.Equal(true, both.GetValue<bool?>("--all"));

        var rootedAll = CliRoot.Create().Parse(["-v", "commit", "--all"]);
        Assert.Empty(rootedAll.Errors);
        Assert.True(rootedAll.GetValue<bool>("--verbose"));
        Assert.Equal(true, rootedAll.GetValue<bool?>("--all"));

        var config = CliRoot.Create().Parse(["config", "--show", "-v"]);
        Assert.Empty(config.Errors);
    }
}
