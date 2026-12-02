#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vintagestory.API.Common;

namespace Vintagestory.API.Config;

/// <summary>
/// Scoped thread-local O(1) candidate deduplication for <c>InventoryCraftingGrid.FindMatchingRecipe</c>.
/// Preserves the vanilla <c>ListExtensions.AddIfNotPresent&lt;GridRecipe&gt;</c> IL call site for
/// Harmony transpilers (such as Handbook Optimizer) while avoiding O(N^2) linear scans when no
/// external transpiler replaces that call.
/// </summary>
public static class OptimumCraftingGridDedup
{
    private const int MaxPooledStatesPerThread = 4;
    private const int MaxRetainedSetCapacity = 8192;

    private sealed class ScopeState
    {
        public ScopeState? Previous;
        public ScopeState? PoolNext;
        public List<GridRecipe>? TargetList;
        public HashSet<GridRecipe>? ActiveSeen;
        public HashSet<GridRecipe>? PooledSeen;
    }

    [ThreadStatic]
    private static ScopeState? currentScope;

    [ThreadStatic]
    private static ScopeState? poolHead;

    [ThreadStatic]
    private static int poolCount;

    public static object Begin(List<GridRecipe> list)
    {
        if (list == null)
        {
            throw new ArgumentNullException(nameof(list));
        }

        ScopeState? state = poolHead;
        if (state != null)
        {
            poolHead = state.PoolNext;
            state.PoolNext = null;
            poolCount--;
        }
        else
        {
            state = new ScopeState();
        }

        state.Previous = currentScope;
        state.TargetList = list;
        state.ActiveSeen = null;
        currentScope = state;
        return state;
    }

    public static void End(object? scopeToken)
    {
        if (scopeToken is not ScopeState state)
        {
            return;
        }

        if (ReferenceEquals(currentScope, state))
        {
            currentScope = state.Previous;
        }
        else
        {
            ScopeState? cursor = currentScope;
            ScopeState? prevLink = null;
            while (cursor != null && !ReferenceEquals(cursor, state))
            {
                prevLink = cursor;
                cursor = cursor.Previous;
            }
            if (cursor == null)
            {
                return;
            }
            if (prevLink == null)
            {
                currentScope = state.Previous;
            }
            else
            {
                prevLink.Previous = state.Previous;
            }
        }

        state.Previous = null;
        state.TargetList = null;

        HashSet<GridRecipe>? activeSeen = state.ActiveSeen;
        if (activeSeen != null)
        {
            state.ActiveSeen = null;
            if (activeSeen.EnsureCapacity(0) > MaxRetainedSetCapacity)
            {
                state.PooledSeen = null;
            }
            else
            {
                activeSeen.Clear();
            }
        }

        if (poolCount < MaxPooledStatesPerThread)
        {
            state.PoolNext = poolHead;
            poolHead = state;
            poolCount++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryAdd<T>(List<T> list, T item)
    {
        if (typeof(T) != typeof(GridRecipe))
        {
            return false;
        }

        ScopeState? state = currentScope;
        if (state == null)
        {
            return false;
        }

        return TryAddActive(state, list, item);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryAddActive(ScopeState state, object? list, object? item)
    {
        if (!ReferenceEquals(state.TargetList, list))
        {
            return false;
        }

        if (item == null || item.GetType() != typeof(GridRecipe))
        {
            state.TargetList = null;
            return false;
        }

        GridRecipe recipe = Unsafe.As<GridRecipe>(item);
        HashSet<GridRecipe>? seen = state.ActiveSeen;
        if (seen == null)
        {
            return TryAddFirst(state, recipe);
        }

        if (seen.Add(recipe))
        {
            state.TargetList!.Add(recipe);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TryAddFirst(ScopeState state, GridRecipe recipe)
    {
        List<GridRecipe> targetList = state.TargetList!;
        HashSet<GridRecipe>? seen = state.PooledSeen;
        if (seen == null)
        {
            seen = new HashSet<GridRecipe>(ReferenceEqualityComparer.Instance);
            state.PooledSeen = seen;
        }

        int existingCount = targetList.Count;
        for (int i = 0; i < existingCount; i++)
        {
            GridRecipe existing = targetList[i];
            if (existing == null || existing.GetType() != typeof(GridRecipe))
            {
                seen.Clear();
                state.TargetList = null;
                return false;
            }
            seen.Add(existing);
        }

        state.ActiveSeen = seen;
        if (seen.Add(recipe))
        {
            targetList.Add(recipe);
        }

        return true;
    }
}
