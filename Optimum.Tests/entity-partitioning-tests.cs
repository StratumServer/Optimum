using System;
using System.IO;
using Xunit;

namespace Optimum.Tests;

public sealed class EntityPartitioningTests
{
    [Fact]
    public void EntityPartitioningPatch_ReusesChunksAndLists()
    {
        string patchPath = PatchReader.FindRepositoryFile(
            "patches/VSEssentials/Systems/EntityPartitioning.cs.patch");
        Assert.True(File.Exists(patchPath), "EntityPartitioning.cs.patch must exist");
        string patched = PatchReader.ReadPatchedContent(patchPath);

        // Verify EntityPartitionChunk Clear method
        Assert.Contains("internal void Clear()", patched);
        Assert.Contains("list.Capacity > 64", patched);
        Assert.Contains("list.Clear();", patched);

        // Verify chunk pooling
        Assert.Contains("private Stack<EntityPartitionChunk> chunkPool;", patched);
        Assert.Contains("pool.Push(partition);", patched);
        Assert.Contains("partition = pool.Count > 0 ? pool.Pop() : new EntityPartitionChunk();", patched);

        // Verify PartitionSingleEntity and non-destructive RePartitionPlayer
        Assert.Contains("private void PartitionSingleEntity(Entity entity)", patched);
        Assert.Contains("PartitionSingleEntity(entity);", patched);
        Assert.DoesNotContain("PartitionEntities(new Entity[] { entity });", patched);
    }

    [Fact]
    public void EntityPartitioningPatch_EliminatesClosureAllocationsInNearestEntityQueries()
    {
        string patchPath = PatchReader.FindRepositoryFile(
            "patches/VSEssentials/Systems/EntityPartitioning.cs.patch");
        Assert.True(File.Exists(patchPath), "EntityPartitioning.cs.patch must exist");
        string patched = PatchReader.ReadPatchedContent(patchPath);

        // Verify FindNearestEntityInternal implementation
        Assert.Contains("private Entity FindNearestEntityInternal(Vec3d position, double radius, ActionConsumable<Entity> matches, bool requireInteractable, EnumEntitySearchType searchType)", patched);
        Assert.Contains("return FindNearestEntityInternal(position, radius, matches, true, EnumEntitySearchType.Creatures);", patched);
        Assert.Contains("return FindNearestEntityInternal(position, radius, matches, false, searchType);", patched);

        // Verify that closure lambdas are eliminated in GetNearestInteractableEntity and GetNearestEntity
        Assert.DoesNotContain("(e) => e.IsInteractable", patched);
        Assert.DoesNotContain("(e) => matches(e) && e.IsInteractable", patched);
        Assert.DoesNotContain("WalkEntities(position.X, position.Y, position.Z, radius, (e) =>", patched);

        // Verify zero-allocation loop and distance-first pruning before virtual IsInteractable/matches checks
        Assert.Contains("double distSq = dx * dx + dy * dy + dz * dz;", patched);
        Assert.Contains("if (distSq < nearestDistanceSq && (!requireInteractable || entity.IsInteractable) && (matches == null || matches(entity)))", patched);
    }
}
