using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Vintagestory.Common;

namespace Optimum;

internal static class OptimumHarmonyPatchState
{
    internal const int MaskWorldMapLight = 1;
    internal const int MaskAccessorLight = 2;
    internal const int MaskLoadLightHsv = 4;
    internal const int MaskAllLight = MaskWorldMapLight | MaskAccessorLight | MaskLoadLightHsv;

    internal const int MaskChunkIlluminatorSun = 1;
    internal const int MaskChunkIlluminatorBlock = 2;
    internal const int MaskAllChunkIlluminator = MaskChunkIlluminatorSun | MaskChunkIlluminatorBlock;

    private const int TargetWorldMapGetLight = 0;
    private const int TargetAccessorGetLightXyz = 1;
    private const int TargetAccessorGetLightPos = 2;
    private const int TargetLoadLightHsv = 3;
    private const int LightTargetCount = 4;

    private const int TargetSpreadSunInColumn = 0;
    private const int TargetSunlightFlood = 1;
    private const int TargetSunLightFloodNeighbors = 2;
    private const int TargetCollectLightValues = 3;
    private const int TargetRecalcBlockLight = 4;
    private const int TargetUpdateLightAt = 5;
    private const int ChunkIlluminatorTargetCount = 6;

    private static readonly object RefreshLock = new object();
    private static readonly byte[][] cachedLightPatchBytes = new byte[LightTargetCount][];

    private static int assemblyLoadHooked;
    private static int harmonySeen;
    private static int harmonyLoadEpoch;
    private static int failedHarmonyEpoch = -1;
    private static int sharedStateProbedEpoch = -1;
    private static int lightHarmonyPatchMask;
    private static int lightPatchBytesInitialized;

    private static MethodInfo[] lightTargetMethods;
    private static MethodInfo[] chunkIlluminatorTargetMethods;
    private static Dictionary<MethodBase, byte[]> harmonySharedState;

    internal static int LightHarmonyPatchMask => Volatile.Read(ref lightHarmonyPatchMask);

    internal static bool HasLightHarmonyPatches => Volatile.Read(ref lightHarmonyPatchMask) != 0;

    internal static void RefreshAll()
    {
        RefreshLightPatchState();
        ChunkIlluminator.OptimumRefreshHarmonyPatchState();
    }

    internal static void RefreshLightPatchState()
    {
        lock (RefreshLock)
        {
            EnsureHarmonyTrackingLocked();
            if (Volatile.Read(ref harmonySeen) == 0)
            {
                if (Volatile.Read(ref lightHarmonyPatchMask) != 0)
                {
                    PublishLightMaskLocked(0);
                }
                return;
            }

            int epoch = Volatile.Read(ref harmonyLoadEpoch);
            // Snapshot byte[] references BEFORE querying Harmony.GetPatchInfo so a concurrent
            // Patch/Unpatch between snapshot and query leaves a mismatch for the next frame.
            SnapshotLightPatchBytesLocked(epoch);
            int mask = QueryLightMaskWithErrorHandling(epoch);
            PublishLightMaskLocked(mask);
        }
    }

    internal static int RefreshChunkIlluminatorPatchState()
    {
        lock (RefreshLock)
        {
            EnsureHarmonyTrackingLocked();
            if (Volatile.Read(ref harmonySeen) == 0)
            {
                return 0;
            }

            int epoch = Volatile.Read(ref harmonyLoadEpoch);
            return QueryChunkIlluminatorMaskWithErrorHandling(epoch);
        }
    }

    internal static void SyncLightPatchStateIfChanged()
    {
        if (Volatile.Read(ref assemblyLoadHooked) == 0)
        {
            EnsureHarmonyTracking();
        }
        if (Volatile.Read(ref harmonySeen) == 0)
        {
            return;
        }

        int epoch = Volatile.Read(ref harmonyLoadEpoch);
        if (Volatile.Read(ref failedHarmonyEpoch) == epoch)
        {
            return;
        }

        Dictionary<MethodBase, byte[]> state = TryGetHarmonySharedState(epoch);
        if (state == null)
        {
            return;
        }

        MethodInfo[] methods = ResolveLightTargetMethods();
        bool changed = Volatile.Read(ref lightPatchBytesInitialized) == 0;
        if (!changed)
        {
            lock (state)
            {
                for (int i = 0; i < LightTargetCount; i++)
                {
                    MethodInfo method = methods[i];
                    byte[] current = null;
                    if (method != null)
                    {
                        state.TryGetValue(method, out current);
                    }
                    if (!ReferenceEquals(current, Volatile.Read(ref cachedLightPatchBytes[i])))
                    {
                        changed = true;
                        break;
                    }
                }
            }
        }
        if (!changed)
        {
            return;
        }

        lock (RefreshLock)
        {
            int currentEpoch = Volatile.Read(ref harmonyLoadEpoch);
            SnapshotLightPatchBytesLocked(currentEpoch);
            int mask = QueryLightMaskWithErrorHandling(currentEpoch);
            PublishLightMaskLocked(mask);
        }
    }

