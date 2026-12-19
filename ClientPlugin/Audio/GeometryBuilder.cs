using System;
using System.Collections.Generic;
using Sandbox.Definitions;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.GameSystems;
using Sandbox.ModAPI.Ingame;
using VRage.Game.Entity;
using VRageMath;

namespace ClientPlugin.Audio;

/// <summary>
/// Builds the acoustic geometry around the listener: grid blocks that fill
/// their cells merged into boxes per material, the convex pieces of the
/// others (slopes, half blocks, windows, panels), plus a terrain heightfield
/// under the listener in natural gravity. Rebuilds only when something it
/// is made of changed. Doors on grids aligned with the frame are not in it:
/// they are the engine's movable objects (<see cref="Doors"/>).
/// </summary>
internal sealed class GeometryBuilder
{
    // Boxes and convex pieces together
    private const int MaxSolids = 6000;
    private const int TerrainSteps = 12;

    private static readonly int[] BoxTriangles =
    {
        0,
        2,
        1,
        0,
        3,
        2, // -z
        4,
        5,
        6,
        4,
        6,
        7, // +z
        0,
        1,
        5,
        0,
        5,
        4, // -y
        3,
        7,
        6,
        3,
        6,
        2, // +y
        0,
        4,
        7,
        0,
        7,
        3, // -x
        1,
        2,
        6,
        1,
        6,
        5, // +x
    };

    private readonly List<MyEntity> entities = new();
    private readonly Dictionary<Vector3I, AcousticMaterial> cells = new();
    private readonly HashSet<Vector3I> used = new();
    private readonly Dictionary<
        AcousticMaterial,
        (List<float> vertices, List<uint> indices)
    > meshes = new();

    // Per grid the occupied cells: null for a full cell, else the pieces in it (grid coordinates)
    private readonly Dictionary<MyCubeGrid, Dictionary<Vector3I, List<ConvexHull>>> solid = new();
    private long lastSignature;
    private int frameVersion = -1;
    private Vector3 builtAt;

    public int Boxes { get; private set; }
    public int Shapes { get; private set; }
    public string Reason { get; private set; } = "";
    public int TerrainTriangles { get; private set; }

    /// <summary>The next <see cref="Update"/> rebuilds (the materials changed).</summary>
    public void Invalidate() => lastSignature = 0;

    /// <summary>Rebuilds and commits the geometry if it changed; returns true if it did.</summary>
    public bool Update(IntPtr ctx, AcousticFrame frame, Vector3D listener, float radius)
    {
        var sphere = new BoundingSphereD(listener, radius);
        entities.Clear();
        MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, entities);

        // Every rebuild costs the engine a long tick (its caches start
        // over) and late sound for whatever starts meanwhile, so the
        // listener moving only rebuilds once it is half the radius from
        // where the geometry was last built around. A quarter rebuilt on
        // every lap of a 16 m room.
        var signature = Signature(frame);
        var at = frame.Point(listener);
        if (
            signature == lastSignature
            && frame.Version == frameVersion
            && Vector3.Distance(at, builtAt) < radius / 2
        )
            return false;
        Reason =
            signature != lastSignature ? "grids changed"
            : frame.Version != frameVersion ? "new frame"
            : $"moved {Vector3.Distance(at, builtAt):F1} m";
        lastSignature = signature;
        frameVersion = frame.Version;
        builtAt = at;

        foreach (var m in meshes.Values)
        {
            m.vertices.Clear();
            m.indices.Clear();
        }
        Boxes = 0;
        Shapes = 0;
        solid.Clear();
        foreach (var e in entities)
        {
            if (e is MyCubeGrid grid && Include(grid))
                AddGrid(grid, frame, sphere);
        }
        AddTerrain(frame, listener, radius);

