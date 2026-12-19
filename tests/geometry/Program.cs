using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Threading;
using ClientPlugin.Audio;
using Sandbox.Definitions;
using VRage.Game;
using VRageMath;
using Mark = Sandbox.Definitions.MyCubeBlockDefinition.MyCubePressurizationMark;

// Offline checks of the shapes blocks occlude with (SE-2867), with the game's
// assemblies from Bin64 and the native library from native/raytraced-audio:
//
//   dotnet run -c Release --project tests/geometry
//
// The Windows build runs under wine too (see tests/geometry/wine.sh).
//
// 1. Every cube topology gives closed, outward-facing convex pieces of the
//    right volume, and ConvexHull.Contains agrees with the mesh.
// 2. In all 24 orientations of half blocks, slopes, half slopes and corners,
//    the free part of the cell is outside the pieces: the plugin took the
//    whole cell as solid, so an ear there was inside a wall.
// 3. The native engine renders a source to an ear in that free part about as
//    loud as with no block at all, while the whole-cell box of before cuts it.
// 4. Doors (SE-2875): in all 24 orientations the doorway is thin across the
//    block's Z and the leaves cover the closed part of it, from the right ends;
//    a door off the frame's axes is refused. Through the native objects, a
//    source in the next room falls in level as the door closes.

internal static class Program
{
    private const float LargeGrid = 2.5f;

    private static readonly MyCubeTopology[] Shaped =
    {
        MyCubeTopology.HalfBox,
        MyCubeTopology.Slope,
        MyCubeTopology.HalfSlopeBox,
        MyCubeTopology.Corner,
    };

    private static int failures;