    private static void EnsureHarmonyTracking()
    {
        if (Volatile.Read(ref assemblyLoadHooked) != 0)
        {
            return;
        }
        lock (RefreshLock)
        {
            EnsureHarmonyTrackingLocked();
        }
    }

    private static void EnsureHarmonyTrackingLocked()
    {
        if (Volatile.Read(ref assemblyLoadHooked) != 0)
        {
            return;
        }
        AppDomain.CurrentDomain.AssemblyLoad += new AssemblyLoadEventHandler(OnAssemblyLoad);
        ScanLoadedAssembliesForHarmony();
        Volatile.Write(ref assemblyLoadHooked, 1);
    }

    private static void OnAssemblyLoad(object sender, AssemblyLoadEventArgs args)
    {
        Assembly loaded = args?.LoadedAssembly;
        if (loaded != null && string.Equals(loaded.GetName().Name, "0Harmony", StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref harmonyLoadEpoch);
            Volatile.Write(ref harmonySeen, 1);
        }
    }

    private static void ScanLoadedAssembliesForHarmony()
    {
        Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
        for (int i = 0; i < assemblies.Length; i++)
        {
            if (string.Equals(assemblies[i].GetName().Name, "0Harmony", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref harmonyLoadEpoch);
                Volatile.Write(ref harmonySeen, 1);
                return;
            }
        }
    }

    private static void PublishLightMaskLocked(int mask)
    {
        Volatile.Write(ref lightHarmonyPatchMask, mask);
        OptimumApiBridge.SetLightRgbsHarmonyPatched((mask & (MaskWorldMapLight | MaskAccessorLight)) != 0);
    }

    private static void SnapshotLightPatchBytesLocked(int epoch)
    {
        Dictionary<MethodBase, byte[]> state = TryGetHarmonySharedState(epoch);
        if (state == null)
        {
            return;
        }

        MethodInfo[] methods = ResolveLightTargetMethods();
        lock (state)
        {
            for (int i = 0; i < LightTargetCount; i++)
            {
                MethodInfo method = methods[i];
                byte[] current = null;
                if (method != null)
                {
                    state.TryGetValue(method, out current);
                }
                Volatile.Write(ref cachedLightPatchBytes[i], current);
            }
        }
        Volatile.Write(ref lightPatchBytesInitialized, 1);
    }

