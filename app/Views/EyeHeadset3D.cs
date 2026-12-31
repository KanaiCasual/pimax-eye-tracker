// The live view's 3D headset (EyeLiveView, "3D view"): what the eye tracking model says the eyes do, on a low-poly
// headset with angled corners and a nose notch. WPF's own Viewport3D, no extra library.
using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using DreamAirEye.Eye;

namespace DreamAirEye.Views
{
    /// <summary>One eye as the 3D view shows it: gaze in degrees (+yaw right, +pitch up), the rest 0..1. Never NaN.</summary>
    public struct EyeHeadsetEye
    {
        public bool Seen, Unsure;
        public double Yaw, Pitch, Open, Squint, Wide, BrowUp, BrowDown, Pupil, Confidence;
    }

    /// <summary>A snapshot mapped for the 3D view (<see cref="From"/>).</summary>
    public sealed class EyeHeadsetState
    {
        public EyeHeadsetEye Left, Right;
        /// <summary>The combined gaze that is sent: there is one as long as either eye is seen (a wink still has it).</summary>
        public bool HasCombined;
        public double CombinedYaw, CombinedPitch;

        public static EyeHeadsetState From(EyeLiveSnapshot s)
        {
            var o = s.Out;
            var v = new EyeHeadsetState
            {
                Left = Eye(!s.NoModel && s.InputL != null && s.RawL.Present, s.RawL, s.CalL, o.OpenL, o.SquintL, o.WideL, o.PupilL, o.ConfL),
                Right = Eye(!s.NoModel && s.InputR != null && s.RawR.Present, s.RawR, s.CalR, o.OpenR, o.SquintR, o.WideR, o.PupilR, o.ConfR),
            };
            v.HasCombined = o.GazeValid && (v.Left.Seen || v.Right.Seen);
            if (v.HasCombined) { v.CombinedYaw = Number(o.CombinedYaw); v.CombinedPitch = Number(o.CombinedPitch); }
            return v;
        }

        /// <summary>The eye's own calibrated prediction, else the model's degrees. Not the gaze as sent: that can be the other eye's
        /// (borrowed, or blending back after it) or one shared by both (fused mode), and the rails compare the two eyes.</summary>
        static EyeHeadsetEye Eye(bool seen, EyeRaw raw, EyePred cal, float open, float squint, float wide, float pupil, float conf)
        {
            var e = new EyeHeadsetEye { Seen = seen, Pupil = .5 };
            if (!seen) return e;
            e.Yaw = Number(cal.Present ? cal.Yaw : raw.YawDeg);
            e.Pitch = Number(cal.Present ? cal.Pitch : raw.PitchDeg);
            e.Open = Unit(open); e.Squint = Unit(squint); e.Wide = Unit(wide); e.Confidence = Unit(conf);
            if (cal.Present) { e.BrowUp = Unit(cal.BrowUp); e.BrowDown = Unit(cal.BrowDown); }
            if (!float.IsNaN(pupil)) e.Pupil = Unit(pupil);
            // The model's own certainty, not Confidence: that is multiplied by how open the lid is, so it falls in every blink and
            // squint. On the user's recordings an open eye is below .4 in under 1 % of the frames.
            e.Unsure = e.Open >= .5 && EyePost.Certainty(raw.LogVar, UnsureLogvar) < .4;
            return e;
        }

        /// <summary>The log-variance where certainty is 0: the gate's default (EyeConfig.GateLogvarAbs).</summary>
        static readonly double UnsureLogvar = new EyeConfig().GateLogvarAbs;
        static double Number(double v) => double.IsNaN(v) || double.IsInfinity(v) ? 0 : v;
        static double Unit(double v) => Math.Max(0, Math.Min(1, Number(v)));
    }

    /// <summary>
    /// The headset: a shell frame with two lens tubes, each eye a ball with a cut-gem iris, a pupil and two half-dome lids that
    /// only rotate, a brow over it and its confidence in a slot under it; the combined gaze in a window between the lenses; rails
    /// below (left and right) and beside (up and down) comparing where the eyes point. Every part has its own depth, so nothing
    /// runs through anything else. The meshes and materials are frozen and shared; <see cref="Set"/> only moves parts, swaps
    /// materials and hides parts (no material).
    /// </summary>
    public sealed class EyeHeadset3D : Grid
    {
        const double Lens = 1.42, LidScale = .925, Deg = 180 / Math.PI;
        const double YawTravel = 2.05, YawRange = 35, PitchTravel = 1.1, PitchRange = 25;
        /// <summary>The openness under which the lids cover the pupil.</summary>
        const double ShutBelow = .2;
        static Parts shared;
        Point leftLook, rightLook;

