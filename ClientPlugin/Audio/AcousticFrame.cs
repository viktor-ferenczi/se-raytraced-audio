using System;
using Sandbox.Game.Entities;
using VRageMath;

namespace ClientPlugin.Audio;

/// <summary>
/// The coordinate frame the acoustic scene lives in. Anchored to the grid
/// the listener is on, so a moving ship's interior stays still in it and
/// needs no geometry rebuild. Without such a grid it is a world-space
/// origin near the listener, moved when the listener gets far from it.
/// Changing the frame teleports everything in it: the caller restarts its
/// sources (see <see cref="Session"/>).
/// </summary>
internal sealed class AcousticFrame
{
    private const double ReanchorDistance = 2000;

    private MatrixD toLocal = MatrixD.Identity;
    private Vector3D worldOrigin;

    public MyCubeGrid Grid { get; private set; }

    /// <summary>Bumped on every change of the frame.</summary>
    public int Version { get; private set; }

    /// <summary>Follows the anchor grid; returns true if the frame was replaced.</summary>
    public bool Update(MyCubeGrid anchor, Vector3D listener)
    {
        if (anchor != null && anchor.Closed)
            anchor = null;

        var changed =
            anchor != Grid
            || anchor == null && Vector3D.Distance(listener, worldOrigin) > ReanchorDistance;
        if (changed)
        {
            Grid = anchor;
            worldOrigin = listener;
            Version++;
        }

        toLocal =
            Grid != null
                ? Grid.PositionComp.WorldMatrixNormalizedInv
                : MatrixD.CreateTranslation(-worldOrigin);
        return changed;
    }

    /// <summary>A world transform (of a block, a grid) into this frame.</summary>
    public MatrixD Transform(in MatrixD world) => world * toLocal;

    public Vector3 Point(Vector3D world) => (Vector3)Vector3D.Transform(world, ref toLocal);

    public Vector3 Direction(Vector3 world) =>
        (Vector3)Vector3D.TransformNormal(world, ref toLocal);

    /// <summary>Game (y up) to engine (z up) coordinates.</summary>
    public static void ToEngine(Vector3 p, float[] dst, int offset = 0)
    {
        dst[offset] = p.X;
        dst[offset + 1] = -p.Z;
        dst[offset + 2] = p.Y;
    }

    /// <summary>Yaw, pitch and roll of a head looking along forward with up, both in game axes of this frame.</summary>
    public static (float yaw, float pitch, float roll) Orientation(Vector3 forward, Vector3 up)
    {
        var f = new Vector3(forward.X, -forward.Z, forward.Y);
        var u = new Vector3(up.X, -up.Z, up.Y);
        f.Normalize();
        u.Normalize();
        var yaw = (float)Math.Atan2(f.Y, f.X);
        var pitch = (float)Math.Asin(MathHelper.Clamp(f.Z, -1f, 1f));
        // The head's left and up axes before roll (omg-dsp HeadRotation)
        var (sy, cy) = ((float)Math.Sin(yaw), (float)Math.Cos(yaw));
        var (sp, cp) = ((float)Math.Sin(pitch), (float)Math.Cos(pitch));
        var left0 = new Vector3(-sy, cy, 0f);
        var up0 = new Vector3(-sp * cy, -sp * sy, cp);
        var roll = (float)Math.Atan2(-Vector3.Dot(u, left0), Vector3.Dot(u, up0));
        return (yaw, pitch, roll);
    }
}