    private static Dictionary<MethodBase, byte[]> TryGetHarmonySharedState(int epoch)
    {
        Dictionary<MethodBase, byte[]> existing = Volatile.Read(ref harmonySharedState);
        if (existing != null)
        {
            return existing;
        }
        if (Volatile.Read(ref sharedStateProbedEpoch) == epoch)
        {
            return null;
        }

        lock (RefreshLock)
        {
            existing = Volatile.Read(ref harmonySharedState);
            if (existing != null || Volatile.Read(ref sharedStateProbedEpoch) == epoch)
            {
                return existing;
            }

            Dictionary<MethodBase, byte[]> resolved = null;
            try
            {
                resolved = ResolveHarmonySharedState();
            }
            catch (FileNotFoundException)
            {
                Volatile.Write(ref failedHarmonyEpoch, epoch);
            }
            catch (FileLoadException)
            {
                Volatile.Write(ref failedHarmonyEpoch, epoch);
            }
            catch (TypeLoadException)
            {
                Volatile.Write(ref failedHarmonyEpoch, epoch);
            }
            catch
            {
                resolved = null;
            }

            if (resolved != null)
            {
                Volatile.Write(ref harmonySharedState, resolved);
            }
            Volatile.Write(ref sharedStateProbedEpoch, epoch);
            return resolved;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Dictionary<MethodBase, byte[]> ResolveHarmonySharedState()
    {
        Type sharedStateType = typeof(Harmony).Assembly.GetType("HarmonyLib.HarmonySharedState");
        FieldInfo stateField = sharedStateType?.GetField("state", BindingFlags.Static | BindingFlags.NonPublic);
        return stateField?.GetValue(null) as Dictionary<MethodBase, byte[]>;
    }

    private static MethodInfo[] ResolveLightTargetMethods()
    {
        MethodInfo[] methods = Volatile.Read(ref lightTargetMethods);
        if (methods != null)
        {
            return methods;
        }

        methods = new MethodInfo[LightTargetCount];
        methods[TargetWorldMapGetLight] = typeof(WorldMap).GetMethod(
            nameof(WorldMap.GetLightRGBSVec4f),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
            null,
            new Type[3] { typeof(int), typeof(int), typeof(int) },
            null);
        methods[TargetAccessorGetLightXyz] = typeof(BlockAccessorBase).GetMethod(
            nameof(BlockAccessorBase.GetLightRGBs),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
            null,
            new Type[3] { typeof(int), typeof(int), typeof(int) },
            null);
        methods[TargetAccessorGetLightPos] = typeof(BlockAccessorBase).GetMethod(
            nameof(BlockAccessorBase.GetLightRGBs),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
            null,
            new Type[1] { typeof(BlockPos) },
            null);
        methods[TargetLoadLightHsv] = typeof(WorldMap).GetMethod(
            nameof(WorldMap.LoadLightHSVLevels),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
            null,
            new Type[3] { typeof(int), typeof(int), typeof(int) },
            null);
        Volatile.Write(ref lightTargetMethods, methods);
        return methods;
    }

    private static MethodInfo[] ResolveChunkIlluminatorTargetMethods()
    {
        MethodInfo[] methods = Volatile.Read(ref chunkIlluminatorTargetMethods);
        if (methods != null)
        {
            return methods;
        }

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        methods = new MethodInfo[ChunkIlluminatorTargetCount];
        methods[TargetSpreadSunInColumn] = typeof(ChunkIlluminator).GetMethod("SpreadSunLightInColumn", flags);
        methods[TargetSunlightFlood] = typeof(ChunkIlluminator).GetMethod("SunlightFlood", flags);
        methods[TargetSunLightFloodNeighbors] = typeof(ChunkIlluminator).GetMethod("SunLightFloodNeighbourChunks", flags);
        methods[TargetCollectLightValues] = typeof(ChunkIlluminator).GetMethod("CollectLightValuesForLightSource", flags);
        methods[TargetRecalcBlockLight] = typeof(ChunkIlluminator).GetMethod("RecalcBlockLightAtPos", flags);
        methods[TargetUpdateLightAt] = typeof(ChunkIlluminator).GetMethod("UpdateLightAt", flags);
        Volatile.Write(ref chunkIlluminatorTargetMethods, methods);
        return methods;
    }

    private static int QueryLightMaskWithErrorHandling(int epoch)
    {
        try
        {
            return QueryLightHarmonyPatchMask();
        }
        catch (FileNotFoundException)
        {
            Volatile.Write(ref failedHarmonyEpoch, epoch);
            return 0;
        }
        catch (FileLoadException)
        {
            Volatile.Write(ref failedHarmonyEpoch, epoch);
            return 0;
        }
        catch (TypeLoadException)
        {
            Volatile.Write(ref failedHarmonyEpoch, epoch);
            return 0;
        }
        catch
        {
            return MaskAllLight;
        }
    }

    private static int QueryChunkIlluminatorMaskWithErrorHandling(int epoch)
    {
        try
        {
            return QueryChunkIlluminatorPatchMask();
        }
        catch (FileNotFoundException)
        {
            Volatile.Write(ref failedHarmonyEpoch, epoch);
            return 0;
        }
        catch (FileLoadException)
        {
            Volatile.Write(ref failedHarmonyEpoch, epoch);
            return 0;
        }
        catch (TypeLoadException)
        {
            Volatile.Write(ref failedHarmonyEpoch, epoch);
            return 0;
        }
        catch
        {
            return MaskAllChunkIlluminator;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int QueryLightHarmonyPatchMask()
    {
        MethodInfo[] methods = ResolveLightTargetMethods();
        int mask = 0;
        if (HasAnyHarmonyPatch(methods[TargetWorldMapGetLight]))
        {
            mask |= MaskWorldMapLight;
        }
        if (HasAnyHarmonyPatch(methods[TargetAccessorGetLightXyz]) || HasAnyHarmonyPatch(methods[TargetAccessorGetLightPos]))
        {
            mask |= MaskAccessorLight;
        }
        if (HasAnyHarmonyPatch(methods[TargetLoadLightHsv]))
        {
            mask |= MaskLoadLightHsv;
        }
        return mask;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int QueryChunkIlluminatorPatchMask()
    {
        MethodInfo[] methods = ResolveChunkIlluminatorTargetMethods();
        int mask = 0;
        if (HasAnyHarmonyPatch(methods[TargetSpreadSunInColumn]) || HasAnyHarmonyPatch(methods[TargetSunlightFlood]) || HasAnyHarmonyPatch(methods[TargetSunLightFloodNeighbors]))
        {
            mask |= MaskChunkIlluminatorSun;
        }
        if (HasAnyHarmonyPatch(methods[TargetCollectLightValues]) || HasAnyHarmonyPatch(methods[TargetRecalcBlockLight]) || HasAnyHarmonyPatch(methods[TargetUpdateLightAt]))
        {
            mask |= MaskChunkIlluminatorBlock;
        }
        return mask;
    }

    private static bool HasAnyHarmonyPatch(MethodInfo method)
    {
        if (method == null)
        {
            return false;
        }
        Patches patchInfo = Harmony.GetPatchInfo(method);
        return patchInfo != null && (patchInfo.Prefixes.Count > 0 || patchInfo.Postfixes.Count > 0 || patchInfo.Transpilers.Count > 0 || patchInfo.Finalizers.Count > 0 || patchInfo.InnerPrefixes.Count > 0 || patchInfo.InnerPostfixes.Count > 0);
    }
}