        readonly OrthographicCamera camera = new OrthographicCamera();
        readonly Parts parts;
        readonly Eye left, right;
        readonly Rail yaw, pitch;
        readonly GeometryModel3D gem;
        readonly TranslateTransform3D gemAt = new TranslateTransform3D(0, 1.36, 0);

        public EyeHeadset3D()
        {
            parts = shared ?? (shared = new Parts());
            var scene = new Model3DGroup();
            // three.js lights the mockup in linear light, WPF in sRGB: these give the same face brightness (front .96, top .91, sides .68..82).
            scene.Children.Add(new AmbientLight(Color.FromRgb(0xAD, 0xAD, 0xAD)));
            scene.Children.Add(new DirectionalLight(Color.FromRgb(0x62, 0x62, 0x62), new Vector3D(3, -5, -6)));
            scene.Children.Add(parts.Frame);
            left = new Eye(scene, parts, -1);
            right = new Eye(scene, parts, 1);
            gem = Model(scene, parts.WindowGem, gemAt);
            var below = new Model3DGroup { Transform = new TranslateTransform3D(0, -1.90, 0) };
            var beside = new Model3DGroup { Transform = Then(new RotateTransform3D(new AxisAngleRotation3D(new Vector3D(0, 0, 1), 90)), new TranslateTransform3D(3.54, .12, 0)) };
            yaw = new Rail(below, parts, YawTravel, YawRange);
            pitch = new Rail(beside, parts, PitchTravel, PitchRange);
            scene.Children.Add(below); scene.Children.Add(beside);

            camera.LookDirection = -parts.Back;
            camera.UpDirection = parts.Up;
            camera.Position = (Point3D)(parts.Back * 14 + parts.Right * parts.Content.X + parts.Up * parts.Content.Y);
            camera.Width = parts.Content.Width;
            var viewport = new Viewport3D { Camera = camera, IsHitTestVisible = false, ClipToBounds = true };
            viewport.Children.Add(new ModelVisual3D { Content = scene });
            Children.Add(viewport);
            AutomationProperties.SetName(this, "3D view of the eyes");
            Set(new EyeHeadsetState());
        }

        /// <summary>The whole headset, with room for raised brows, centred at any shape.</summary>
        protected override Size ArrangeOverride(Size size)
        {
            if (size.Width > 0 && size.Height > 0)
                camera.Width = Math.Max(parts.Content.Width + .144, (parts.Content.Height + .102) * size.Width / size.Height);
            return base.ArrangeOverride(size);
        }

        public void Set(EyeHeadsetState s)
        {
            // behind a shut lid the model's gaze wanders: the eye and its pointers stay where it last looked
            EyeHeadsetEye l = s.Left, r = s.Right;
            if (l.Seen && l.Open < ShutBelow) { l.Yaw = leftLook.X; l.Pitch = leftLook.Y; } else leftLook = new Point(l.Yaw, l.Pitch);
            if (r.Seen && r.Open < ShutBelow) { r.Yaw = rightLook.X; r.Pitch = rightLook.Y; } else rightLook = new Point(r.Yaw, r.Pitch);
            left.Set(parts, l);
            right.Set(parts, r);
            yaw.Set(parts, s, l.Yaw, r.Yaw, s.CombinedYaw);
            pitch.Set(parts, s, l.Pitch, r.Pitch, s.CombinedPitch);
            Show(gem, s.HasCombined ? parts.White : null);
            gemAt.OffsetX = .29 * Clamp(s.CombinedYaw / YawRange);
            gemAt.OffsetY = 1.36 + .19 * Clamp(s.CombinedPitch / PitchRange);
        }

        static double Clamp(double v) => Math.Max(-1, Math.Min(1, v));
        static double Lerp(double a, double b, double t) => a + (b - a) * t;
        static void Show(GeometryModel3D part, Material m) => part.Material = m;

