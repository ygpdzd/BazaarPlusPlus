using BazaarPlusPlus.Android.GameInterop;
using Xunit;

namespace AndroidHost.Tests;

public class LockedPreviewAttributeTests
{
    [Theory]
    [InlineData(13, 10, 20, 20, true, 23)]
    [InlineData(7, 10, 20, 20, true, 17)]
    [InlineData(13, 10, 10, 10, true, 13)]
    [InlineData(10, 10, 20, 20, true, 20)]
    [InlineData(13, 10, 20, 25, false, 25)]
    [InlineData(13, 10, null, 20, false, 20)]
    public void ProjectsOnlyUnmodifiedTemplateValues(
        int live,
        int from,
        int? to,
        int native,
        bool eligible,
        int expected
    )
    {
        Assert.Equal(
            eligible,
            LockedPreviewAttribute.TryProject(live, from, to, native, out var result)
        );
        Assert.Equal(expected, result);
    }
}
