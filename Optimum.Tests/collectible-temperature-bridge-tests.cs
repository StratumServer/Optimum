#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Optimum.Patcher;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// CollectibleObject.GetTemperature(IWorldAccessor, ItemStack) built a closure and two delegates on every call to
/// walk the item's behaviors. The shipped API calls OptimumApiBridge.CollectibleGetTemperature instead, which must
/// return the same temperature, call the same behaviors in the same order and write the same attributes.
/// </summary>
public sealed class CollectibleTemperatureBridgeTests
{
    private static readonly EnumHandling[] Handlings = Enum.GetValues<EnumHandling>();

    [Fact]
    public void ApiPatcher_RewritesOnlyTheTwoParameterGetTemperatureToTheBridge()
    {
        string vanillaApi = PatchReader.FindRepositoryFile(".vanilla/win-x64/vintagestory/VintagestoryAPI.dll");
        using var module = AssemblyDefinition.ReadAssembly(vanillaApi).MainModule;
        MethodReference bridge = module.ImportReference(
            typeof(OptimumApiBridge).GetMethod(
                nameof(OptimumApiBridge.CollectibleGetTemperature),
                [typeof(CollectibleObject), typeof(IWorldAccessor), typeof(ItemStack)])!);

        TypeDefinition collectible = module.GetType("Vintagestory.API.Common.CollectibleObject");
        MethodDefinition threeParameter = collectible.Methods.Single(m => m.Name == "GetTemperature" && m.Parameters.Count == 3);
        string[] threeParameterBefore = threeParameter.Body.Instructions.Select(i => i.ToString()).ToArray();

        Assert.Equal(1, ApiPatcher.PatchCollectibleGetTemperature(module, bridge));
        Assert.Equal(1, ApiPatcher.PatchCollectibleGetTemperature(module, bridge));

        MethodDefinition getTemperature = collectible.Methods.Single(m => m.Name == "GetTemperature" && m.Parameters.Count == 2);
        Assert.Collection(
            getTemperature.Body.Instructions,
            ins => Assert.Equal(OpCodes.Ldarg_0, ins.OpCode),
            ins => Assert.Equal(OpCodes.Ldarg_1, ins.OpCode),
            ins => Assert.Equal(OpCodes.Ldarg_2, ins.OpCode),
            ins =>
            {
                Assert.Equal(OpCodes.Call, ins.OpCode);
                Assert.Equal(bridge.FullName, ((MethodReference)ins.Operand).FullName);
            },
            ins => Assert.Equal(OpCodes.Ret, ins.OpCode));
        Assert.Equal(threeParameterBefore, threeParameter.Body.Instructions.Select(i => i.ToString()).ToArray());
    }

    [Fact]
    public void Bridge_MatchesVanillaForEveryHandlingCombinationAndStackState()
    {
        int cases = 0;
        foreach (StackCase stackCase in StackCases())
        {
            foreach ((EnumHandling[] get, EnumHandling[] after) in BehaviorCombinations())
            {
                (float expected, List<string> expectedLog, string expectedAttributes) = Run(stackCase, get, after, useBridge: false);
                (float actual, List<string> actualLog, string actualAttributes) = Run(stackCase, get, after, useBridge: true);
                string label = $"{stackCase.Name} get=[{string.Join(",", get)}] after=[{string.Join(",", after)}]";
                Assert.True(BitConverter.SingleToInt32Bits(expected) == BitConverter.SingleToInt32Bits(actual), $"{label}: {expected} vs {actual}");
                Assert.True(expectedLog.SequenceEqual(actualLog), $"{label}: [{string.Join(" ", expectedLog)}] vs [{string.Join(" ", actualLog)}]");
                Assert.True(expectedAttributes == actualAttributes, $"{label}: {expectedAttributes} vs {actualAttributes}");
                cases++;
            }
        }

        // 9 stack states, 1 + 16 + 256 behavior combinations.
        Assert.Equal(9 * 273, cases);
    }

    [Fact]
    public void ForkApi_GetTemperatureCallsTheBridge()
    {
        using var module = AssemblyDefinition.ReadAssembly(typeof(CollectibleObject).Assembly.Location).MainModule;
        MethodDefinition getTemperature = module.GetType("Vintagestory.API.Common.CollectibleObject").Methods
            .Single(m => m.Name == "GetTemperature" && m.Parameters.Count == 2);
        Assert.Contains(getTemperature.Body.Instructions, ins =>
            ins.OpCode == OpCodes.Call && ins.Operand is MethodReference called &&
            called.DeclaringType.FullName == "Vintagestory.API.Config.OptimumApiBridge" &&
            called.Name == nameof(OptimumApiBridge.CollectibleGetTemperature));
        Assert.DoesNotContain(getTemperature.Body.Instructions, ins => ins.OpCode == OpCodes.Newobj);
    }