        static GeometryModel3D Model(Model3DGroup parent, MeshGeometry3D mesh, Transform3D transform = null)
        {
            var m = new GeometryModel3D { Geometry = mesh };
            if (transform != null) m.Transform = transform;
            parent.Children.Add(m);
            return m;
        }

        static Transform3DGroup Then(params Transform3D[] steps)
        {
            var g = new Transform3DGroup();
            foreach (var t in steps) g.Children.Add(t);
            return g;
        }

        /// <summary>One lens's moving parts.</summary>
        sealed class Eye
        {
            readonly int side;
            readonly AxisAngleRotation3D pitch = Axis(1, 0, 0), yaw = Axis(0, 1, 0), upperTurn = Axis(1, 0, 0), lowerTurn = Axis(1, 0, 0), browTilt = Axis(0, 0, 1);
            readonly ScaleTransform3D lids = new ScaleTransform3D(), pupilSize = new ScaleTransform3D(), fillSize = new ScaleTransform3D(.8, .062, .02);
            readonly TranslateTransform3D browAt, fillAt;
            readonly GeometryModel3D globe, irisA, irisB, pupil, upper, lower, lash, brow, warn, fill;

            static AxisAngleRotation3D Axis(double x, double y, double z) => new AxisAngleRotation3D(new Vector3D(x, y, z), 0);

            public Eye(Model3DGroup scene, Parts p, int side)
            {
                this.side = side;
                var eye = new Model3DGroup { Transform = Then(new ScaleTransform3D(LidScale, LidScale, LidScale), new TranslateTransform3D(side * Lens, 0, -.12)) };
                var lidded = new Model3DGroup { Transform = lids };
                var look = new Model3DGroup { Transform = Then(new RotateTransform3D(pitch), new RotateTransform3D(yaw)) };
                var up = new Model3DGroup { Transform = new RotateTransform3D(upperTurn) };
                var low = new Model3DGroup { Transform = new RotateTransform3D(lowerTurn) };
                eye.Children.Add(lidded); lidded.Children.Add(look); lidded.Children.Add(up); lidded.Children.Add(low);
                globe = Model(look, p.Globe);
                irisA = Model(look, p.IrisA);
                irisB = Model(look, p.IrisB);
                pupil = Model(look, p.Disc, Then(pupilSize, new TranslateTransform3D(0, 0, p.IrisZ + .010)));
                upper = Model(up, p.Dome);
                lower = Model(low, p.Dome);
                lash = Model(up, p.Lash);
                scene.Children.Add(eye);
                browAt = new TranslateTransform3D(side * Lens, 1.44, .16);
                brow = Model(scene, p.Brow, Then(new RotateTransform3D(browTilt), browAt));
                warn = Model(scene, side < 0 ? p.WarnLeft : p.WarnRight);
                fillAt = new TranslateTransform3D(side * Lens, -1.39, .022);
                fill = Model(scene, p.Box, Then(fillSize, fillAt));
            }

            public void Set(Parts p, EyeHeadsetEye e)
            {
                Material colour = side < 0 ? p.Purple : p.Teal, skin = e.Seen ? side < 0 ? p.SkinLeft : p.SkinRight : null;
                Show(globe, e.Seen ? p.Sclera : null);
                Show(irisA, e.Seen ? e.Unsure ? side < 0 ? p.DullLeft : p.DullRight : colour : null);
                Show(irisB, e.Seen ? e.Unsure ? side < 0 ? p.DullLeft : p.DullRight : side < 0 ? p.PurpleCut : p.TealCut : null);
                Show(pupil, e.Seen ? p.Black : null);
                Show(upper, skin); Show(lower, skin);
                lash.Material = lash.BackMaterial = e.Seen ? p.Black : null;
                Show(brow, e.Seen ? colour : null);
                Show(warn, e.Seen && e.Unsure ? p.Warning : null);
                Show(fill, e.Seen && e.Confidence > .01 ? colour : null);
                if (!e.Seen) return;
                // the elevation of each lid's edge in degrees; equal when shut (the mockup's lidAngles)
                double openUp = Lerp(36, 14, e.Squint) + 20 * e.Wide, openLow = Lerp(-32, -9, e.Squint) - 4 * e.Wide;
                upperTurn.Angle = -Lerp(-10, openUp, e.Open);
                lowerTurn.Angle = 180 - Lerp(-10, openLow, e.Open);
                // pitch about X first, then yaw about Y
                pitch.Angle = -e.Pitch;
                yaw.Angle = e.Yaw;
                lids.ScaleX = 1 - .12 * e.Squint + .03 * e.Wide;
                pupilSize.ScaleX = pupilSize.ScaleY = Lerp(.125, .345, e.Pupil);
                browAt.OffsetY = 1.44 + .37 * e.BrowUp - .05 * e.BrowDown;
                browTilt.Angle = side * .36 * Deg * e.BrowDown;
                fillSize.ScaleX = .8 * e.Confidence;
                fillAt.OffsetX = side * Lens - .4 + .4 * e.Confidence;
            }
        }

