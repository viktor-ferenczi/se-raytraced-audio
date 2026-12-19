using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Sandbox.Common.ObjectBuilders.Definitions;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.ModAPI.Ingame;
using VRage.Game.Entity;
using VRageMath;

namespace ClientPlugin.Audio;

/// <summary>
/// Where a door's leaves sit, in its block's own axes (m, about the middle of
/// its cells): the opening sound passes through and how the leaves leave it.
/// </summary>
internal readonly struct Doorway
{
    /// <summary>The opening, <see cref="Doors.Thickness"/> thin across <see cref="Passage"/>.</summary>
    public readonly BoundingBox Box;

    /// <summary>The axis sound passes along: 0 X, 1 Y, 2 Z.</summary>
    public readonly int Passage;

    /// <summary>The axis the leaves move along.</summary>
    public readonly int Slide;

    /// <summary>0: two leaves part in the middle; +1 or -1: one leaf stays at that end of <see cref="Slide"/>, the opening growing from the other.</summary>
    public readonly int Keep;

    public Doorway(BoundingBox box, int passage, int slide, int keep)
    {
        Box = box;
        Passage = passage;
        Slide = slide;
        Keep = keep;
    }

    public int Leaves => Keep == 0 ? 2 : 1;

    /// <summary>
    /// The doorway of a door block of <paramref name="size"/> cells, from the
    /// game's airtightness marks: the cells the game counts as open along the
    /// door's <paramref name="passage"/> axis (0 X, 1 Y, 2 Z; the game's
    /// MyDoorBase.PassageAxis), neither of their faces across it sealed for
    /// good. Without the axis, the first of Z, Y and X that has any. Null if
    /// there is none: the door never opens a way through (a
    /// rotary airlock), it is a wall. A hangar door (<paramref name="upward"/>)
    /// keeps its top; a door passing along Z parts in the middle along X; a
    /// hatch slides into the rest of its block.
    /// </summary>
    public static Doorway? Of(
        Vector3I size,
        float gridSize,
        int? passage,
        Dictionary<
            Vector3I,
            Dictionary<Vector3I, MyCubeBlockDefinition.MyCubePressurizationMark>
        > marks,
        bool upward
    )
    {
        foreach (var p in passage is { } given ? new[] { given } : new[] { 2, 1, 0 })
        {
            var axis =
                p == 2 ? Vector3I.Backward
                : p == 1 ? Vector3I.Up
                : Vector3I.Right;
            var lo = new Vector3I(int.MaxValue);
            var hi = new Vector3I(int.MinValue);
            foreach (var kv in marks)
            {
                if (Sealed(kv.Value, axis) || Sealed(kv.Value, -axis))
                    continue;
                lo = Vector3I.Min(lo, kv.Key);
                hi = Vector3I.Max(hi, kv.Key);
            }
            if (lo.X <= hi.X)
                return Of(size, gridSize, p, lo, hi, upward);
        }
        return null;
    }

    private static Doorway Of(
        Vector3I size,
        float gridSize,
        int p,
        Vector3I lo,
        Vector3I hi,
        bool upward
    )
    {
        var min = ((Vector3)lo - (Vector3)size / 2) * gridSize;
        var max = ((Vector3)(hi + 1) - (Vector3)size / 2) * gridSize;
        var mid = (min.GetDim(p) + max.GetDim(p)) / 2;
        min.SetDim(p, mid - Doors.Thickness / 2);
        max.SetDim(p, mid + Doors.Thickness / 2);
        var box = new BoundingBox(min, max);
        if (upward)
            return new Doorway(box, p, 1, 1);
        if (p == 2)
            return new Doorway(box, p, 0, 0);
        for (var a = 0; a < 3; a++)
        {
            if (a == p)
                continue;
            if (Dim(lo, a) > 0)
                return new Doorway(box, p, a, -1);
            if (Dim(hi, a) < Dim(size, a) - 1)
                return new Doorway(box, p, a, 1);
        }
        return new Doorway(box, p, p == 0 ? 2 : 0, 0);
    }

    private static int Dim(Vector3I v, int axis) =>
        axis == 0 ? v.X
        : axis == 1 ? v.Y
        : v.Z;

    private static bool Sealed(
        Dictionary<Vector3I, MyCubeBlockDefinition.MyCubePressurizationMark> faces,
        Vector3I direction
    ) =>
        faces.TryGetValue(direction, out var mark)
        && mark == MyCubeBlockDefinition.MyCubePressurizationMark.PressurizedAlways;
}

