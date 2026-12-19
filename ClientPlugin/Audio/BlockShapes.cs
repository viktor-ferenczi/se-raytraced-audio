using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Havok;
using Sandbox.Game.Entities.Cube;
using VRage.Game;
using VRage.Game.Models;
using VRage.Utils;
using VRageMath;

namespace ClientPlugin.Audio;

/// <summary>
/// The convex pieces of blocks that don't fill their cube cells: armor
/// slopes, corners and half blocks from the game's cube topologies, windows
/// and panels from their model's collision shapes. The same shapes the
/// game's grid physics is built from, without the deformation of armor.
/// </summary>
internal static class BlockShapes
{
    // Cube topologies with two convex pieces, the corner index the second one starts at (MyCubeBlockCollector)
    private static readonly Dictionary<MyCubeTopology, int> SplitAt = new()
    {
        [MyCubeTopology.CornerSquareInverted] = 5,
        [MyCubeTopology.RaisedSlopedCorner] = 4,
        [MyCubeTopology.SquareSlopedCornerTipInv] = 5,
    };

    private static readonly Dictionary<MyCubeTopology, ConvexHull[]> Topologies = new();
    private static readonly Dictionary<MyModel, ConvexHull[]> Models = new();
    private static Action<MyCubeTopology, List<Vector3>> topologyCorners;

    /// <summary>
    /// The pieces of a cube topology in a cell of size 2 around the origin, as
    /// the game orients them: rotate by the block's orientation, then scale by
    /// half the grid size. Empty for a full box.
    /// </summary>
    public static ConvexHull[] Topology(MyCubeTopology topology)
    {
        if (Topologies.TryGetValue(topology, out var hulls))
            return hulls;
        if (topology == MyCubeTopology.Box)
            return Topologies[topology] = Array.Empty<ConvexHull>();

        topologyCorners ??=
            (Action<MyCubeTopology, List<Vector3>>)
                Delegate.CreateDelegate(
                    typeof(Action<MyCubeTopology, List<Vector3>>),
                    Type.GetType(
                            "Sandbox.Game.Entities.Cube.MyBlockVerticesCache, Sandbox.Game",
                            true
                        )
                        .GetMethod("GetTopologySwitch", BindingFlags.Public | BindingFlags.Static)
                );
        var corners = new List<Vector3>();
        topologyCorners(topology, corners);
        var pieces = SplitAt.TryGetValue(topology, out var split)
            ? new[] { corners.GetRange(0, split), corners.GetRange(split, corners.Count - split) }
            : new[] { corners };
        var list = new List<ConvexHull>();
        foreach (var piece in pieces)
        {
            var hull = ConvexHull.Of(piece);
            if (hull != null)
                list.Add(hull);
        }
        return Topologies[topology] = list.ToArray();
    }

    /// <summary>
    /// The pieces of a block in grid coordinates (grid size units), or null if
    /// it is taken as filling its cells.
    /// </summary>
    public static List<ConvexHull> Of(MySlimBlock block, float gridSize)
    {
        var def = block.BlockDefinition;
        if (def.CubeDefinition != null)
        {
            var hulls = Topology(def.CubeDefinition.CubeTopology);
            if (hulls.Length == 0)
                return null;
            block.Orientation.GetMatrix(out var rotation);
            var m =
                rotation
                * Matrix.CreateScale(gridSize / 2)
                * Matrix.CreateTranslation(block.Min * gridSize);
            return Moved(hulls, m);
        }

        var model = block.FatBlock?.ModelCollision;
        if (model?.HavokCollisionShapes == null || model.HavokCollisionShapes.Length == 0)
            return null;
        if (!Models.TryGetValue(model, out var shapes))
            Models[model] = shapes = FromCollision(model);
        if (shapes.Length == 0)
            return null;
        return Moved(
            shapes,
            Matrix.CreateScale(model.ScaleFactor) * block.FatBlock.PositionComp.LocalMatrixRef
        );
    }

    private static List<ConvexHull> Moved(ConvexHull[] hulls, Matrix m)
    {
        var list = new List<ConvexHull>(hulls.Length);
        foreach (var h in hulls)
            list.Add(h.Transformed(m));
        return list;
    }

    private static ConvexHull[] FromCollision(MyModel model)
    {
        var hulls = new List<ConvexHull>();
        try
        {
            foreach (var shape in model.HavokCollisionShapes)
                Collect(shape, Matrix.Identity, hulls);
        }
        catch (Exception e)
        {
            // A shape the wrapper can't read: the block fills its cells, as before
            MyLog.Default.WriteLine(
                $"{Plugin.Name}: collision shapes of {model.AssetName}: {e.Message}"
            );
            hulls.Clear();
        }
        if (Session.LogStats)
        {
            var pieces = hulls.Select(h =>
            {
                var box = BoundingBox.CreateFromPoints(h.Vertices);
                return $"{box.Min:0.00} to {box.Max:0.00} ({h.Volume():0.000} m3)";
            });
            Diagnostics.Log(
                $"collision shapes of {model.AssetName}: {hulls.Count} pieces: {string.Join("; ", pieces)}"
            );
        }
        return hulls.ToArray();
    }

    private static void Collect(HkShape shape, Matrix m, List<ConvexHull> hulls)
    {
        switch (shape.ShapeType)
        {
            case HkShapeType.List:
                var list = (HkListShape)shape;
                for (var i = 0; i < list.TotalChildrenCount; i++)
                    Collect(list.GetChildByIndex(i), m, hulls);
                return;
            case HkShapeType.Mopp:
                var collection = ((HkMoppBvTreeShape)shape).ShapeCollection;
                for (var i = 0; i < collection.ShapeCount; i++)
                    Collect(collection.GetShape((uint)i, null), m, hulls);
                return;
            case HkShapeType.Transform:
                var transform = (HkTransformShape)shape;
                Collect(transform.ChildShape, transform.Transform * m, hulls);
                return;
            case HkShapeType.ConvexTransform:
                var convexTransform = (HkConvexTransformShape)shape;
                Collect(convexTransform.ChildShape.Base, convexTransform.Transform * m, hulls);
                return;
            case HkShapeType.ConvexTranslate:
                var translate = (HkConvexTranslateShape)shape;
                Collect(
                    translate.ChildShape.Base,
                    Matrix.CreateTranslation(translate.Translation) * m,
                    hulls
                );
                return;
        }

        Vector3[] corners;
        if (shape.ShapeType == HkShapeType.ConvexVertices)
        {
            ((HkConvexVerticesShape)shape).GetVertices(out corners);
        }
        else
        {
            // Boxes and anything else: the shape's bounding box
            shape.GetLocalAABB(0, out var min4, out var max4);
            var box = new BoundingBox(new Vector3(min4), new Vector3(max4));
            corners = box.GetCorners();
        }
        for (var i = 0; i < corners.Length; i++)
            corners[i] = Vector3.Transform(corners[i], m);
        var hull = ConvexHull.Of(corners);
        if (hull != null)
            hulls.Add(hull);
    }
}
