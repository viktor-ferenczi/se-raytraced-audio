using System;
using System.Collections.Generic;
using Sandbox.Game.Entities;
using Sandbox.ModAPI.Ingame;
using VRage.Game.Entity;
using VRageMath;

namespace ClientPlugin.Audio;

/// <summary>How a door's leaf leaves its doorway, in the block's own axes.</summary>
internal enum DoorMotion
{
    /// <summary>Along the block's X: sliding doors, gates, the airtight slide door.</summary>
    Sideways,

    /// <summary>Up the block's Y, the opening growing from the bottom: hangar doors.</summary>
    Upward,
}

/// <summary>
/// The doors around the listener as the engine's movable objects (SE-2875).
/// Each door is a box in its doorway: the doorway is the object's aperture,
/// the box is the part of the doorway the leaf still covers, shrinking with
/// the door's open ratio. The engine prices the paths through the doorway
/// by how much of it is covered, every tick, so a door muffles by how far
/// it is open and its motion costs no geometry rebuild.
///
/// A door's doorway is its block's X by Y face, thin across Z, the way the
/// game's doors face. Only doors whose grid is aligned with the acoustic
/// frame are objects (the engine's boxes are axis-aligned); the others stay
/// in the static geometry, a box while closed (<see cref="GeometryBuilder"/>).
/// </summary>
internal sealed class Doors
{
    /// <summary>The nearest doors that become objects; the engine's GPU kernel takes 64 objects.</summary>
    public const int MaxDoors = 64;

    /// <summary>The leaf's and the doorway's thickness (m).</summary>
    public const float Thickness = 0.2f;

    /// <summary>A door this open or more has no leaf in its doorway.</summary>
    private const float FullyOpen = 0.999f;

    /// <summary>Moves smaller than this (m) are not sent.</summary>
    private const float Tolerance = 0.01f;

    private sealed class Door
    {
        public uint Id;
        public BoundingBox Aperture;
        public BoundingBox Leaf;
        public bool Enabled;
    }

    private readonly Dictionary<MyDoorBase, Door> tracked = new();
    private readonly List<MyEntity> entities = new();
    private readonly List<(MyDoorBase door, double distance)> found = new();
    private readonly HashSet<MyDoorBase> wanted = new();
    private readonly List<MyDoorBase> gone = new();
    private readonly float[] min = new float[3];
    private readonly float[] max = new float[3];

    public int Count => tracked.Count;