        Native.ra_geometry_begin(ctx);
        foreach (var kv in meshes)
        {
            var (vertices, indices) = kv.Value;
            if (indices.Count == 0)
                continue;
            Native.ra_geometry_add_mesh(
                ctx,
                vertices.ToArray(),
                (uint)(vertices.Count / 3),
                indices.ToArray(),
                (uint)indices.Count,
                (uint)kv.Key
            );
        }
        Native.ra_geometry_commit(ctx);
        return true;
    }

    /// <summary>Is this world point inside the last built geometry?</summary>
    public bool Inside(Vector3D world)
    {
        foreach (var kv in solid)
        {
            if (kv.Key.Closed)
                continue;
            var local = (Vector3)
                Vector3D.Transform(world, kv.Key.PositionComp.WorldMatrixNormalizedInv);
            if (!kv.Value.TryGetValue(Vector3I.Round(local / kv.Key.GridSize), out var pieces))
                continue;
            if (pieces == null)
                return true;
            foreach (var piece in pieces)
            {
                if (piece.Contains(local))
                    return true;
            }
        }
        return false;
    }

    public static bool Include(MyCubeGrid grid) =>
        grid.Physics != null && grid.Projector == null && !grid.Closed;

    /// <summary>What the geometry is made of: grids, their blocks and static doors, and where they sit in the frame.</summary>
    private long Signature(AcousticFrame frame)
    {
        unchecked
        {
            long h = 17;
            foreach (var e in entities)
            {
                if (e is not MyCubeGrid grid || !Include(grid))
                    continue;
                h = h * 31 + grid.EntityId;
                h = h * 31 + grid.BlocksCount;
                if (!Doors.Aligned(grid, frame))
                    h = h * 31 + ClosedDoors(grid);
                var p = frame.Point(grid.PositionComp.WorldMatrixRef.Translation);
                var f = frame.Direction(grid.PositionComp.WorldMatrixRef.Forward);
                h =
                    h * 31 + (long)Math.Round(p.X * 4) * 73856093
                    ^ (long)Math.Round(p.Y * 4) * 19349663
                    ^ (long)Math.Round(p.Z * 4) * 83492791;
                h =
                    h * 31
                    + (long)Math.Round(f.X * 50) * 31
                    + (long)Math.Round(f.Y * 50) * 37
                    + (long)Math.Round(f.Z * 50);
            }
            return h;
        }
    }

    private static int ClosedDoors(MyCubeGrid grid)
    {
        var n = 0;
        foreach (var block in grid.GetFatBlocks())
        {
            if (
                block is IMyDoor door
                && door.Status == DoorStatus.Closed
                && Doors.DoorwayOf((MyDoorBase)block) != null
            )
                n++;
        }
        return n;
    }

    /// <summary>A block's material in the static geometry; null if it is not in it.</summary>
    private static AcousticMaterial? Classify(MySlimBlock block, bool staticDoors)
    {
        var def = block.BlockDefinition;
        if (block.FatBlock is IMyDoor door)
        {
            // A closed door on a grid off the frame's axes fills its
            // doorway, a door without one (a rotary airlock) always
            if (
                Doors.DoorwayOf((MyDoorBase)block.FatBlock) != null
                && (!staticDoors || door.Status != DoorStatus.Closed)
            )
                return null;
            return Doors.Material(block.FatBlock);
        }
        if (def.Id.SubtypeName.IndexOf("Window", StringComparison.OrdinalIgnoreCase) >= 0)
            return AcousticMaterial.Glass;
        if (def.CubeDefinition != null || def.IsAirTight == true)
            return AcousticMaterial.Metal;
        return null;
    }

    private void AddGrid(MyCubeGrid grid, AcousticFrame frame, BoundingSphereD sphere)
    {
        cells.Clear();
        used.Clear();
        var size = grid.GridSize;
        var localCenter = Vector3D.Transform(
            sphere.Center,
            grid.PositionComp.WorldMatrixNormalizedInv
        );
        var cellRadius = sphere.Radius / size + 1;
        var occupied = solid[grid] = new Dictionary<Vector3I, List<ConvexHull>>();
        var toWorld = grid.PositionComp.WorldMatrixRef;
        var staticDoors = !Doors.Aligned(grid, frame);

        foreach (var block in grid.GetBlocks())
        {
            var center = (block.Min + block.Max) * 0.5 * size;
            if (Vector3D.Distance(center, localCenter) > cellRadius * size)
                continue;
            var material = Classify(block, staticDoors);
            if (material == null)
                continue;
            // A static door fills its doorway
            var pieces = block.FatBlock is IMyDoor ? null : BlockShapes.Of(block, size);
            for (var x = block.Min.X; x <= block.Max.X; x++)
            for (var y = block.Min.Y; y <= block.Max.Y; y++)
            for (var z = block.Min.Z; z <= block.Max.Z; z++)
            {
                var cell = new Vector3I(x, y, z);
                occupied[cell] = pieces;
                if (pieces == null)
                    cells[cell] = material.Value;
            }
            if (pieces == null)
                continue;
            foreach (var piece in pieces)
            {
                if (Boxes + Shapes >= MaxSolids)
                    return;
                AddHull(frame, toWorld, piece, material.Value);
            }
        }

        foreach (var kv in cells)
        {
            if (Boxes + Shapes >= MaxSolids)
                return;
            if (used.Contains(kv.Key))
                continue;
            var (min, max) = Grow(kv.Key, kv.Value);
            AddBox(frame, toWorld, (min - 0.5f) * size, (max + 0.5f) * size, kv.Value);
        }
    }

    /// <summary>Greedy merge: the largest box of one material from a seed cell, along x, then y, then z.</summary>
    private (Vector3 min, Vector3 max) Grow(Vector3I seed, AcousticMaterial material)
    {
        bool Free(Vector3I c) =>
            !used.Contains(c) && cells.TryGetValue(c, out var m) && m == material;

        var max = seed;
        while (Free(new Vector3I(max.X + 1, seed.Y, seed.Z)))
            max.X++;
        while (Row(max.Y + 1, seed.Z))
            max.Y++;
        while (Slab(max.Z + 1))
            max.Z++;

        for (var x = seed.X; x <= max.X; x++)
        for (var y = seed.Y; y <= max.Y; y++)
        for (var z = seed.Z; z <= max.Z; z++)
            used.Add(new Vector3I(x, y, z));
        return (seed, max);

        bool Row(int y, int z)
        {
            for (var x = seed.X; x <= max.X; x++)
                if (!Free(new Vector3I(x, y, z)))
                    return false;
            return true;
        }

        bool Slab(int z)
        {
            for (var y = seed.Y; y <= max.Y; y++)
                if (!Row(y, z))
                    return false;
            return true;
        }
    }

    private (List<float> vertices, List<uint> indices) Mesh(AcousticMaterial material)
    {
        if (!meshes.TryGetValue(material, out var mesh))
            meshes[material] = mesh = (new List<float>(), new List<uint>());
        return mesh;
    }

    private void AddBox(
        AcousticFrame frame,
        MatrixD toWorld,
        Vector3 min,
        Vector3 max,
        AcousticMaterial material
    )
    {
        var (vertices, indices) = Mesh(material);
        var first = (uint)(vertices.Count / 3);
        var v = new float[3];
        // Corners 0-3 go around the min z face, 4-7 around the max z face (outward triangles)
        var xs = new[] { min.X, max.X, max.X, min.X };
        var ys = new[] { min.Y, min.Y, max.Y, max.Y };
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3(xs[i & 3], ys[i & 3], i < 4 ? min.Z : max.Z);
            AcousticFrame.ToEngine(frame.Point(Vector3D.Transform(corner, toWorld)), v);
            vertices.AddRange(v);
        }
        foreach (var t in BoxTriangles)
            indices.Add(first + (uint)t);
        Boxes++;
    }

    private void AddHull(
        AcousticFrame frame,
        MatrixD toWorld,
        ConvexHull hull,
        AcousticMaterial material
    )
    {
        var (vertices, indices) = Mesh(material);
        var first = (uint)(vertices.Count / 3);
        var v = new float[3];
        foreach (var corner in hull.Vertices)
        {
            AcousticFrame.ToEngine(frame.Point(Vector3D.Transform(corner, toWorld)), v);
            vertices.AddRange(v);
        }
        foreach (var t in hull.Triangles)
            indices.Add(first + (uint)t);
        Shapes++;
    }

    /// <summary>A heightfield of the voxel surface under the listener, found by rays along gravity.</summary>
    private void AddTerrain(AcousticFrame frame, Vector3D listener, float radius)
    {
        TerrainTriangles = 0;
        var gravity = MyGravityProviderSystem.CalculateNaturalGravityInPoint(listener);
        if (gravity.LengthSquared() < 0.01f)
            return;
        var up = -Vector3D.Normalize(gravity);
        var right = Vector3D.CalculatePerpendicularVector(up);
        var forward = Vector3D.Cross(up, right);
        var step = 2 * radius / TerrainSteps;
        var n = TerrainSteps + 1;
        var hits = new Vector3D?[n * n];
        for (var i = 0; i < n; i++)
        for (var j = 0; j < n; j++)
        {
            var p = listener + right * (i * step - radius) + forward * (j * step - radius);
            var hit = MyPhysics.CastRay(
                p + up * radius,
                p - up * (2 * radius),
                MyPhysics.CollisionLayers.VoxelCollisionLayer
            );
            hits[i * n + j] = hit?.Position;
        }

        var (vertices, indices) = Mesh(AcousticMaterial.Rock);
        var index = new int[n * n];
        var v = new float[3];
        for (var k = 0; k < hits.Length; k++)
        {
            index[k] = -1;
            if (hits[k] is not { } h)
                continue;
            index[k] = vertices.Count / 3;
            AcousticFrame.ToEngine(frame.Point(h), v);
            vertices.AddRange(v);
        }
        for (var i = 0; i < TerrainSteps; i++)
        for (var j = 0; j < TerrainSteps; j++)
        {
            int a = index[i * n + j],
                b = index[(i + 1) * n + j],
                c = index[(i + 1) * n + j + 1],
                d = index[i * n + j + 1];
            if (a < 0 || b < 0 || c < 0 || d < 0)
                continue;
            indices.AddRange(new[] { (uint)a, (uint)b, (uint)c, (uint)a, (uint)c, (uint)d });
            TerrainTriangles += 2;
        }
    }
}
