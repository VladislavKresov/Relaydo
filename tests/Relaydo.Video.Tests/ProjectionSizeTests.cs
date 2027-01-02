using System;
using Relaydo.Android;
using Xunit;

namespace Relaydo.Video.Tests;

public class ProjectionSizeTests
{
    [Theory]
    [InlineData(1080,2400,1920,864,1920)]  // phone display
    [InlineData(1080,1661,1920,1080,1660)] // selected app excludes system bars
    [InlineData(1920,1080,1280,1280,720)]
    [InlineData(1197,1792,1280,800,1198)]
    [InlineData(2200,1440,854,732,480)]
    [InlineData(412,511,854,412,510)]
    [InlineData(7,320,854,16,320)]
    public void CaptureFitsTheRequestedProfile(int w, int h, int size, int width, int height)
    {
        Assert.Equal(new ProjectionSize(width,height),new ProjectionSize(w,h).Fit(size));
    }

    [Fact]
    public void WindowRotationPreservesTheShapeOnExistingEncoderSurfaces()
    {
        var landscape = new ProjectionSize(1920,1080);
        Assert.Equal((0,656,1080,608),landscape.Viewport(1080,1920));
        Assert.Equal((0,0,1280,720),landscape.Viewport(1280,720));
        var portrait = new ProjectionSize(1080,1920);
        Assert.Equal((656,0,608,1080),portrait.Viewport(1920,1080));
        Assert.Equal((0,0,720,1280),portrait.Viewport(720,1280));
    }

    [Fact]
    public void EmptyProjectionIsRejectedBeforeCodecCreation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectionSize(0,720).Fit(1280));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ProjectionSize(1280,0).Fit(1280));
    }
}