        /// <summary>A rail's pointers: each eye's jaw in its own row of the slot, the combined gaze's diamond between them.</summary>
        sealed class Rail
        {
            readonly double travel, range;
            readonly TranslateTransform3D leftAt = new TranslateTransform3D(), rightAt = new TranslateTransform3D(), bothAt = new TranslateTransform3D();
            readonly GeometryModel3D left, right, both;

            public Rail(Model3DGroup rail, Parts p, double travel, double range)
            {
                this.travel = travel; this.range = range;
                rail.Children.Add(travel == YawTravel ? p.YawRail : p.PitchRail);
                left = Model(rail, p.JawLeft, leftAt);
                right = Model(rail, p.JawRight, rightAt);
                both = Model(rail, p.RailGem, bothAt);
            }

            public void Set(Parts p, EyeHeadsetState s, double l, double r, double combined)
            {
                Show(left, s.Left.Seen ? p.Purple : null);
                Show(right, s.Right.Seen ? p.Teal : null);
                Show(both, s.HasCombined ? p.White : null);
                leftAt.OffsetX = travel * Clamp(l / range);
                rightAt.OffsetX = travel * Clamp(r / range);
                bothAt.OffsetX = travel * Clamp(combined / range);
            }
        }

        /// <summary>The frozen meshes and materials every instance shares, built once.</summary>
        sealed class Parts
        {
            public readonly Model3DGroup Frame, YawRail, PitchRail;
            public readonly MeshGeometry3D Globe, IrisA, IrisB, Disc, Dome, Lash, Brow, WarnLeft, WarnRight, Box, WindowGem, JawLeft, JawRight, RailGem;
            public readonly double IrisZ = Math.Cos(28 / Deg);
            public readonly Material Purple = Unlit(0xBB86FC), Teal = Unlit(0x03DAC6), White = Unlit(0xE1E1E1), Warning = Unlit(0xCF6679), Black = Unlit(0x121212),
                PurpleCut = Unlit(0xA66EF5), TealCut = Unlit(0x02B8A7), DullLeft = Unlit(0x5B5266), DullRight = Unlit(0x42605D),
                Sclera = Lit(0xE1E1E1), SkinLeft = Lit(0x55416E), SkinRight = Lit(0x1F5F58);
            /// <summary>The camera's axes (towards the viewer, right, up) and the headset's bounds across and up them.</summary>
            public readonly Vector3D Back, Right, Up;
            public readonly Rect Content;

            // The frame: a chamfered outline with a nose notch, outer and inner corner by corner.
            static readonly Point[] Outer = Points(-2.28, 1.60, 2.28, 1.60, 3.08, .82, 3.08, -.58, 2.30, -1.52, .66, -1.52, .36, -1.06, -.36, -1.06, -.66, -1.52, -2.30, -1.52, -3.08, -.58, -3.08, .82);
            static readonly Point[] Inner = Points(-2.17, 1.34, 2.17, 1.34, 2.82, .71, 2.82, -.49, 2.19, -1.26, .80, -1.26, .50, -.80, -.50, -.80, -.80, -1.26, -2.19, -1.26, -2.82, -.49, -2.82, .71);