    private static int Main()
    {
        // GEOMETRY_TESTS_BIN64 for a build run elsewhere, like the win-x64 one under wine
        var bin64 = Environment.GetEnvironmentVariable("GEOMETRY_TESTS_BIN64") ?? Metadata("Bin64");
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = Path.Combine(bin64, name.Name + ".dll");
            return File.Exists(path)
                ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path)
                : null;
        };
        Run();
        Console.WriteLine(failures == 0 ? "PASS" : $"FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        Topologies();
        FreePartIsOutside();
        Audibility();
        DoorBoxes();
        DoorLevels();
        Reflections();
        DoorSound();
    }

    /// <summary>
    /// A closed 12 x 8 x 3 m metal room, source and ear 6 m apart in it
    /// (engine coordinates): its reverb fades with the metal's reflection
    /// slider. 100 % is the metal as measured.
    /// </summary>
    private static void Reflections()
    {
        Console.WriteLine(
            "Level in a metal room by its reflection slider (dB, relative to 100 %):"
        );
        static ConvexHull Box(Vector3 lo, Vector3 hi) =>
            ConvexHull.Of(
                Enumerable
                    .Range(0, 8)
                    .Select(i => new Vector3(
                        (i & 1) == 0 ? lo.X : hi.X,
                        (i & 2) == 0 ? lo.Y : hi.Y,
                        (i & 4) == 0 ? lo.Z : hi.Z
                    ))
                    .ToList()
            );
        var walls = new List<ConvexHull>
        {
            Box(new Vector3(-6, -4, -0.2f), new Vector3(6, 4, 0)),
            Box(new Vector3(-6, -4, 3), new Vector3(6, 4, 3.2f)),
            Box(new Vector3(-6.2f, -4, 0), new Vector3(-6, 4, 3)),
            Box(new Vector3(6, -4, 0), new Vector3(6.2f, 4, 3)),
            Box(new Vector3(-6, -4.2f, 0), new Vector3(6, -4, 3)),
            Box(new Vector3(-6, 4, 0), new Vector3(6, 4.2f, 3)),
        };
        var (ear, source) = (new Vector3(-3, 1, 1.7f), new Vector3(3, -1, 1.5f));
        var shares = new[] { 1f, 0.5f, 0f };
        var levels = shares.Select(r => Level(walls, ear, source, r)).ToArray();
        Console.WriteLine(
            "  "
                + string.Join(
                    "   ",
                    shares.Select((r, i) => $"{r * 100, 3:0} %  {levels[i] - levels[0], 5:0.0}")
                )
        );
        Check(levels[1] < levels[0] - 1, "50 % is quieter than 100 % by more than 1 dB");
        Check(levels[2] < levels[1] - 1, "0 % is quieter than 50 % by more than 1 dB");
    }

    private static void Check(bool ok, string what)
    {
        if (!ok)
        {
            failures++;
            Console.WriteLine($"  FAIL {what}");
        }
    }

    private static void Topologies()
    {
        Console.WriteLine("Cube topologies (volume in a cell of 2x2x2 = 8):");
        var expected = new Dictionary<MyCubeTopology, float>
        {
            [MyCubeTopology.HalfBox] = 4,
            [MyCubeTopology.Slope] = 4,
            [MyCubeTopology.Corner] = 8f / 6,
            [MyCubeTopology.InvCorner] = 8 - 8f / 6,
            [MyCubeTopology.HalfSlopeBox] = 1,
        };
        foreach (MyCubeTopology t in Enum.GetValues(typeof(MyCubeTopology)))
        {
            var pieces = BlockShapes.Topology(t);
            // No corners in the game's table: the block fills its cell, as its physics does
            if (t == MyCubeTopology.Box || t == MyCubeTopology.StandaloneBox)
            {
                Check(pieces.Length == 0, $"{t} fills its cell");
                continue;
            }
            Check(pieces.Length > 0, $"{t} has pieces");
            var volume = 0f;
            foreach (var p in pieces)
            {
                Check(
                    Closed(p),
                    $"{t}: every edge is shared by two triangles in opposite directions"
                );
                var v = p.Volume();
                Check(v > 0, $"{t}: triangles face out (volume {v})");
                volume += v;
            }
            var sampled = Sampled(pieces);
            Console.WriteLine(
                $"  {t, -26} {pieces.Length} piece(s), volume {volume:0.000}, sampled {sampled:0.000}"
            );
            Check(volume > 0.1f && volume <= 8.001f, $"{t}: volume in the cell");
            Check(Math.Abs(sampled - volume) < 0.25f, $"{t}: Contains agrees with the mesh");
            if (expected.TryGetValue(t, out var e))
                Check(Math.Abs(volume - e) < 1e-3f, $"{t}: volume {volume}, expected {e}");
        }
    }

    private static void FreePartIsOutside()
    {
        Console.WriteLine("Ear in the free part of the cell, large grid, all 24 orientations:");
        foreach (var t in Shaped)
        {
            var worst = float.MaxValue;
            foreach (var o in Orientations())
            {
                var pieces = Placed(t, o);
                var (ear, clear) = FreestPoint(pieces);
                worst = Math.Min(worst, clear);
                // The whole cell of before had it inside; the pieces must not
                Check(!pieces.Any(p => p.Contains(ear)), $"{t} {o}: ear {ear} outside the pieces");
            }
            Console.WriteLine($"  {t, -14} free point at least {worst:0.00} m from the solid");
            Check(worst >= 0.4f, $"{t}: free part leaves room for a head");
        }
    }

    private static void Audibility()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RAYTRACED_AUDIO_NATIVE")))
            Environment.SetEnvironmentVariable(
                "RAYTRACED_AUDIO_NATIVE",
                Path.Combine(Metadata("RepoRoot"), "native", "raytraced-audio", "target", "release")
            );
        var error = Native.Load();
        if (error != null)
        {
            Check(false, $"native library: {error}");
            return;
        }
        Console.WriteLine(
            "Level at the ear in the free part, source 4 m away on the open side (dB, relative to no block):"
        );
        var reference = Level(new List<ConvexHull>(), Vector3.Zero, new Vector3(4, 0, 0));
        foreach (var t in Shaped)
        {
            var pieces = Placed(
                t,
                new MyBlockOrientation(
                    Base6Directions.Direction.Forward,
                    Base6Directions.Direction.Up
                )
            );
            var (ear, _) = FreestPoint(pieces);
            var away = ear - Centroid(pieces);
            var source = ear + Vector3.Normalize(away) * 4;
            var none = Level(new List<ConvexHull>(), ear, source) - reference;
            var shaped = Level(pieces, ear, source) - reference;
            var cell = Level(new List<ConvexHull> { WholeCell() }, ear, source) - reference;
            Console.WriteLine(
                $"  {t, -14} no block {none, 6:0.0}   whole cell (before) {cell, 6:0.0}   shape (now) {shaped, 6:0.0}"
            );
            Check(
                Math.Abs(shaped - none) < 3,
                $"{t}: the shape leaves the ear's level within 3 dB"
            );
            Check(
                cell < none - 10,
                $"{t}: the whole cell cuts the level (the case this guards against)"
            );
        }
    }

    /// <summary>
    /// The game's airtightness marks of a door block of <paramref name="size"/>
    /// cells: per cell and direction <paramref name="face"/> on the block's
    /// outside, not sealed inside it (as MyCubeBlockDefinition makes them).
    /// </summary>
    private static Dictionary<Vector3I, Dictionary<Vector3I, Mark>> Marks(
        Vector3I size,
        Func<Vector3I, Vector3I, Mark> face
    )
    {
        var marks = new Dictionary<Vector3I, Dictionary<Vector3I, Mark>>();
        foreach (var cell in Vector3I.EnumerateRange(Vector3I.Zero, size))
        {
            var faces = marks[cell] = new Dictionary<Vector3I, Mark>();
            foreach (var d in Base6Directions.IntDirections)
            {
                var next = cell + d;
                var outside =
                    next.X < 0
                    || next.Y < 0
                    || next.Z < 0
                    || next.X >= size.X
                    || next.Y >= size.Y
                    || next.Z >= size.Z;
                faces[d] = outside ? face(cell, d) : Mark.NotPressurized;
            }
        }
        return marks;
    }

    /// <summary>The doorways of a sliding door (frame on its front and back), a hangar door (open front and back), a hatch (the top of one of its two cells opens) and their checks; the passage axes are the game's (MyDoorBase.PassageAxis).</summary>
    private static (string name, Doorway doorway)[] Doorways()
    {
        var h = LargeGrid / 2;
        var t = Doors.Thickness / 2;
        var slide = Doorway.Of(
            new Vector3I(1, 1, 1),
            LargeGrid,
            2,
            Marks(
                new Vector3I(1, 1, 1),
                (_, d) => d.Z != 0 ? Mark.NotPressurized : Mark.PressurizedAlways
            ),
            upward: false
        );
        var hangar = Doorway.Of(
            new Vector3I(1, 3, 1),
            LargeGrid,
            2,
            Marks(
                new Vector3I(1, 3, 1),
                (_, d) => d.Z != 0 ? Mark.NotPressurized : Mark.PressurizedAlways
            ),
            upward: true
        );
        var hatch = Doorway.Of(
            new Vector3I(2, 1, 1),
            LargeGrid,
            1,
            Marks(
                new Vector3I(2, 1, 1),
                (c, d) =>
                    c.X == 1 && d == Vector3I.Up ? Mark.PressurizedClosed
                    // its sides only half covered: open along Z too, by the marks alone
                    : c.X == 1 && d != Vector3I.Right ? Mark.NotPressurized
                    : Mark.PressurizedAlways
            ),
            upward: false
        );
        // A rotary airlock is sealed all round; its corner variant open on two sides, but no way straight through
        var rotary = Doorway.Of(
            new Vector3I(1, 1, 1),
            LargeGrid,
            2,
            Marks(new Vector3I(1, 1, 1), (_, _) => Mark.PressurizedAlways),
            upward: false
        );
        var corner = Doorway.Of(
            new Vector3I(1, 1, 1),
            LargeGrid,
            2,
            Marks(
                new Vector3I(1, 1, 1),
                (_, d) =>
                    d == Vector3I.Backward || d == Vector3I.Left
                        ? Mark.NotPressurized
                        : Mark.PressurizedAlways
            ),
            upward: false
        );

        Console.WriteLine("Doorways from the game's airtightness marks:");
        void Expect(string name, Doorway? w, BoundingBox box, int passage, int slide, int keep)
        {
            Check(w != null, $"{name}: has a doorway");
            var d = w.Value;
            Check(
                Vector3.Distance(d.Box.Min, box.Min) < 1e-4f
                    && Vector3.Distance(d.Box.Max, box.Max) < 1e-4f,
                $"{name}: doorway {d.Box}, expected {box}"
            );
            Check(
                (d.Passage, d.Slide, d.Keep) == (passage, slide, keep),
                $"{name}: passage {d.Passage} slide {d.Slide} keep {d.Keep}, expected {passage} {slide} {keep}"
            );
            Console.WriteLine(
                $"  {name}: {d.Box}, passage {"XYZ"[d.Passage]}, leaves along {"XYZ"[d.Slide]}"
            );
        }
        Expect(
            "sliding door",
            slide,
            new BoundingBox(new Vector3(-h, -h, -t), new Vector3(h, h, t)),
            2,
            0,
            0
        );
        Expect(
            "hangar door",
            hangar,
            new BoundingBox(new Vector3(-h, -3 * h, -t), new Vector3(h, 3 * h, t)),
            2,
            1,
            1
        );
        // The open cell is the second along X; the leaf slides back over the first
        Expect(
            "hatch",
            hatch,
            new BoundingBox(new Vector3(0, -t, -h), new Vector3(2 * h, t, h)),
            1,
            0,
            -1
        );
        Check(rotary == null, "rotary airlock: no doorway, a wall");
        Check(corner == null, "rotary airlock corner: no doorway, a wall");
        Console.WriteLine("  rotary airlock and its corner: no doorway");
        return new[] { ("sliding", slide.Value), ("hangar", hangar.Value), ("hatch", hatch.Value) };
    }

    private static void DoorBoxes()
    {
        var doorways = Doorways();
        Console.WriteLine("Door leaves, all 24 orientations, three doorways, open 0 to 1:");
        var at = new Vector3(3, -2, 7);
        var apertures = new BoundingBox[2];
        var leaves = new BoundingBox[2];
        var checks = 0;
        foreach (var o in Orientations())
        {
            o.GetMatrix(out var rotation);
            var m = (MatrixD)(rotation * Matrix.CreateTranslation(at));
            Vector3 Along(int axis) =>
                Vector3.TransformNormal(
                    axis == 0 ? Vector3.Right
                        : axis == 1 ? Vector3.Up
                        : Vector3.Backward,
                    rotation
                );
            foreach (var (name, w) in doorways)
            foreach (var r in new[] { 0f, 0.25f, 0.5f, 0.9f, 1f })
            {
                var what = $"{o} {name} open {r}";
                var n = Doors.Boxes(w, r, m, apertures, leaves);
                Check(n == w.Leaves, $"{what}: aligned, {n} leaves");
                var placed = new BoundingBox(
                    Vector3.Transform(w.Box.Min, m),
                    Vector3.Transform(w.Box.Max, m)
                );
                placed = new BoundingBox(
                    Vector3.Min(placed.Min, placed.Max),
                    Vector3.Max(placed.Min, placed.Max)
                );
                var doorway = apertures[0];
                var covered = 0f;
                var (slide, length) = (Along(w.Slide), w.Box.Size.GetDim(w.Slide));
                for (var i = 0; i < n; i++)
                {
                    var (aperture, leaf) = (apertures[i], leaves[i]);
                    doorway = BoundingBox.CreateMerged(doorway, aperture);
                    Check(
                        Math.Abs(
                            Vector3.Dot(aperture.Size, Abs(Along(w.Passage))) - Doors.Thickness
                        ) < 1e-4f,
                        $"{what}: leaf {i}'s doorway {aperture.Size} thin across the passage"
                    );
                    Check(
                        aperture.Contains(leaf) == ContainmentType.Contains,
                        $"{what}: leaf {i} in its part of the doorway"
                    );
                    covered += leaf.Volume();
                    if (r == 1)
                        continue;
                    // Where each leaf stays: two leaves the outer ends, one its end
                    var center =
                        w.Keep != 0
                            ? w.Keep * length / 2 * r
                            : (i == 0 ? -1 : 1) * length / 2 * (1 + r) / 2;
                    var off = Vector3.Dot(leaf.Center - placed.Center, slide);
                    Check(
                        Math.Abs(off - center) < 1e-3f,
                        $"{what}: leaf {i} at {off}, expected {center}"
                    );
                }
                // Together the leaves' parts are the doorway, the leaves cover its closed share
                Check(
                    Vector3.Distance(doorway.Min, placed.Min) < 1e-4f
                        && Vector3.Distance(doorway.Max, placed.Max) < 1e-4f,
                    $"{what}: doorway {doorway}, expected {placed}"
                );
                var share = covered / doorway.Volume();
                Check(Math.Abs(share - (1 - r)) < 1e-3f, $"{what}: leaves cover {share}");
                checks++;
            }
        }
        var tilted = (MatrixD)(Matrix.CreateRotationY(0.1f) * Matrix.CreateTranslation(at));
        Check(
            Doors.Boxes(doorways[0].doorway, 0, tilted, apertures, leaves) == 0,
            "a door turned 6 degrees off the frame's axes is refused"
        );
        Console.WriteLine($"  {checks} placements checked");

        static Vector3 Abs(Vector3 v) => new(Math.Abs(v.X), Math.Abs(v.Y), Math.Abs(v.Z));
    }

    /// <summary>
    /// Two rooms along x, a large grid door in the wall between them facing
    /// x (its block's Z), a source in one room and the ear in the other:
    /// the level as the door closes, through the native objects, and with
    /// the closed door as the whole-cell box of before.
    /// </summary>
    private static void DoorLevels()
    {
        Console.WriteLine(
            "Level through a door between two rooms (dB, relative to the open door):"
        );
        var h = LargeGrid / 2;
        var orientation = new MyBlockOrientation(
            Base6Directions.Direction.Right,
            Base6Directions.Direction.Up
        );
        orientation.GetMatrix(out var rotation);
        var doorAt = new Vector3(0, h, 0);
        var blockToFrame = (MatrixD)(rotation * Matrix.CreateTranslation(doorAt));
        var walls = new List<BoundingBox>
        {
            new(new Vector3(-10, -0.2f, -5), new Vector3(10, 0, 5)),
            new(new Vector3(-10, 3, -5), new Vector3(10, 3.2f, 5)),
            new(new Vector3(-10.2f, 0, -5), new Vector3(-10, 3, 5)),
            new(new Vector3(10, 0, -5), new Vector3(10.2f, 3, 5)),
            new(new Vector3(-10, 0, -5.2f), new Vector3(10, 3, -5)),
            new(new Vector3(-10, 0, 5), new Vector3(10, 3, 5.2f)),
            // the wall between, around the door's cell
            new(new Vector3(-0.1f, 0, -5), new Vector3(0.1f, 3, -h)),
            new(new Vector3(-0.1f, 0, h), new Vector3(0.1f, 3, 5)),
            new(new Vector3(-0.1f, 2 * h, -h), new Vector3(0.1f, 3, h)),
        };
        var ear = new Vector3(5, 1.7f, -2);
        var source = new Vector3(-5, 1.5f, 2);
        var min = new float[3];
        var max = new float[3];
        var apertures = new BoundingBox[2];
        var leaves = new BoundingBox[2];

        float Through(float open, bool cell = false) =>
            Level(
                ctx =>
                {
                    foreach (var w in walls)
                        AddBox(ctx, w, AcousticMaterial.Metal);
                    if (cell)
                    {
                        AddBox(ctx, new BoundingBox(doorAt - h, doorAt + h), AcousticMaterial.Door);
                        return;
                    }
                    var n = Doors.Boxes(
                        new Doorway(
                            new BoundingBox(
                                new Vector3(-h, -h, -Doors.Thickness / 2),
                                new Vector3(h, h, Doors.Thickness / 2)
                            ),
                            2,
                            0,
                            0
                        ),
                        open,
                        blockToFrame,
                        apertures,
                        leaves
                    );
                    Check(n == 2, "door aligned");
                    for (var i = 0; i < n; i++)
                    {
                        Doors.ToEngine(leaves[i], min, max);
                        var id = Native.ra_object_add(ctx, min, max, (uint)AcousticMaterial.Door);
                        Check(id != uint.MaxValue, "object added");
                        Doors.ToEngine(apertures[i], min, max);
                        Native.ra_object_aperture(ctx, id, min, max);
                        Native.ra_object_enabled(ctx, id, open < 1 ? 1u : 0u);
                    }
                },
                Engine(ear),
                Engine(source)
            );

        var ratios = new[] { 1f, 0.75f, 0.5f, 0.25f, 0f };
        var levels = ratios.Select(r => Through(r)).ToArray();
        var before = Through(0, cell: true);
        Console.WriteLine(
            "  "
                + string.Join(
                    "   ",
                    ratios.Select((r, i) => $"open {r:0.00} {levels[i] - levels[0], 6:0.0}")
                )
                + $"   closed whole cell (before) {before - levels[0], 6:0.0}"
        );
        for (var i = 1; i < levels.Length; i++)
            Check(
                levels[i] < levels[i - 1],
                $"open {ratios[i]}: quieter than open {ratios[i - 1]}"
            );
        Check(levels[^1] < levels[0] - 10, "the shut door muffles by more than 10 dB");
    }

    /// <summary>
    /// A sliding door's own sound as the door opens over a second: the game
    /// plays it from the middle of the door block, inside the leaves. In
    /// the rooms of <see cref="DoorLevels"/>, with the ear in one of them,
    /// the sound must come within 3 dB of its level through the open door
    /// in 150 ms (a tick and a half): the leaves held it back 0.3 s, until
    /// they had parted, before the plugin moved it out of the doorway.
    /// </summary>
    private static void DoorSound()
    {
        Console.WriteLine("A sliding door's own sound as it opens:");
        var h = LargeGrid / 2;
        var orientation = new MyBlockOrientation(
            Base6Directions.Direction.Right,
            Base6Directions.Direction.Up
        );
        orientation.GetMatrix(out var rotation);
        var doorAt = new Vector3(0, h, 0);
        var blockToFrame = (MatrixD)(rotation * Matrix.CreateTranslation(doorAt));
        var walls = new List<BoundingBox>
        {
            new(new Vector3(-10, -0.2f, -5), new Vector3(10, 0, 5)),
            new(new Vector3(-10, 3, -5), new Vector3(10, 3.2f, 5)),
            new(new Vector3(-10.2f, 0, -5), new Vector3(-10, 3, 5)),
            new(new Vector3(10, 0, -5), new Vector3(10.2f, 3, 5)),
            new(new Vector3(-10, 0, -5.2f), new Vector3(10, 3, -5)),
            new(new Vector3(-10, 0, 5), new Vector3(10, 3, 5.2f)),
            new(new Vector3(-0.1f, 0, -5), new Vector3(0.1f, 3, -h)),
            new(new Vector3(-0.1f, 0, h), new Vector3(0.1f, 3, 5)),
            new(new Vector3(-0.1f, 2 * h, -h), new Vector3(0.1f, 3, h)),
        };
        var ear = new Vector3(5, 1.7f, -2);
        var doorway = new Doorway(
            new BoundingBox(
                new Vector3(-h, -h, -Doors.Thickness / 2),
                new Vector3(h, h, Doors.Thickness / 2)
            ),
            2,
            0,
            0
        );
        var apertures = new BoundingBox[2];
        var leaves = new BoundingBox[2];
        Doors.Boxes(doorway, 0, blockToFrame, apertures, leaves);
        var at = doorAt;
        foreach (var a in apertures)
            at = Doors.OutOfDoorway(a, at, ear);
        Check(
            at.X > Doors.Thickness / 2 && at.X < 0.5f,
            $"the sound moved out to the ear's side: {at}"
        );

        var path = Path.Combine(Path.GetTempPath(), $"geometry-tests-{Environment.ProcessId}.wav");
        File.Delete(path);
        var ctx = Native.ra_create(1, 20, 1, Encoding.UTF8.GetBytes(path + "\0"));
        Check(ctx != IntPtr.Zero, "engine started");
        Native.ra_ear(ctx, 0, 0, 0);
        Native.ra_geometry_begin(ctx);
        foreach (var w in walls)
            AddBox(ctx, w, AcousticMaterial.Metal);
        var (min, max) = (new float[3], new float[3]);
        var ids = new uint[2];
        for (var i = 0; i < 2; i++)
        {
            Doors.ToEngine(leaves[i], min, max);
            ids[i] = Native.ra_object_add(ctx, min, max, (uint)AcousticMaterial.Door);
            Doors.ToEngine(apertures[i], min, max);
            Native.ra_object_aperture(ctx, ids[i], min, max);
        }
        Native.ra_geometry_commit(ctx);
        var e = Engine(ear);
        Native.ra_listener(ctx, new[] { e.X, e.Y, e.Z }, 0, 0, 0);
        var seed = 5u;
        var noise = new float[48000 * 3];
        for (var k = 0; k < noise.Length; k++)
        {
            seed = seed * 1664525 + 1013904223;
            noise[k] = ((seed >> 8) / (float)(1 << 24) - 0.5f) * 0.3f;
        }
        var clip = Native.ra_clip_create(ctx, noise, (uint)noise.Length, 48000);
        var s = Engine(at);
        var src = Native.ra_source_add(ctx, new[] { s.X, s.Y, s.Z }, 1);
        Thread.Sleep(1000);
        Native.ra_play(ctx, src, 0, clip, 1, 1);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 2.5)
        {
            var r = Math.Min(1f, (float)clock.Elapsed.TotalSeconds);
            Doors.Boxes(doorway, r, blockToFrame, apertures, leaves);
            for (var i = 0; i < 2; i++)
            {
                Doors.ToEngine(leaves[i], min, max);
                Native.ra_object_set(ctx, ids[i], min, max);
            }
            Thread.Sleep(16);
        }
        Native.ra_destroy(ctx);

        var wav = File.ReadAllBytes(path);
        File.Delete(path);
        var samples = new float[(wav.Length - 44) / 4];
        Buffer.BlockCopy(wav, 44, samples, 0, samples.Length * 4);
        // 20 ms windows of both channels
        const int Window = 960;
        var levels = new List<double>();
        for (var k = 0; k + 2 * Window <= samples.Length; k += 2 * Window)
        {
            double sum = 0;
            for (var j = 0; j < 2 * Window; j++)
                sum += (double)samples[k + j] * samples[k + j];
            levels.Add(10 * Math.Log10(sum / Window + 1e-20));
        }
        var open = levels.Skip(levels.Count - 25).Average();
        var first = levels.FindIndex(x => x > -100);
        var near = levels.FindIndex(x => x > open - 3);
        var ms = (near - first) * 20;
        Console.WriteLine($"  within 3 dB of the open door's level {ms} ms after it starts");
        Check(first >= 0 && ms <= 150, $"the door's sound heard at once, not {ms} ms late");
    }

    private static Vector3 Engine(Vector3 game) => new(game.X, -game.Z, game.Y);

    private static void AddBox(IntPtr ctx, BoundingBox box, AcousticMaterial material)
    {
        var (min, max) = (new float[3], new float[3]);
        Doors.ToEngine(box, min, max);
        Native.ra_geometry_add_box(ctx, min, max, (uint)material);
    }

    /// <summary>RMS level (dB) the engine renders at the listener from a noise source, over the last second of two.</summary>
    private static float Level(
        List<ConvexHull> solids,
        Vector3 ear,
        Vector3 source,
        float reflection = 1
    ) =>
        Level(
            ctx =>
            {
                foreach (var s in solids)
                {
                    var v = s.Vertices.SelectMany(p => new[] { p.X, p.Y, p.Z }).ToArray();
                    var i = s.Triangles.Select(x => (uint)x).ToArray();
                    Native.ra_geometry_add_mesh(
                        ctx,
                        v,
                        (uint)s.Vertices.Length,
                        i,
                        (uint)i.Length,
                        0
                    );
                }
            },
            ear,
            source,
            reflection
        );

    /// <summary>The level with the geometry and objects <paramref name="build"/> adds (engine coordinates), everything made of metal reflecting <paramref name="reflection"/> of what it reflects as measured.</summary>
    private static float Level(
        Action<IntPtr> build,
        Vector3 ear,
        Vector3 source,
        float reflection = 1
    )
    {
        var path = Path.Combine(Path.GetTempPath(), $"geometry-tests-{Environment.ProcessId}.wav");
        File.Delete(path);
        var ctx = Native.ra_create(1, 20, 1, Encoding.UTF8.GetBytes(path + "\0"));
        Check(ctx != IntPtr.Zero, "engine started");
        Native.ra_ear(ctx, 0, 0, 0);
        Native.ra_material_reflection(ctx, (uint)AcousticMaterial.Metal, reflection);
        Native.ra_geometry_begin(ctx);
        build(ctx);
        Native.ra_geometry_commit(ctx);
        Native.ra_listener(ctx, new[] { ear.X, ear.Y, ear.Z }, 0, 0, 0);
        var seed = 5u;
        var noise = new float[48000];
        for (var k = 0; k < noise.Length; k++)
        {
            seed = seed * 1664525 + 1013904223;
            noise[k] = ((seed >> 8) / (float)(1 << 24) - 0.5f) * 0.3f;
        }
        var clip = Native.ra_clip_create(ctx, noise, (uint)noise.Length, 48000);
        var src = Native.ra_source_add(ctx, new[] { source.X, source.Y, source.Z }, 1);
        Thread.Sleep(300);
        Native.ra_play(ctx, src, 0, clip, 1, 1);
        Thread.Sleep(2000);
        Native.ra_destroy(ctx);

        var wav = File.ReadAllBytes(path);
        File.Delete(path);
        var samples = new float[(wav.Length - 44) / 4];
        Buffer.BlockCopy(wav, 44, samples, 0, samples.Length * 4);
        var last = samples.Skip(Math.Max(0, samples.Length - 96000)).ToArray();
        var energy = last.Sum(x => (double)x * x) / Math.Max(1, last.Length);
        return (float)(10 * Math.Log10(Math.Max(energy, 1e-20)));
    }

    /// <summary>A topology's pieces in a large grid cell at the origin, as the plugin places them.</summary>
    private static List<ConvexHull> Placed(MyCubeTopology t, MyBlockOrientation o)
    {
        o.GetMatrix(out var rotation);
        return BlockShapes
            .Topology(t)
            .Select(h => h.Transformed(rotation * Matrix.CreateScale(LargeGrid / 2)))
            .ToList();
    }

    private static ConvexHull WholeCell()
    {
        var h = LargeGrid / 2;
        return ConvexHull.Of(new BoundingBox(new Vector3(-h), new Vector3(h)).GetCorners());
    }

    /// <summary>The point of the cell farthest from the solid, and that distance (lower bound).</summary>
    private static (Vector3 point, float clear) FreestPoint(List<ConvexHull> pieces)
    {
        var best = (point: Vector3.Zero, clear: float.MinValue);
        const int n = 20;
        for (var x = 0; x < n; x++)
        for (var y = 0; y < n; y++)
        for (var z = 0; z < n; z++)
        {
            var p = (new Vector3(x, y, z) + 0.5f) / n * LargeGrid - LargeGrid / 2;
            // Distance to a convex piece from outside: at least the largest face distance
            var clear = pieces.Min(h => h.Faces.Max(f => f.DotCoordinate(p)));
            if (clear > best.clear)
                best = (p, clear);
        }
        return best;
    }

    private static Vector3 Centroid(List<ConvexHull> pieces)
    {
        var all = pieces.SelectMany(h => h.Vertices).ToList();
        return all.Aggregate(Vector3.Zero, (a, b) => a + b) / all.Count;
    }

    private static IEnumerable<MyBlockOrientation> Orientations()
    {
        foreach (var f in Base6Directions.EnumDirections)
        foreach (var u in Base6Directions.EnumDirections)
        {
            if (Base6Directions.GetAxis(f) != Base6Directions.GetAxis(u))
                yield return new MyBlockOrientation(f, u);
        }
    }

    private static bool Closed(ConvexHull h)
    {
        var edges = new Dictionary<(int, int), int>();
        for (var i = 0; i < h.Triangles.Length; i += 3)
        for (var k = 0; k < 3; k++)
        {
            var e = (h.Triangles[i + k], h.Triangles[i + (k + 1) % 3]);
            edges[e] = edges.TryGetValue(e, out var c) ? c + 1 : 1;
        }
        return edges.All(kv => kv.Value == 1 && edges.ContainsKey((kv.Key.Item2, kv.Key.Item1)));
    }

    private static float Sampled(ConvexHull[] pieces)
    {
        const int n = 40;
        var inside = 0;
        for (var x = 0; x < n; x++)
        for (var y = 0; y < n; y++)
        for (var z = 0; z < n; z++)
        {
            var p = (new Vector3(x, y, z) + 0.5f) / n * 2 - 1;
            if (pieces.Any(h => h.Contains(p)))
                inside++;
        }
        return 8f * inside / (n * n * n);
    }

    private static string Metadata(string key) =>
        typeof(Program)
            .Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(a => a.Key == key)
            .Value;
}
