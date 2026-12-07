#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #833: <see cref="OptimumApiBridge.GetLightRGBs(IBlockAccessor, int, int, int, Vec4f)"/> must give
/// the renderers the same values as <c>accessor.GetLightRGBs(x, y, z)</c>: through the registered fill for
/// the client's relaxed block accessor, and through the accessor itself for any other.
/// </summary>
public sealed class LightRgbsBridgeTests
{
    [Fact]
    public void UnregisteredAccessor_IsCalledAndItsValueCopied()
    {
        IBlockAccessor accessor = LightAccessorProxy.Create(out LightAccessorProxy proxy);
        var into = new Vec4f(9f, 9f, 9f, 9f);

        Vec4f result = OptimumApiBridge.GetLightRGBs(accessor, 3, -4, 70000, into);

        Assert.Same(into, result);
        Assert.Equal((3, -4, 70000), Assert.Single(proxy.Calls));
        Assert.Equal(new[] { 3 / 255f, -4 / 255f, 70000 / 255f, 0.5f }, new[] { into.X, into.Y, into.Z, into.W });
    }

    [Fact]
    public void RegisteredAccessor_UsesTheFillWithoutCallingTheAccessor()
    {
        IBlockAccessor accessor = LightAccessorProxy.Create(out LightAccessorProxy proxy);
        var fills = new List<(int, int, int)>();
        OptimumApiBridge.RegisterLightRgbsFill(accessor, (x, y, z, into) =>
        {
            fills.Add((x, y, z));
            into.Set(x, y, z, 1f);
        });
        var buffer = new Vec4f();

        Vec4f first = OptimumApiBridge.GetLightRGBs(accessor, 1, 2, 3, buffer);
        Vec4f second = OptimumApiBridge.GetLightRGBs(accessor, 4, 5, 6, buffer);

        Assert.Same(buffer, first);
        Assert.Same(buffer, second);
        Assert.Equal(new[] { (1, 2, 3), (4, 5, 6) }, fills);
        Assert.Empty(proxy.Calls);
        Assert.Equal(new[] { 4f, 5f, 6f, 1f }, new[] { buffer.X, buffer.Y, buffer.Z, buffer.W });

        IBlockAccessor other = LightAccessorProxy.Create(out LightAccessorProxy otherProxy);
        OptimumApiBridge.GetLightRGBs(other, 7, 8, 9, buffer);
        Assert.Single(otherProxy.Calls);
    }

    [Fact]
    public void RefOverload_CreatesTheVectorOnceAndReusesIt()
    {
        IBlockAccessor accessor = LightAccessorProxy.Create(out _);
        Vec4f? field = null;

        Vec4f first = OptimumApiBridge.GetLightRGBs(accessor, 1, 2, 3, ref field);
        Vec4f second = OptimumApiBridge.GetLightRGBs(accessor, 4, 5, 6, ref field);

        Assert.NotNull(field);
        Assert.Same(field, first);
        Assert.Same(field, second);
        Assert.Equal(4 / 255f, field!.X);
    }

    [Fact]
    public void Register_IgnoresNullArguments()
    {
        IBlockAccessor accessor = LightAccessorProxy.Create(out LightAccessorProxy proxy);
        OptimumApiBridge.RegisterLightRgbsFill(null, (_, _, _, _) => { });
        OptimumApiBridge.RegisterLightRgbsFill(accessor, null);

        OptimumApiBridge.GetLightRGBs(accessor, 0, 0, 0, new Vec4f());

        Assert.Single(proxy.Calls);
    }

    public class LightAccessorProxy : DispatchProxy
    {
        public List<(int, int, int)> Calls { get; } = new();

        public static IBlockAccessor Create(out LightAccessorProxy proxy)
        {
            IBlockAccessor accessor = DispatchProxy.Create<IBlockAccessor, LightAccessorProxy>();
            proxy = (LightAccessorProxy)(object)accessor;
            return accessor;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IBlockAccessor.GetLightRGBs) && args?.Length == 3)
            {
                int x = (int)args[0]!, y = (int)args[1]!, z = (int)args[2]!;
                Calls.Add((x, y, z));
                return new Vec4f(x / 255f, y / 255f, z / 255f, 0.5f);
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
