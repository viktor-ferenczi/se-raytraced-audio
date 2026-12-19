using System;
using System.Collections.Generic;
using System.Linq;
using Sandbox.Game.Entities;
using Sandbox.ModAPI.Ingame;
using VRage.Game.Entity;
using VRageMath;

namespace ClientPlugin.Audio;

/// <summary>How a door's leaves leave its doorway, in the block's own axes.</summary>
internal enum DoorMotion
{
    /// <summary>Two leaves parting along the block's X, the gap in the middle: sliding doors, gates, the airtight slide door.</summary>
    Sideways,

    /// <summary>One leaf up the block's Y, the opening growing from the bottom: hangar doors.</summary>
    Upward,
}

/// <summary>
/// The doors around the listener as the engine's movable objects (SE-2875).
/// Each leaf of a door is a box in its part of the doorway: that part is the
/// object's aperture, the box is what the leaf still covers of it, shrinking
/// with the door's open ratio. The engine prices the paths through the
/// doorway by how much of it is covered and where, every tick, so a door
/// muffles by how far it is open and its motion costs no geometry rebuild.
///
/// A door's doorway is its block's X by Y face, thin across Z, the way the
/// game's doors face. Only doors whose grid is aligned with the acoustic
/// frame are objects (the engine's boxes are axis-aligned); the others stay
/// in the static geometry, a box while closed (<see cref="GeometryBuilder"/>).
/// </summary>
internal sealed class Doors
{
    /// <summary>Objects for the nearest doors, at most this many leaves; the engine's GPU kernel takes 64 objects.</summary>
    public const int MaxLeaves = 64;

    /// <summary>The leaves' and the doorway's thickness (m).</summary>
    public const float Thickness = 0.2f;

    /// <summary>A door this open or more has no leaf in its doorway.</summary>
    private const float FullyOpen = 0.999f;

    /// <summary>Moves smaller than this (m) are not sent.</summary>
    private const float Tolerance = 0.01f;

    private sealed class Leaf
    {
        public uint Id;
        public BoundingBox Aperture;
        public BoundingBox Box;
    }

    private sealed class Door
    {
        public Leaf[] Leaves;
        public bool Enabled;
    }

    private readonly Dictionary<MyDoorBase, Door> tracked = new();
    private readonly List<MyEntity> entities = new();
    private readonly List<(MyDoorBase door, double distance)> found = new();
    private readonly HashSet<MyDoorBase> wanted = new();
    private readonly List<MyDoorBase> gone = new();
    private readonly BoundingBox[] apertures = new BoundingBox[2];
    private readonly BoundingBox[] boxes = new BoundingBox[2];
    private readonly float[] min = new float[3];
    private readonly float[] max = new float[3];

    public int Count => tracked.Count;

    /// <summary>Is the grid's every axis along an axis of the frame (within about 0.8 degrees)?</summary>
    public static bool Aligned(MyCubeGrid grid, AcousticFrame frame)
    {
        var m = frame.Transform(grid.PositionComp.WorldMatrixRef);
        return Axis(m.Right) && Axis(m.Up) && Axis(m.Backward);
    }

    private static bool Axis(Vector3D v)
    {
        v.Normalize();
        return Math.Max(Math.Abs(v.X), Math.Max(Math.Abs(v.Y), Math.Abs(v.Z))) > 0.9999;
    }

    public static AcousticMaterial Material(MyCubeBlock door) =>
        door.BlockDefinition.Size.AbsMax() > 2 || door is MyAirtightDoorGeneric
            ? AcousticMaterial.HeavyDoor
            : AcousticMaterial.Door;

    public static DoorMotion Motion(MyCubeBlock door) =>
        door is MyAirtightHangarDoor ? DoorMotion.Upward : DoorMotion.Sideways;

    public static int LeafCount(DoorMotion motion) => motion == DoorMotion.Sideways ? 2 : 1;