    [Fact]
    public void TreeGetDecimal_MatchesGetDecimalForEveryStorageAndOverride()
    {
        var plain = new TreeAttribute();
        plain.SetFloat("f", 1100.25f);
        plain.SetDouble("d", 987.123456789);
        plain.SetInt("i", 42);
        plain.SetLong("l", 1L << 40);
        plain.SetString("s", "12.5");
        plain.SetBool("b", true);
        plain["fo"] = new OverridingFloat(7f);

        var overriding = new OverridingTree();
        overriding.SetFloat("f", 1100.25f);
        overriding.SetDouble("d", 3.5);

        foreach (ITreeAttribute tree in new ITreeAttribute[] { plain, overriding })
        {
            foreach (string key in new[] { "f", "d", "i", "l", "s", "b", "fo", "missing" })
            {
                double expected = tree.GetDecimal(key, -2.5);
                double actual = OptimumApiBridge.TreeGetDecimal(tree, key, -2.5);
                Assert.True(BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual), $"{tree.GetType().Name}[{key}]: {expected} vs {actual}");
            }
        }

        // The overrides are what the exact type checks protect.
        // In VS 1.23+, vanilla TreeAttribute.GetDecimal reads FloatAttribute.value directly without virtual GetValue().
        Assert.Equal(-1, OptimumApiBridge.TreeGetDecimal(overriding, "f", 0));
        Assert.Equal(7, OptimumApiBridge.TreeGetDecimal(plain, "fo", 0));
    }

    [Fact]
    public void TreeGetDecimal_ReadsFloatAndDoubleWithoutAllocating()
    {
        var tree = new TreeAttribute();
        tree.SetFloat("temperature", 1100f);
        tree.SetDouble("temperatureLastUpdate", 1000.0);
        double sum = OptimumApiBridge.TreeGetDecimal(tree, "temperature", 0) + OptimumApiBridge.TreeGetDecimal(tree, "temperatureLastUpdate", 0);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            sum += OptimumApiBridge.TreeGetDecimal(tree, "temperature", 0);
            sum += OptimumApiBridge.TreeGetDecimal(tree, "temperatureLastUpdate", 0);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(1001 * 2100.0, sum);
    }

    private sealed class OverridingTree : TreeAttribute
    {
        public override double GetDecimal(string key, double defaultValue = 0) => -1;
    }

    private sealed class OverridingFloat(float value) : FloatAttribute(value)
    {
        public override object GetValue() => value * 2;
    }

    private sealed record StackCase(string Name, bool NullStack, bool WithTemperature, float Temperature, double LastUpdate, bool TimeFrozen, bool AsDouble);

    private const double Now = 1000.0;

    private static IEnumerable<StackCase> StackCases()
    {
        yield return new("null stack", true, false, 0f, 0, false, false);
        yield return new("no temperature", false, false, 0f, 0, false, false);
        yield return new("frozen calendar", false, true, 1100f, Now, false, false);
        yield return new("just under 1/150 h", false, true, 1100f, Now - 1 / 150f + 1e-6, false, false);
        yield return new("just over 1/150 h", false, true, 1100f, Now - 1 / 150f - 1e-6, false, false);
        yield return new("an hour later", false, true, 1100f, Now - 1.0, false, false);
        yield return new("time frozen flag", false, true, 1100f, Now - 1.0, true, false);
        yield return new("zero degrees", false, true, 0f, Now - 1.0, false, false);
        yield return new("stored as double", false, true, 950f, Now - 0.5, false, true);
    }

    private static IEnumerable<(EnumHandling[] Get, EnumHandling[] After)> BehaviorCombinations()
    {
        yield return ([], []);
        foreach (EnumHandling g in Handlings)
        {
            foreach (EnumHandling a in Handlings)
            {
                yield return ([g], [a]);
            }
        }

        foreach (EnumHandling g1 in Handlings)
        foreach (EnumHandling g2 in Handlings)
        foreach (EnumHandling a1 in Handlings)
        foreach (EnumHandling a2 in Handlings)
        {
            yield return ([g1, g2], [a1, a2]);
        }
    }

    private static (float Result, List<string> Log, string Attributes) Run(StackCase stackCase, EnumHandling[] get, EnumHandling[] after, bool useBridge)
    {
        var item = new Item();
        var log = new List<string>();
        item.CollectibleBehaviors = get.Select((handling, i) =>
            (CollectibleBehavior)new RecordingBehavior(item, ((char)('a' + i)).ToString(), handling, 500f + 100f * i, after[i], log)).ToArray();

        ItemStack? stack = null;
        if (!stackCase.NullStack)
        {
            stack = new ItemStack(item);
            if (stackCase.WithTemperature)
            {
                var tree = new TreeAttribute();
                if (stackCase.AsDouble)
                {
                    tree.SetDouble("temperature", stackCase.Temperature);
                }
                else
                {
                    tree.SetFloat("temperature", stackCase.Temperature);
                }

                tree.SetDouble("temperatureLastUpdate", stackCase.LastUpdate);
                stack.Attributes["temperature"] = tree;
            }

            if (stackCase.TimeFrozen)
            {
                stack.Attributes.SetBool("timeFrozen", true);
            }
        }

        IWorldAccessor world = World(Now);
        float result = useBridge
            ? OptimumApiBridge.CollectibleGetTemperature(item, world, stack!)
            : VanillaGetTemperature(item, world, stack!);
        string attributes = stack?.Attributes?["temperature"] is ITreeAttribute t
            ? $"{t.GetDecimal("temperature"):R}@{t.GetDecimal("temperatureLastUpdate"):R}"
            : "none";
        return (result, log, attributes);
    }

    private static IWorldAccessor World(double totalHours)
    {
        IGameCalendar calendar = HighImpactBugFixRegressionTests.StubProxy<IGameCalendar>.Create((method, _) =>
            method.Name == "get_TotalHours" ? totalHours : null!);
        return HighImpactBugFixRegressionTests.StubProxy<IWorldAccessor>.Create((method, _) =>
            method.Name == "get_Calendar" ? calendar : null!);
    }

    // Verbatim copy of vanilla 1.22.7 CollectibleObject.GetTemperature(IWorldAccessor, ItemStack) and
    // WalkBehaviors, delegates included.
    private static float VanillaGetTemperature(CollectibleObject collectible, IWorldAccessor world, ItemStack itemstack)
    {
        float outTemp = GlobalConstants.CollectibleDefaultTemperature;

        WalkBehaviors(collectible,
            (CollectibleBehavior bh, ref EnumHandling handling) => {
                float temp = bh.GetTemperature(world, itemstack, ref handling);
                if (handling != EnumHandling.PassThrough)
                {
                    outTemp = temp;
                }
            },
            () => {
                if (itemstack?.Attributes?["temperature"] is not ITreeAttribute)
                {
                    outTemp = GlobalConstants.CollectibleDefaultTemperature;
                    return;
                }

                ITreeAttribute attr = (ITreeAttribute)itemstack.Attributes["temperature"];

                double nowHours = world.Calendar.TotalHours;
                double lastUpdateHours = attr.GetDecimal("temperatureLastUpdate");

                double hourDiff = nowHours - lastUpdateHours;
                outTemp = (float)attr.GetDecimal("temperature", GlobalConstants.CollectibleDefaultTemperature);

                if (itemstack.Attributes.GetBool("timeFrozen")) return;

                if (hourDiff >= 1 / 150f && outTemp > 0f)
                {
                    float velocity = attr.GetFloat("cooldownSpeed", 120) * Math.Max(1, outTemp / 200);
                    outTemp = Math.Max(0, outTemp - Math.Max(0, (float)(nowHours - lastUpdateHours) * velocity));
                    attr.SetFloat("temperature", outTemp);
                    attr.SetDouble("temperatureLastUpdate", nowHours);
                }
            }
        );

        WalkBehaviors(collectible,
            (CollectibleBehavior bh, ref EnumHandling handling) => {
                bh.AfterGetTemperature(world, itemstack, outTemp, ref handling);
            },
            () => { }
        );

        return outTemp;
    }

    private static void WalkBehaviors(CollectibleObject collectible, CollectibleBehaviorDelegate onBehavior, Action defaultAction)
    {
        bool executeDefault = true;
        foreach (CollectibleBehavior behavior in collectible.CollectibleBehaviors)
        {
            EnumHandling handling = EnumHandling.PassThrough;
            onBehavior(behavior, ref handling);

            if (handling == EnumHandling.PreventSubsequent) return;
            if (handling == EnumHandling.PreventDefault) executeDefault = false;
        }

        if (executeDefault) defaultAction();
    }

    private sealed class RecordingBehavior(CollectibleObject collectible, string name, EnumHandling getHandling, float getResult, EnumHandling afterHandling, List<string> log)
        : CollectibleBehavior(collectible)
    {
        public override float GetTemperature(IWorldAccessor world, ItemStack itemstack, ref EnumHandling handling)
        {
            log.Add(name + ".get");
            handling = getHandling;
            return getResult;
        }

        public override void AfterGetTemperature(IWorldAccessor world, ItemStack itemstack, float temperature, ref EnumHandling handling)
        {
            log.Add($"{name}.after:{temperature:R}");
            handling = afterHandling;
        }
    }
}