            public Parts()
            {
                var shell = new Soup(); var side = new Soup(); var edge = new Soup(); var rim = new Soup(); var strap = new Soup(); var recess = new Soup();
                var tick = new Soup();

                // shell: one closed frame, its lighter front edge, and the outside sloping back so each edge catches the light on its own
                shell.Ring(Outer, Inner, -.54, 0);
                for (int i = 0; i < Outer.Length; i++)
                {
                    Point a = Outer[i], b = Outer[(i + 1) % Outer.Length];
                    side.Quad(P(a, -.02), P(b, -.02), new Point3D(b.X * 1.035, b.Y * 1.035, -.56), new Point3D(a.X * 1.035, a.Y * 1.035, -.56));
                }
                edge.Ring(Outer, Array.ConvertAll(Outer, p => new Point(p.X * .982, p.Y * .966)), 0, .03);
                // what holds the lenses: a bridge and two side arms, ending inside the tubes' walls
                shell.Cube(0, .12, -.28, .46, .26, .30);
                foreach (int s in new[] { -1, 1 }) shell.Cube(s * 2.74, .12, -.28, .30, .26, .30);
                // strap: a dark band behind everything
                var band = Points(-3.02, -.56, -2.86, -1.15, -2.2, -1.6, -1.1, -1.8, 1.1, -1.8, 2.2, -1.6, 2.86, -1.15, 3.02, -.56);
                for (int i = 1; i < band.Length; i++)
                {
                    double dx = band[i].X - band[i - 1].X, dz = band[i].Y - band[i - 1].Y;
                    strap.Cube((band[i].X + band[i - 1].X) / 2, .12, (band[i].Y + band[i - 1].Y) / 2, .10, .34, Math.Sqrt(dx * dx + dz * dz) + .03, Math.Atan2(dx, dz));
                }
                // lens tubes with a blank socket behind, and the confidence slot in the shell's lower edge
                foreach (int s in new[] { -1, 1 })
                {
                    double x = s * Lens;
                    rim.Ring(Ngon(1.23, 20, x), Ngon(1.11, 20, x), -.50, .10);
                    var back = Ngon(1.18, 20, x);
                    for (int i = 0; i < back.Length; i++) recess.Tri(new Point3D(x, 0, -.49), P(back[i], -.49), P(back[(i + 1) % back.Length], -.49));
                    recess.Plate(Chamfer(.46, .065, .04, x, -1.39), .002, .010);
                }
                // the combined gaze's window, set in the frame's top edge between the lenses
                shell.Plate(Chamfer(.46, .36, .13, 0, 1.36), -.10, .06);
                edge.Ring(Chamfer(.46, .36, .13, 0, 1.36), Chamfer(.41, .31, .115, 0, 1.36), .06, .09);
                recess.Plate(Chamfer(.41, .31, .115, 0, 1.36), .061, .073);
                tick.Cube(0, 1.36, .078, .30, .014, .006);
                tick.Cube(0, 1.36, .078, .014, .22, .006);
                // the posts the rails sit on
                foreach (int s in new[] { -1, 1 })
                {
                    side.Cube(s * 1.7, -1.60, -.16, .30, .18, .16);
                    side.Cube(3.21, .12 + s * .48, -.16, .30, .24, .16);
                }

                Material shellPaint = Lit(0x4A4A4A), recessPaint = Unlit(0x101010);
                Frame = Group(shell.Model(shellPaint), side.Model(Lit(0x3A3A3A), true), edge.Model(Lit(0x757575)), rim.Model(Lit(0x8C8C8C)),
                              strap.Model(Lit(0x2A2A2A)), recess.Model(recessPaint), tick.Model(Unlit(0x575757)));

                // rails: the casting, its slot and five ticks, along x (the pitch rail is turned upright)
                Model3DGroup Track(double travel, out Soup casting)
                {
                    var body = casting = new Soup(); var slot = new Soup(); var ticks = new Soup(); var middle = new Soup();
                    body.Plate(Chamfer(travel + .28, .235, .11), -.10, .06);
                    slot.Plate(Chamfer(travel + .20, .185, .08), .061, .073);
                    foreach (double f in new[] { -1, -.5, 0, .5, 1 }) (f == 0 ? middle : ticks).Cube(f * travel, 0, .078, .022, f == 0 ? .30 : .07, .008);
                    return Group(body.Model(shellPaint), slot.Model(recessPaint), ticks.Model(Unlit(0x575757)), middle.Model(Unlit(0x757575)));
                }
                YawRail = Track(YawTravel, out var below);
                PitchRail = Track(PitchTravel, out var beside);

                // eyes: a ball open at the front, a cut-gem iris in two tones, a pupil and two half domes
                double cut = 28 / Deg, iris = Math.Sin(cut);
                Globe = Sphere(1, 7, cut, Math.PI - cut, p => new Point3D(p.X, -p.Z, p.Y)); // the pole to the front
                var a1 = new Soup(); var a2 = new Soup(); var disc = new Soup();
                for (int i = 0; i < 12; i++)
                {
                    double a = i * Math.PI / 6, b = (i + 1) * Math.PI / 6;
                    (i % 2 == 0 ? a1 : a2).Tri(new Point3D(0, 0, IrisZ), new Point3D(iris * Math.Cos(a), iris * Math.Sin(a), IrisZ), new Point3D(iris * Math.Cos(b), iris * Math.Sin(b), IrisZ));
                    disc.Tri(new Point3D(), new Point3D(Math.Cos(a), Math.Sin(a), 0), new Point3D(Math.Cos(b), Math.Sin(b), 0));
                }
                IrisA = a1.Mesh(); IrisB = a2.Mesh(); Disc = disc.Mesh();
                Dome = Sphere(1.106, 5, 0, Math.PI / 2, p => p);
                // the lash line along the lid's edge, over the dome's front half, segment for segment
                var seam = new Soup();
                for (int i = 0; i < 12; i++)
                {
                    double a = i * Math.PI / 12, b = (i + 1) * Math.PI / 12;
                    double x0 = 1.122 * Math.Cos(a), z0 = 1.122 * Math.Sin(a), x1 = 1.122 * Math.Cos(b), z1 = 1.122 * Math.Sin(b);
                    seam.Quad(new Point3D(x0, -.030, z0), new Point3D(x0, .023, z0), new Point3D(x1, .023, z1), new Point3D(x1, -.030, z1));
                }
                Lash = seam.Mesh();
                var brow = new Soup();
                brow.Plate(Points(-.58, -.075, -.50, .045, -.22, .105, .22, .105, .50, .045, .58, -.075, .43, -.085, .18, -.030, -.18, -.030, -.43, -.085), 0, .09);
                Brow = brow.Mesh();

                // warning brackets beside each lens
                MeshGeometry3D Brackets(double x)
                {
                    var w = new Soup();
                    foreach (int s in new[] { -1, 1 })
                    {
                        w.Cube(x + s * 1.3, 0, .32, .09, 1.1, .04);
                        foreach (int y in new[] { -1, 1 }) w.Cube(x + s * 1.1675, y * .505, .32, .175, .09, .04); // up to the bar, not into it
                    }
                    return w.Mesh();
                }
                WarnLeft = Brackets(-Lens); WarnRight = Brackets(Lens);

                var box = new Soup(); box.Cube(0, 0, 0, 1, 1, 1); Box = box.Mesh();
                var window = new Soup(); window.Plate(Points(0, -.085, .085, 0, 0, .085, -.085, 0), .086, .126); WindowGem = window.Mesh();
                // the jaws and the diamond stay inside the slot, each in its own row
                var jaw = Points(-.115, .172, .115, .172, .115, .115, 0, .062, -.115, .115);
                var l = new Soup(); l.Plate(jaw, .084, .124); JawLeft = l.Mesh();
                var r = new Soup(); r.Plate(Array.ConvertAll(jaw, p => new Point(-p.X, -p.Y)), .084, .124); JawRight = r.Mesh();
                var g = new Soup(); g.Plate(Points(0, -.062, .085, 0, 0, .062, -.085, 0), .084, .124); RailGem = g.Mesh();

                // The bounds in camera space of everything that stays put, the brackets, and the room raised brows take.
                Back = new Vector3D(1.7, 1.5, 14); Back.Normalize();
                Right = Vector3D.CrossProduct(new Vector3D(0, 1, 0), Back); Right.Normalize();
                Up = Vector3D.CrossProduct(Back, Right);
                double x0min = double.MaxValue, y0min = double.MaxValue, x1max = double.MinValue, y1max = double.MinValue;
                void Fit(Point3D p)
                {
                    double x = Vector3D.DotProduct((Vector3D)p, Right), y = Vector3D.DotProduct((Vector3D)p, Up);
                    x0min = Math.Min(x0min, x); x1max = Math.Max(x1max, x); y0min = Math.Min(y0min, y); y1max = Math.Max(y1max, y);
                }
                foreach (var soup in new[] { shell, side, edge, rim, strap, recess }) foreach (var p in soup.Points) Fit(p);
                foreach (var mesh in new[] { WarnLeft, WarnRight }) foreach (var p in mesh.Positions) Fit(p);
                foreach (var p in below.Points) Fit(new Point3D(p.X, p.Y - 1.90, p.Z));
                foreach (var p in beside.Points) Fit(new Point3D(3.54 - p.Y, .12 + p.X, p.Z));
                foreach (int s in new[] { -1, 1 })
                    foreach (double x in new[] { -.6, .6 }) foreach (double y in new[] { 1.2, 1.9 }) foreach (double z in new[] { .16, .25 }) Fit(new Point3D(s * Lens + x, y, z));
                Content = new Rect((x0min + x1max) / 2, (y0min + y1max) / 2, x1max - x0min, y1max - y0min); // X, Y: the centre
            }

