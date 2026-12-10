using Aim;

namespace Aim.Tests;

public class ReviewAgentLimitsTests
{
    [Fact]
    public void ToolIterationsUseTheLargestValueTheFunctionClientAccepts()
    {
        // FunctionInvokingChatClient rejects a value below 1 and has no unlimited setting.
        Assert.Equal(int.MaxValue, ReviewAgentLimits.UnlimitedToolIterations);
        Assert.True(ReviewAgentLimits.UnlimitedToolIterations >= 1);
    }

    [Fact]
    public void ToolCharsFallBackToTheDefaultOutsideTheAllowedRange()
    {
        Assert.Equal(4000, ReviewAgentLimits.ResolveToolChars(4000));
        Assert.Equal(ReviewAgentLimits.DefaultToolChars, ReviewAgentLimits.ResolveToolChars(0));
        Assert.Equal(ReviewAgentLimits.DefaultToolChars, ReviewAgentLimits.ResolveToolChars(ReviewAgentLimits.MaxToolChars + 1));
    }

    [Fact]
    public void ToolRevisionFollowsCommitOrRangeHeadAndIsAbsentForStaged()
    {
        Assert.Null(ReviewAgentLimits.ToolRevision(Target(null, null, null)));
        Assert.Equal("feature", ReviewAgentLimits.ToolRevision(Target("main", "feature", null)));
        Assert.Equal("abc123", ReviewAgentLimits.ToolRevision(Target(null, null, "abc123")));
    }

    private static ReviewTarget Target(string? from, string? to, string? commit)
    {
        Assert.True(ReviewTarget.TryParse(from, to, commit, false, false, "text", out var target, out var error), error);
        return target;
    }
}
