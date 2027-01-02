using System.Reflection;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

public sealed class UnsafeAccessorTests
{
    [Fact]
    public void GetOriginXZ_AccessesPrivateOriginFieldsDirectly()
    {
        var culler = new FrustumCulling();

        ref double originX = ref OptimumApiBridge.GetOriginX(culler);
        ref double originZ = ref OptimumApiBridge.GetOriginZ(culler);
        originX = 100.5;
        originZ = -200.25;

        Assert.Equal(100.5, originX);
        Assert.Equal(-200.25, originZ);

        var fieldX = typeof(FrustumCulling).GetField("originX", BindingFlags.Instance | BindingFlags.NonPublic);
        var fieldZ = typeof(FrustumCulling).GetField("originZ", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(fieldX);
        Assert.NotNull(fieldZ);
        Assert.Equal(100.5, (double)fieldX.GetValue(culler)!);
        Assert.Equal(-200.25, (double)fieldZ.GetValue(culler)!);

        originX = 300.75;
        originZ = 450.5;
        Assert.Equal(300.75, (double)fieldX.GetValue(culler)!);
        Assert.Equal(450.5, (double)fieldZ.GetValue(culler)!);
    }
}