            static Point3D P(Point p, double z) => new Point3D(p.X, p.Y, z);

            static Point[] Points(params double[] xy)
            {
                var p = new Point[xy.Length / 2];
                for (int i = 0; i < p.Length; i++) p[i] = new Point(xy[2 * i], xy[2 * i + 1]);
                return p;
            }

            static Point[] Chamfer(double w, double h, double c, double x = 0, double y = 0) =>
                Points(x - w + c, y - h, x + w - c, y - h, x + w, y - h + c, x + w, y + h - c, x + w - c, y + h, x - w + c, y + h, x - w, y + h - c, x - w, y - h + c);

            static Point[] Ngon(double r, int n, double x)
            {
                var p = new Point[n];
                for (int i = 0; i < n; i++) { double a = (i + .5) * 2 * Math.PI / n; p[i] = new Point(x + r * Math.Cos(a), r * Math.Sin(a)); }
                return p;
            }

            /// <summary>A band of a sphere (three.js SphereGeometry's vertices), 12 around, from <paramref name="from"/> down from the top pole.</summary>
            static MeshGeometry3D Sphere(double r, int rows, double from, double length, Func<Point3D, Point3D> turn)
            {
                Point3D At(int column, int row)
                {
                    double phi = column * Math.PI / 6, theta = from + length * row / rows;
                    return turn(new Point3D(-r * Math.Cos(phi) * Math.Sin(theta), r * Math.Cos(theta), r * Math.Sin(phi) * Math.Sin(theta)));
                }
                var s = new Soup();
                for (int y = 0; y < rows; y++)
                    for (int x = 0; x < 12; x++)
                    {
                        Point3D a = At(x + 1, y), b = At(x, y), c = At(x, y + 1), d = At(x + 1, y + 1);
                        if (y != 0 || from > 0) s.Tri(a, b, d);                  // at a pole one of the two has no area
                        if (y != rows - 1 || from + length < Math.PI - 1e-9) s.Tri(b, c, d);
                    }
                return s.Mesh();
            }

