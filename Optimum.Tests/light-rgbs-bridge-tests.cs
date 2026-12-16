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
[Collection("LightRgbsHarmony")]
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
    public void BlockPosOverload_FillsAtInternalYAndFallsBackToTheAccessorsOwnOverload()
    {
        IBlockAccessor registered = LightAccessorProxy.Create(out _);
        var fills = new List<(int, int, int)>();
        OptimumApiBridge.RegisterLightRgbsFill(registered, (x, y, z, into) => { fills.Add((x, y, z)); into.Set(1f, 1f, 1f, 1f); });
        var pos = new BlockPos(10, 20, 30, 2);
        Vec4f? field = null;

        OptimumApiBridge.GetLightRGBs(registered, pos, ref field);
        Assert.Equal((10, 20 + 2 * BlockPos.DimensionBoundary, 30), Assert.Single(fills));

        IBlockAccessor other = LightAccessorProxy.Create(out LightAccessorProxy otherProxy);
        Vec4f result = OptimumApiBridge.GetLightRGBs(other, pos, ref field);
        Assert.Same(field, result);
        Assert.Same(pos, Assert.Single(otherProxy.PosCalls));
        Assert.Equal(0.25f, result.W);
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

    [Fact]
    public void HarmonyPatchedFlag_BypassesRegisteredFillAndRestoresWhenCleared()
    {
        IBlockAccessor accessor = LightAccessorProxy.Create(out LightAccessorProxy proxy);
        var fills = new List<(int, int, int)>();
        OptimumApiBridge.RegisterLightRgbsFill(accessor, (x, y, z, into) =>
        {
            fills.Add((x, y, z));
            into.Set(9f, 9f, 9f, 1f);
        });
        var pos = new BlockPos(10, 20, 30, 1);
        var buffer = new Vec4f();
        Vec4f? refBuffer = null;
        Vec4f? posBuffer = null;

        try
        {
            OptimumApiBridge.SetLightRgbsHarmonyPatched(true);

            Vec4f xyzResult = OptimumApiBridge.GetLightRGBs(accessor, 3, 4, 5, buffer);
            Assert.Same(buffer, xyzResult);
            Assert.Empty(fills);
            Assert.Equal((3, 4, 5), Assert.Single(proxy.Calls));
            Assert.Equal(0.5f, xyzResult.W);

            Vec4f refResult = OptimumApiBridge.GetLightRGBs(accessor, 6, 7, 8, ref refBuffer);
            Assert.Same(refBuffer, refResult);
            Assert.Empty(fills);
            Assert.Equal(2, proxy.Calls.Count);
            Assert.Equal((6, 7, 8), proxy.Calls[1]);
            Assert.Equal(0.5f, refResult.W);

            Vec4f posResult = OptimumApiBridge.GetLightRGBs(accessor, pos, ref posBuffer);
            Assert.Same(posBuffer, posResult);
            Assert.Empty(fills);
            Assert.Same(pos, Assert.Single(proxy.PosCalls));
            Assert.Equal(0.25f, posResult.W);

            // Null into is allocated safely instead of throwing.
            Vec4f nullIntoResult = OptimumApiBridge.GetLightRGBs(accessor, 1, 2, 3, (Vec4f)null!);
            Assert.NotNull(nullIntoResult);
            Assert.Equal(0.5f, nullIntoResult.W);

            // Accessor returning null propagates null cleanly instead of throwing.
            proxy.ReturnNull = true;
            Assert.Null(OptimumApiBridge.GetLightRGBs(accessor, 1, 2, 3, buffer));
            Assert.Null(OptimumApiBridge.GetLightRGBs(accessor, pos, ref posBuffer));
            proxy.ReturnNull = false;

            OptimumApiBridge.SetLightRgbsHarmonyPatched(false);

            Vec4f restored = OptimumApiBridge.GetLightRGBs(accessor, 9, 10, 11, buffer);
            Assert.Same(buffer, restored);
            Assert.Equal((9, 10, 11), Assert.Single(fills));
            Assert.Equal(1f, restored.W);
        }
        finally
        {
            OptimumApiBridge.SetLightRgbsHarmonyPatched(false);
        }
    }

    public class LightAccessorProxy : DispatchProxy
    {
        public List<(int, int, int)> Calls { get; } = new();
        public List<BlockPos> PosCalls { get; } = new();
        public bool ReturnNull { get; set; }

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
                return ReturnNull ? null : new Vec4f(x / 255f, y / 255f, z / 255f, 0.5f);
            }

            if (targetMethod?.Name == nameof(IBlockAccessor.GetLightRGBs) && args?.Length == 1 && args[0] is BlockPos pos)
            {
                PosCalls.Add(pos);
                return ReturnNull ? null : new Vec4f(0f, 0f, 0f, 0.25f);
            }

            throw new NotSupportedException(targetMethod?.Name);
        }
    }
}