/// <summary>
/// The doors around the listener as the engine's movable objects (SE-2875).
/// Each leaf of a door is a box in its part of the doorway: that part is the
/// object's aperture, the box is what the leaf still covers of it, shrinking
/// with the door's open ratio. The engine prices the paths through the
/// doorway by how much of it is covered and where, every tick, so a door
/// muffles by how far it is open and its motion costs no geometry rebuild.
///
/// A door's doorway is where the game lets air through it when open
/// (<see cref="Doorway.Of"/>). Only doors whose grid is aligned with the
/// acoustic frame are objects (the engine's boxes are axis-aligned); the
/// others stay in the static geometry, a box while closed, and so do doors
/// without a doorway, always (<see cref="GeometryBuilder"/>).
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

    private static readonly Dictionary<MyCubeBlockDefinition, Doorway?> doorways = new();

    /// <summary>The axis the game lets air through a door along (internal, 1.208 on); null where it has none.</summary>
    private static readonly Func<MyDoorBase, Vector3D> passageAxis =
        typeof(MyDoorBase)
            .GetProperty("PassageAxis", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetMethod?.CreateDelegate(typeof(Func<MyDoorBase, Vector3D>))
        as Func<MyDoorBase, Vector3D>;

    /// <summary>The door's doorway (see <see cref="Doorway.Of"/>); null if it never opens a way through.</summary>
    public static Doorway? DoorwayOf(MyDoorBase door)
    {
        var def = door.BlockDefinition;
        if (doorways.TryGetValue(def, out var doorway))
            return doorway;
        // A door that only turns its parts (a rotary airlock) has no straight way through
        doorway =
            door is MyAdvancedDoor advanced
            && advanced.BlockDefinition is MyAdvancedDoorDefinition { OpeningSequence: { } seq }
            && seq.All(o =>
                o.Move == MyObjectBuilder_AdvancedDoorDefinition.Opening.MoveType.Rotate
            )
                ? null
                : Doorway.Of(
                    def.Size,
                    MyDefinitionManager.Static.GetCubeSize(def.CubeSize),
                    passageAxis?.Invoke(door) is { } a
                        ? (
                            a.X != 0 ? 0
                            : a.Y != 0 ? 1
                            : 2
                        )
                        : null,
                    def.IsCubePressurized,
                    door is MyAirtightHangarDoor
                );
        doorways[def] = doorway;
        return doorway;
    }

    /// <summary>
    /// The door's leaves in frame coordinates (game axes), for its
    /// <paramref name="doorway"/> placed by <paramref name="blockToFrame"/>:
    /// per leaf its part of the doorway into <paramref name="apertures"/>
    /// and the box it covers of it into <paramref name="leaves"/>. Two
    /// leaves each keep their outer end covered, the gap opening in the
    /// middle; one leaf keeps its end of the doorway. Returns the number of
    /// leaves, 0 if the block is not aligned with the frame.
    /// </summary>
    public static int Boxes(
        in Doorway doorway,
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
        var (lo, hi, s) = (doorway.Box.Min, doorway.Box.Max, doorway.Slide);
        var length = hi.GetDim(s) - lo.GetDim(s);
        if (doorway.Keep != 0)
        {
            apertures[0] = Placed(lo, hi, m);
            if (doorway.Keep > 0)
                lo.SetDim(s, lo.GetDim(s) + length * r);
            else
                hi.SetDim(s, hi.GetDim(s) - length * r);
            leaves[0] = Placed(lo, hi, m);
            return 1;
        }
        var mid = lo.GetDim(s) + length / 2;
        var (midHi, midLo, leafHi, leafLo) = (hi, lo, hi, lo);
        midHi.SetDim(s, mid);
        midLo.SetDim(s, mid);
        leafHi.SetDim(s, mid - length / 2 * r);
        leafLo.SetDim(s, mid + length / 2 * r);
        apertures[0] = Placed(lo, midHi, m);
        leaves[0] = Placed(lo, leafHi, m);
        apertures[1] = Placed(midLo, hi, m);
        leaves[1] = Placed(leafLo, hi, m);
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
                // a parachute hatch is a MyDoorBase too, but no IMyDoor; a
                // door without a doorway is a wall in the static geometry
                if (door is not IMyDoor || DoorwayOf(door) == null)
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
            leafCount += DoorwayOf(door).Value.Leaves;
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
            lock (tracked)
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

    /// <summary>How far (m) a door's own sound is moved out of what blocks it.</summary>
    public const float Clearance = 0.1f;

    /// <summary>
    /// Where the door's own sound plays from, given that the game plays it
    /// at <paramref name="point"/>, the middle of the block (frame
    /// coordinates): out of the door's leaves, or of its block when it is a
    /// wall in the static geometry, on the <paramref name="listener"/>'s
    /// side. The leaves would muffle it as if it came from behind the door:
    /// an opening sliding door was heard 0.3 s late, once its leaves had
    /// parted.
    /// </summary>
    public Vector3 SoundAt(MyDoorBase block, Vector3 point, Vector3 listener, AcousticFrame frame)
    {
        // Voices start on any thread
        Door door;
        lock (tracked)
            tracked.TryGetValue(block, out door);
        if (door != null)
        {
            foreach (var leaf in door.Leaves)
            {
                var moved = OutOfDoorway(leaf.Aperture, point, listener);
                if (moved != point)
                    return moved;
            }
            return point;
        }
        // The block's cells as a box of the frame
        var grid = block.CubeGrid;
        var lo = (Vector3)block.Min * grid.GridSize - grid.GridSize / 2;
        var hi = (Vector3)block.Max * grid.GridSize + grid.GridSize / 2;
        var toFrame = (Matrix)frame.Transform(grid.PositionComp.WorldMatrixRef);
        var box = Placed(lo, hi, toFrame);
        if (box.Contains(point) == ContainmentType.Disjoint)
            return point;
        // Out through the face the listener is most beyond
        var (d, half) = (listener - box.Center, box.HalfExtents);
        var r = new Vector3(Math.Abs(d.X) / half.X, Math.Abs(d.Y) / half.Y, Math.Abs(d.Z) / half.Z);
        var axis =
            r.X >= r.Y && r.X >= r.Z ? 0
            : r.Y >= r.Z ? 1
            : 2;
        return Out(box, point, listener, axis);
    }

    /// <summary>A point in a leaf's part of a doorway (<paramref name="aperture"/>) moved out across it to the listener's side; any other point as it is.</summary>
    public static Vector3 OutOfDoorway(BoundingBox aperture, Vector3 point, Vector3 listener)
    {
        if (aperture.Contains(point) == ContainmentType.Disjoint)
            return point;
        var size = aperture.Size;
        var thin =
            size.X <= size.Y && size.X <= size.Z ? 0
            : size.Y <= size.Z ? 1
            : 2;
        return Out(aperture, point, listener, thin);
    }

    private static Vector3 Out(BoundingBox box, Vector3 point, Vector3 listener, int axis)
    {
        point.SetDim(
            axis,
            listener.GetDim(axis) >= box.Center.GetDim(axis)
                ? box.Max.GetDim(axis) + Clearance
                : box.Min.GetDim(axis) - Clearance
        );
        return point;
    }

    /// <summary>Drops every door from the engine; the next <see cref="Collect"/> adds them again (their materials changed).</summary>
    public void Reset(IntPtr ctx)
    {
        gone.Clear();
        gone.AddRange(tracked.Keys);
        foreach (var door in gone)
            Remove(ctx, door);
    }

    private void Remove(IntPtr ctx, MyDoorBase block)
    {
        if (!tracked.TryGetValue(block, out var door))
            return;
        foreach (var leaf in door.Leaves)
            Native.ra_object_remove(ctx, leaf.Id);
        lock (tracked)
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
        return Boxes(DoorwayOf(door).Value, ((IMyDoor)door).OpenRatio, toFrame, apertures, boxes);
    }

    /// <summary>The middle of the door's cells, in its grid's coordinates (m).</summary>
    private static Vector3 Center(MyCubeBlock door) =>
        (Vector3)(door.Min + door.Max) * door.CubeGrid.GridSize / 2;

    private static bool Moved(BoundingBox a, BoundingBox b) =>
        Vector3.DistanceSquared(a.Min, b.Min) > Tolerance * Tolerance
        || Vector3.DistanceSquared(a.Max, b.Max) > Tolerance * Tolerance;
}