            static Model3DGroup Group(params GeometryModel3D[] models)
            {
                var g = new Model3DGroup();
                foreach (var m in models) g.Children.Add(m);
                g.Freeze();
                return g;
            }

            static SolidColorBrush Paint(int rgb)
            {
                var b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
                b.Freeze();
                return b;
            }

            static Material Lit(int rgb) { var m = new DiffuseMaterial(Paint(rgb)); m.Freeze(); return m; }

            /// <summary>The colour as it is, whatever the light: over black, because an emissive material alone adds to what is behind.</summary>
            static Material Unlit(int rgb)
            {
                var m = new MaterialGroup();
                m.Children.Add(new DiffuseMaterial(Brushes.Black));
                m.Children.Add(new EmissiveMaterial(Paint(rgb)));
                m.Freeze();
                return m;
            }
        }

        /// <summary>Triangles with their own three corners each, so every face is shaded flat. Counter-clockwise is the front.</summary>
        sealed class Soup
        {
            public readonly List<Point3D> Points = new List<Point3D>();

            public void Tri(Point3D a, Point3D b, Point3D c) { Points.Add(a); Points.Add(b); Points.Add(c); }
            public void Quad(Point3D a, Point3D b, Point3D c, Point3D d) { Tri(a, b, c); Tri(a, c, d); }

