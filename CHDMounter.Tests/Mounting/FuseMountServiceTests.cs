using CHDMounter.Mounting.Fuse;

namespace CHDMounter.Tests.Mounting;

public class FuseMountServiceTests
{
    [Fact]
    public void BuildFailureGuidanceMentionsFusePrerequisites()
    {
        var guidance = FuseMountService.BuildFailureGuidance();

        Assert.False(string.IsNullOrWhiteSpace(guidance));
        Assert.Contains("fuse", guidance, StringComparison.OrdinalIgnoreCase);
    }
}