    /// <summary>
    /// The door's leaves in frame coordinates (game axes), for a door block
    /// of half extents <paramref name="half"/> placed by
    /// <paramref name="blockToFrame"/>: per leaf its part of the doorway into
    /// <paramref name="apertures"/> and the box it covers of it into
    /// <paramref name="leaves"/>. Sideways the doorway's halves each keep
    /// their outer end covered, the gap opening in the middle; upward the
    /// whole doorway keeps its top. Returns the number of leaves, 0 if the
    /// block is not aligned with the frame.
    /// </summary>
    public static int Boxes(
        Vector3 half,
        DoorMotion motion,
        float openRatio,
        in MatrixD blockToFrame,
        BoundingBox[] apertures,
        BoundingBox[] leaves
    )
    {
        if (!Axis(blockToFrame.Right) || !Axis(blockToFrame.Up) || !Axis(blockToFrame.Backward))
            return 0;
        var m = (Matrix)blockToFrame;
        var r = MathHelper.Clamp(openRatio, 0f, 1f);
        var lo = new Vector3(-half.X, -half.Y, -Thickness / 2);
        var hi = new Vector3(half.X, half.Y, Thickness / 2);
        if (motion == DoorMotion.Upward)
        {
            apertures[0] = Placed(lo, hi, m);
            leaves[0] = Placed(new Vector3(lo.X, lo.Y + 2 * half.Y * r, lo.Z), hi, m);
            return 1;
        }
        var middle = new Vector3(0, hi.Y, hi.Z);
        apertures[0] = Placed(lo, middle, m);
        leaves[0] = Placed(lo, new Vector3(-half.X * r, hi.Y, hi.Z), m);
        apertures[1] = Placed(new Vector3(0, lo.Y, lo.Z), hi, m);
        leaves[1] = Placed(new Vector3(half.X * r, lo.Y, lo.Z), hi, m);
        return 2;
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
                // a parachute hatch is a MyDoorBase too, but no IMyDoor
                if (door is not IMyDoor)
                    continue;
                var at = Vector3D.Transform(Center(door), grid.PositionComp.WorldMatrixRef);
                var d = Vector3D.Distance(at, listener);
                if (d <= radius && !door.Closed)
                    found.Add((door, d));
            }
        }
        found.Sort((a, b) => a.distance.CompareTo(b.distance));

        wanted.Clear();
        var leafCount = 0;
        foreach (var (door, _) in found)
        {
            leafCount += LeafCount(Motion(door));
            if (leafCount > MaxLeaves)
                break;
            wanted.Add(door);
        }
        gone.Clear();
        foreach (var door in tracked.Keys)
            if (!wanted.Contains(door))
                gone.Add(door);
        foreach (var door in gone)
            Remove(ctx, door);
        foreach (var door in wanted)
        {
            if (tracked.ContainsKey(door))
                continue;
            var n = Place(door, frame);
            if (n == 0)
                continue;
            var added = new Door { Leaves = new Leaf[n], Enabled = true };
            for (var i = 0; i < n; i++)
            {
                ToEngine(boxes[i], min, max);
                var id = Native.ra_object_add(ctx, min, max, (uint)Material(door));
                ToEngine(apertures[i], min, max);
                Native.ra_object_aperture(ctx, id, min, max);
                added.Leaves[i] = new Leaf
                {
                    Id = id,
                    Aperture = apertures[i],
                    Box = boxes[i],
                };
            }
            tracked[door] = added;
            if (Session.LogStats)
                Diagnostics.Log(
                    $"door {door.BlockDefinition.Id} open {((IMyDoor)door).OpenRatio:0.00}: "
                        + string.Join(
                            ", ",
                            added.Leaves.Select(l => $"doorway {l.Aperture} leaf {l.Box}")
                        )
                );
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
            if (Place(block, frame) != door.Leaves.Length)
                continue;
            var enabled = ((IMyDoor)block).OpenRatio < FullyOpen;
            for (var i = 0; i < door.Leaves.Length; i++)
            {
                var leaf = door.Leaves[i];
                if (Moved(apertures[i], leaf.Aperture))
                {
                    leaf.Aperture = apertures[i];
                    ToEngine(leaf.Aperture, min, max);
                    Native.ra_object_aperture(ctx, leaf.Id, min, max);
                }
                if (enabled && Moved(boxes[i], leaf.Box))
                {
                    leaf.Box = boxes[i];
                    ToEngine(leaf.Box, min, max);
                    Native.ra_object_set(ctx, leaf.Id, min, max);
                }
                if (enabled != door.Enabled)
                    Native.ra_object_enabled(ctx, leaf.Id, enabled ? 1u : 0u);
            }
            door.Enabled = enabled;
        }
        foreach (var block in gone)
            Remove(ctx, block);
    }

    private void Remove(IntPtr ctx, MyDoorBase block)
    {
        if (!tracked.TryGetValue(block, out var door))
            return;
        foreach (var leaf in door.Leaves)
            Native.ra_object_remove(ctx, leaf.Id);
        tracked.Remove(block);
    }

    /// <summary>The door's leaves as it is now into <see cref="apertures"/> and <see cref="boxes"/>; their number.</summary>
    private int Place(MyDoorBase door, AcousticFrame frame)
    {
        // Its cells and orientation, not its model's matrix: the hangar door's
        // model sits 2.5 m above the middle of its cells, and a door at rest
        // stops updating its world matrix
        door.Orientation.GetMatrix(out var toGrid);
        toGrid.Translation = Center(door);
        var toFrame = frame.Transform((MatrixD)toGrid * door.CubeGrid.PositionComp.WorldMatrixRef);
        var half = (Vector3)door.BlockDefinition.Size * door.CubeGrid.GridSize / 2;
        return Boxes(half, Motion(door), ((IMyDoor)door).OpenRatio, toFrame, apertures, boxes);
    }

    /// <summary>The middle of the door's cells, in its grid's coordinates (m).</summary>
    private static Vector3 Center(MyCubeBlock door) =>
        (Vector3)(door.Min + door.Max) * door.CubeGrid.GridSize / 2;

    private static bool Moved(BoundingBox a, BoundingBox b) =>
        Vector3.DistanceSquared(a.Min, b.Min) > Tolerance * Tolerance
        || Vector3.DistanceSquared(a.Max, b.Max) > Tolerance * Tolerance;
}