            /// <summary>A box of this size around a centre, turned about the y axis by <paramref name="turn"/> radians.</summary>
            public void Cube(double x, double y, double z, double w, double h, double d, double turn = 0)
            {
                double cos = Math.Cos(turn), sin = Math.Sin(turn);
                Point3D At(int i, int j, int k)
                {
                    double u = i * w / 2, v = k * d / 2;
                    return new Point3D(x + u * cos + v * sin, y + j * h / 2, z - u * sin + v * cos);
                }
                Quad(At(-1, -1, 1), At(1, -1, 1), At(1, 1, 1), At(-1, 1, 1));       // front
                Quad(At(1, -1, -1), At(-1, -1, -1), At(-1, 1, -1), At(1, 1, -1));   // back
                Quad(At(1, -1, 1), At(1, -1, -1), At(1, 1, -1), At(1, 1, 1));       // right
                Quad(At(-1, -1, -1), At(-1, -1, 1), At(-1, 1, 1), At(-1, 1, -1));   // left
                Quad(At(-1, 1, 1), At(1, 1, 1), At(1, 1, -1), At(-1, 1, -1));       // top
                Quad(At(-1, -1, -1), At(1, -1, -1), At(1, -1, 1), At(-1, -1, 1));   // bottom
            }

            static Point3D P(Point p, double z) => new Point3D(p.X, p.Y, z);
            static double Cross(Point a, Point b, Point c) => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

            static bool Clockwise(Point[] p)
            {
                double twice = 0;
                for (int i = 0; i < p.Length; i++) { Point a = p[i], b = p[(i + 1) % p.Length]; twice += a.X * b.Y - b.X * a.Y; }
                return twice < 0;
            }

            /// <summary>The wall along an edge from a to b, facing right of it.</summary>
            void Wall(Point a, Point b, double z0, double z1) => Quad(P(a, z0), P(b, z0), P(b, z1), P(a, z1));

            /// <summary>A simple polygon (either way round) extruded from z0 to z1: its faces by ear clipping, and its sides.</summary>
            public void Plate(Point[] outline, double z0, double z1)
            {
                var p = new List<Point>(outline);
                if (Clockwise(outline)) p.Reverse();
                for (int i = 0; i < p.Count; i++) Wall(p[i], p[(i + 1) % p.Count], z0, z1);
                while (p.Count >= 3)
                {
                    int ear = 0;
                    for (; ear < p.Count - 1; ear++)
                    {
                        Point a = p[(ear + p.Count - 1) % p.Count], b = p[ear], c = p[(ear + 1) % p.Count];
                        if (Cross(a, b, c) > 0 && !p.Exists(q => q != a && q != b && q != c && Cross(a, b, q) >= 0 && Cross(b, c, q) >= 0 && Cross(c, a, q) >= 0)) break;
                    }
                    Point u = p[(ear + p.Count - 1) % p.Count], v = p[ear], w = p[(ear + 1) % p.Count];
                    Tri(P(u, z1), P(v, z1), P(w, z1));
                    Tri(P(u, z0), P(w, z0), P(v, z0));
                    p.RemoveAt(ear);
                }
            }

            /// <summary>A frame with a hole: two outlines with matching corners, extruded from z0 to z1.</summary>
            public void Ring(Point[] outer, Point[] inner, double z0, double z1)
            {
                if (Clockwise(outer)) { outer = (Point[])outer.Clone(); inner = (Point[])inner.Clone(); Array.Reverse(outer); Array.Reverse(inner); }
                for (int i = 0; i < outer.Length; i++)
                {
                    int j = (i + 1) % outer.Length;
                    Quad(P(outer[i], z1), P(outer[j], z1), P(inner[j], z1), P(inner[i], z1));
                    Quad(P(outer[j], z0), P(outer[i], z0), P(inner[i], z0), P(inner[j], z0));
                    Wall(outer[i], outer[j], z0, z1);
                    Wall(inner[j], inner[i], z0, z1);
                }
            }

            public MeshGeometry3D Mesh()
            {
                var m = new MeshGeometry3D { Positions = new Point3DCollection(Points) };
                m.Freeze();
                return m;
            }

            public GeometryModel3D Model(Material material, bool twoSided = false)
            {
                var m = new GeometryModel3D(Mesh(), material);
                if (twoSided) m.BackMaterial = material;
                m.Freeze();
                return m;
            }
        }
    }
}