    /// <summary>Is the grid's every axis along an axis of the frame (within about 0.8 degrees)?</summary>
    public static bool Aligned(MyCubeGrid grid, AcousticFrame frame)
    {
        var m = frame.Transform(grid.PositionComp.WorldMatrixRef);
        return Axis(m.Right) && Axis(m.Up) && Axis(m.Backward);

        static bool Axis(Vector3D v)
        {
            v.Normalize();
            return Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z))) > 0.9999;
        }
    }

    public static AcousticMaterial Material(MyCubeBlock door) =>
        door.BlockDefinition.Size.AbsMax() > 2 || door is MyAirtightDoorGeneric
            ? AcousticMaterial.HeavyDoor
            : AcousticMaterial.Door;

    public static DoorMotion Motion(MyCubeBlock door) =>
        door is MyAirtightHangarDoor ? DoorMotion.Upward : DoorMotion.Sideways;

    /// <summary>
    /// The doorway and the leaf in it, in frame coordinates (game axes),
    /// for a door block of half extents <paramref name="half"/> placed by
    /// <paramref name="blockToFrame"/>. The leaf of an open door covers the
    /// doorway's closed part: sideways the leaf keeps the +X end, upward
    /// the top. False if the block is not aligned with the frame.
    /// </summary>
    public static bool Boxes(
        Vector3 half,
        DoorMotion motion,
        float openRatio,
        in MatrixD blockToFrame,
        out BoundingBox aperture,
        out BoundingBox leaf
    )
    {
        aperture = leaf = default;
        var m = (Matrix)blockToFrame;
        if (!Axis(m.Right) || !Axis(m.Up) || !Axis(m.Backward))
            return false;
        var r = MathHelper.Clamp(openRatio, 0f, 1f);
        var lo = new Vector3(-half.X, -half.Y, -Thickness / 2);
        var hi = new Vector3(half.X, half.Y, Thickness / 2);
        var leafLo = lo;
        if (motion == DoorMotion.Upward)
            leafLo.Y += 2 * half.Y * r;
        else
            leafLo.X += 2 * half.X * r;
        aperture = Placed(lo, hi, m);
        leaf = Placed(leafLo, hi, m);
        return true;

        static bool Axis(Vector3 v)
        {
            v.Normalize();
            return Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z))) > 0.9999f;
        }
    }

    /// <summary>A box of the block's axes in frame axes: both corners transformed, ordered.</summary>
    private static BoundingBox Placed(Vector3 lo, Vector3 hi, Matrix m)
    {
        var a = Vector3.Transform(lo, m);
        var b = Vector3.Transform(hi, m);
        return new BoundingBox(Vector3.Min(a, b), Vector3.Max(a, b));
    }

    /// <summary>Game (y up) to engine (z up) corners of a box.</summary>
    public static void ToEngine(BoundingBox box, float[] min, float[] max)
    {
        min[0] = box.Min.X;
        min[1] = -box.Max.Z;
        min[2] = box.Min.Y;
        max[0] = box.Max.X;
        max[1] = -box.Min.Z;
        max[2] = box.Max.Y;
    }

    /// <summary>Picks the doors the engine tracks: the nearest within the radius on aligned grids.</summary>
    public void Collect(IntPtr ctx, AcousticFrame frame, Vector3D listener, float radius)
    {
        var sphere = new BoundingSphereD(listener, radius);
        entities.Clear();
        MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, entities);
        found.Clear();
        foreach (var e in entities)
        {
            if (e is not MyCubeGrid grid || !GeometryBuilder.Include(grid) || !Aligned(grid, frame))
                continue;
            foreach (var door in grid.GetFatBlocks<MyDoorBase>())
            {
                var at = Vector3D.Transform(
                    door.PositionComp.LocalMatrixRef.Translation,
                    grid.PositionComp.WorldMatrixRef
                );
                var d = Vector3D.Distance(at, listener);
                if (d <= radius && !door.Closed)
                    found.Add((door, d));
            }
        }
        found.Sort((a, b) => a.distance.CompareTo(b.distance));

        wanted.Clear();
        for (var i = 0; i < found.Count && i < MaxDoors; i++)
            wanted.Add(found[i].door);
        gone.Clear();
        foreach (var door in tracked.Keys)
            if (!wanted.Contains(door))
                gone.Add(door);
        foreach (var door in gone)
            Remove(ctx, door);
        foreach (var door in wanted)
        {
            if (tracked.ContainsKey(door) || !Place(door, frame, out var aperture, out var leaf))
                continue;
            ToEngine(leaf, min, max);
            var id = Native.ra_object_add(ctx, min, max, (uint)Material(door));
            if (id == uint.MaxValue)
                continue;
            ToEngine(aperture, min, max);
            Native.ra_object_aperture(ctx, id, min, max);
            tracked[door] = new Door
            {
                Id = id,
                Aperture = aperture,
                Leaf = leaf,
                Enabled = true,
            };
        }
        Update(ctx, frame);
    }

    /// <summary>Every frame: the leaves as the doors are now, sent where they moved.</summary>
    public void Update(IntPtr ctx, AcousticFrame frame)
    {
        gone.Clear();
        foreach (var kv in tracked)
        {
            var (block, door) = (kv.Key, kv.Value);
            if (block.Closed)
            {
                gone.Add(block);
                continue;
            }
            // A grid turned off the frame's axes: the next Collect drops it
            if (!Place(block, frame, out var aperture, out var leaf))
                continue;
            if (Moved(aperture, door.Aperture))
            {
                door.Aperture = aperture;
                ToEngine(aperture, min, max);
                Native.ra_object_aperture(ctx, door.Id, min, max);
            }
            var enabled = ((IMyDoor)block).OpenRatio < FullyOpen;
            if (enabled && Moved(leaf, door.Leaf))
            {
                door.Leaf = leaf;
                ToEngine(leaf, min, max);
                Native.ra_object_set(ctx, door.Id, min, max);
            }
            if (enabled != door.Enabled)
            {
                door.Enabled = enabled;
                Native.ra_object_enabled(ctx, door.Id, enabled ? 1u : 0u);
            }
        }
        foreach (var block in gone)
            Remove(ctx, block);
    }

    private void Remove(IntPtr ctx, MyDoorBase block)
    {
        if (tracked.TryGetValue(block, out var door))
            Native.ra_object_remove(ctx, door.Id);
        tracked.Remove(block);
    }

    private static bool Place(
        MyDoorBase door,
        AcousticFrame frame,
        out BoundingBox aperture,
        out BoundingBox leaf
    )
    {
        // The block's local matrix, not its world matrix: a door at rest stops updating that
        var toFrame = frame.Transform(
            (MatrixD)door.PositionComp.LocalMatrixRef * door.CubeGrid.PositionComp.WorldMatrixRef
        );
        var half = (Vector3)door.BlockDefinition.Size * door.CubeGrid.GridSize / 2;
        return Boxes(
            half,
            Motion(door),
            ((IMyDoor)door).OpenRatio,
            toFrame,
            out aperture,
            out leaf
        );
    }

    private static bool Moved(BoundingBox a, BoundingBox b) =>
        Vector3.DistanceSquared(a.Min, b.Min) > Tolerance * Tolerance
        || Vector3.DistanceSquared(a.Max, b.Max) > Tolerance * Tolerance;
}
