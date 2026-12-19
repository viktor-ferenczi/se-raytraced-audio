using System;
using System.Collections.Generic;
using VRageMath;

namespace ClientPlugin.Audio;

/// <summary>
/// A closed convex solid: its corners and outward-facing triangles. Built
/// from the corner points of a block's shape, so slopes, half blocks and
/// panels occlude with their real volume instead of the whole cube.
/// </summary>
internal sealed class ConvexHull
{
    public readonly Vector3[] Vertices;

    /// <summary>Vertex index triples, counterclockwise seen from outside.</summary>
    public readonly int[] Triangles;

    /// <summary>One plane per face, the normal pointing out.</summary>
    public readonly Plane[] Faces;

    private ConvexHull(Vector3[] vertices, int[] triangles, Plane[] faces)
    {
        Vertices = vertices;
        Triangles = triangles;
        Faces = faces;
    }

    /// <summary>The hull moved by a transform that keeps handedness (rotation, translation, positive scale).</summary>
    public ConvexHull Transformed(Matrix m)
    {
        var v = new Vector3[Vertices.Length];
        for (var i = 0; i < v.Length; i++)
            v[i] = Vector3.Transform(Vertices[i], m);
        // Normals by the inverse transpose, through a moved point of the face
        var normals = Matrix.Transpose(Matrix.Invert(m));
        var faces = new Plane[Faces.Length];
        for (var i = 0; i < faces.Length; i++)
        {
            var n = Vector3.Normalize(Vector3.TransformNormal(Faces[i].Normal, normals));
            var on = Vector3.Transform(Faces[i].Normal * -Faces[i].D, m);
            faces[i] = new Plane(n, -Vector3.Dot(n, on));
        }
        return new ConvexHull(v, Triangles, faces);
    }

    public float Volume()
    {
        var v = 0f;
        for (var i = 0; i < Triangles.Length; i += 3)
        {
            var a = Vertices[Triangles[i]];
            v += Vector3.Dot(
                a,
                Vector3.Cross(Vertices[Triangles[i + 1]], Vertices[Triangles[i + 2]])
            );
        }
        return v / 6;
    }

    /// <summary>Is the point inside, more than <paramref name="margin"/> from every face?</summary>
    public bool Contains(Vector3 p, float margin = 0)
    {
        foreach (var f in Faces)
        {
            if (f.DotCoordinate(p) > -margin)
                return false;
        }
        return true;
    }

    /// <summary>The convex hull of the points, or null if they span no volume.</summary>
    public static ConvexHull Of(IReadOnlyList<Vector3> input)
    {
        var points = Distinct(input, out var eps);
        if (points.Count < 4)
            return null;

        // Brute force: a plane through three points is a face if no point
        // lies outside it. Block shapes have a few dozen corners at most.
        var faces = new List<Plane>();
        for (var i = 0; i < points.Count; i++)
        for (var j = i + 1; j < points.Count; j++)
        for (var k = j + 1; k < points.Count; k++)
        {
            var n = Vector3.Cross(points[j] - points[i], points[k] - points[i]);
            if (n.Length() < eps * eps)
                continue;
            n.Normalize();
            var plane = new Plane(n, -Vector3.Dot(n, points[i]));
            int above = 0,
                below = 0;
            foreach (var p in points)
            {
                var d = plane.DotCoordinate(p);
                if (d > eps)
                    above++;
                else if (d < -eps)
                    below++;
            }
            if (above > 0 && below > 0)
                continue;
            if (above > 0)
                plane = new Plane(-plane.Normal, -plane.D);
            if (!faces.Exists(f => Same(f, plane, eps)))
                faces.Add(plane);
        }
        if (faces.Count < 4)
            return null;

        var triangles = new List<int>();
        var ring = new List<int>();
        foreach (var face in faces)
        {
            ring.Clear();
            for (var i = 0; i < points.Count; i++)
            {
                if (Math.Abs(face.DotCoordinate(points[i])) <= eps)
                    ring.Add(i);
            }
            // Counterclockwise around the outward normal, then a fan
            var u = Vector3.CalculatePerpendicularVector(face.Normal);
            var w = Vector3.Cross(face.Normal, u);
            var c = Vector3.Zero;
            foreach (var i in ring)
                c += points[i];
            c /= ring.Count;
            ring.Sort((a, b) => Angle(points[a] - c, u, w).CompareTo(Angle(points[b] - c, u, w)));
            DropCollinear(ring, points, face.Normal, eps);
            for (var i = 1; i + 1 < ring.Count; i++)
                triangles.AddRange(new[] { ring[0], ring[i], ring[i + 1] });
        }
        return new ConvexHull(points.ToArray(), triangles.ToArray(), faces.ToArray());
    }

    private static List<Vector3> Distinct(IReadOnlyList<Vector3> input, out float eps)
    {
        var box = BoundingBox.CreateInvalid();
        foreach (var p in input)
            box.Include(p);
        eps = Math.Max(input.Count == 0 ? 0 : box.Size.AbsMax(), 1e-3f) * 1e-4f;
        var points = new List<Vector3>();
        foreach (var p in input)
        {
            var e = eps;
            if (!points.Exists(q => Vector3.DistanceSquared(p, q) < e * e))
                points.Add(p);
        }
        return points;
    }

    private static bool Same(Plane a, Plane b, float eps) =>
        Vector3.Dot(a.Normal, b.Normal) > 1 - 1e-5f && Math.Abs(a.D - b.D) <= eps;

    private static double Angle(Vector3 d, Vector3 u, Vector3 w) =>
        Math.Atan2(Vector3.Dot(d, w), Vector3.Dot(d, u));

    /// <summary>Removes points on an edge of the polygon, which would make zero-area triangles.</summary>
    private static void DropCollinear(List<int> ring, List<Vector3> points, Vector3 n, float eps)
    {
        for (var i = 0; i < ring.Count && ring.Count > 3; )
        {
            var a = points[ring[(i + ring.Count - 1) % ring.Count]];
            var b = points[ring[i]];
            var c = points[ring[(i + 1) % ring.Count]];
            if (Vector3.Dot(Vector3.Cross(b - a, c - b), n) <= eps * eps)
                ring.RemoveAt(i);
            else
                i++;
        }
    }
}
