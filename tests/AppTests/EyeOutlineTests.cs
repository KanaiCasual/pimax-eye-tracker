using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// The eye outline's geometry on drawn masks (no network): a tilted almond-shaped opening and a tilted iris ellipse that reaches
// behind the lids, then what the live view makes of an outline.
static partial class Program
{
    const int OutlineSize = 112;
    // the almond: corners at x = 22 and 90 on a sloping centre line, parabolic lids, the upper one higher
    static double AlmondBend(double x) { double u = (x - 56) / 34.0; return Math.Max(0, 1 - u * u); }
    static double AlmondCentre(double x) => 56 + 0.15 * (x - 56);
    static double AlmondUpper(double x) => AlmondCentre(x) - 17 * AlmondBend(x);
    static double AlmondLower(double x) => AlmondCentre(x) + 12 * AlmondBend(x);
    static bool InAlmond(double x, double y) => x > 22 && x < 90 && y > AlmondUpper(x) && y < AlmondLower(x);

    static Func<double, double, bool> InEllipse(double cx, double cy, double a, double b, double deg) => (x, y) =>
    {
        double c = Math.Cos(deg * Math.PI / 180), s = Math.Sin(deg * Math.PI / 180), dx = x - cx, dy = y - cy;
        double u = (dx * c + dy * s) / a, v = (dy * c - dx * s) / b;
        return u * u + v * v <= 1;
    };

    /// <summary>Plane <paramref name="plane"/> of the mask: each pixel the share of it inside the shape (4×4 samples), as soft edges.</summary>
    static void Paint(float[] mask, int plane, Func<double, double, bool> inside)
    {
        for (int y = 0; y < OutlineSize; y++)
            for (int x = 0; x < OutlineSize; x++)
            {
                int hits = 0;
                for (int j = 0; j < 4; j++) for (int i = 0; i < 4; i++) if (inside(x + (i + 0.5) / 4, y + (j + 0.5) / 4)) hits++;
                mask[plane * OutlineSize * OutlineSize + y * OutlineSize + x] = hits / 16f;
            }
    }

    static float[] OutlineMask(Func<double, double, bool> open, Func<double, double, bool> iris = null)
    {
        var mask = new float[3 * OutlineSize * OutlineSize];
        if (open != null) Paint(mask, 0, open);
        if (iris != null) Paint(mask, 2, iris);
        return mask;
    }

    static void EyeOutlineGeometry()
    {
        var iris = InEllipse(58, 54, 19, 16, 25); // its top and bottom are behind the lids
        var f = EyeOutline.FromMask(OutlineMask(InAlmond, iris), 0, OutlineSize);
        Check(f != null && f.Confident && f.Confidence > 0.85, "a clean mask: an outline, confident (" + f?.Confidence.ToString("0.00") + ")");
        int n = f.UpperX.Length;
        double worstUp = 0, worstLo = 0;
        for (int k = 0; k < n; k++)
        {
            worstUp = Math.Max(worstUp, Math.Abs(f.UpperY[k] - AlmondUpper(f.UpperX[k])));
            worstLo = Math.Max(worstLo, Math.Abs(f.LowerY[k] - AlmondLower(f.LowerX[k])));
        }
        double peak = Enumerable.Range(0, 681).Min(i => AlmondUpper(22 + i * 0.1));
        Check(worstUp <= 0.5 && worstLo <= 0.5 && Math.Abs(f.UpperY.Min() - peak) <= 0.5,
              "both lids within 0.5 px of the true curves, the upper one's peak too (worst " + worstUp.ToString("0.00") + " / " + worstLo.ToString("0.00") + ")");
        Check(n >= 20 && n <= 50 && f.LowerX.Length == n && Enumerable.Range(1, n - 1).All(k => f.UpperX[k] > f.UpperX[k - 1] && f.LowerX[k] > f.LowerX[k - 1]),
              "20 to 50 points per lid, left to right (" + n + ")");
        Check(f.UpperX[0] == f.LowerX[0] && f.UpperY[0] == f.LowerY[0] && f.UpperX[n - 1] == f.LowerX[n - 1] && f.UpperY[n - 1] == f.LowerY[n - 1]
              && Math.Abs(f.UpperX[0] - 22) < 2 && Math.Abs(f.UpperX[n - 1] - 90) < 2, "the lids meet at both corners, at the almond's ends");
        Check(f.HasIris && Math.Abs(f.IrisX - 58) < 0.5 && Math.Abs(f.IrisY - 54) < 0.5 && Math.Abs(f.IrisA - 19) <= 0.7 && Math.Abs(f.IrisB - 16) <= 0.7
              && Math.Abs(f.IrisAngleDeg - 25) <= 3, "the whole iris as a tilted ellipse, the part behind the lids too (" + f.IrisA.ToString("0.0") + " x " + f.IrisB.ToString("0.0") + " at " + f.IrisAngleDeg.ToString("0.0") + "°)");

        Check(EyeOutline.FromMask(OutlineMask(null), 0, OutlineSize) == null
              && EyeOutline.FromMask(OutlineMask((x, y) => x > 25 && x < 85 && Math.Abs(y - 56) < 1), 0, OutlineSize) == null,
              "an empty mask and a shut eye's sliver have no outline");
        var diffuse = OutlineMask(InAlmond);
        for (int i = 0; i < OutlineSize * OutlineSize; i++) diffuse[i] = 0.4f + 0.2f * diffuse[i];
        var vague = EyeOutline.FromMask(diffuse, 0, OutlineSize);
        Check(vague == null || !vague.Confident, "a diffuse 0.4 to 0.6 mask is not confident");
        var patches = EyeOutline.FromMask(OutlineMask((x, y) => (int)x / 28 % 2 == 0 && (int)y / 20 % 2 == 1), 0, OutlineSize);
        Check(patches == null || !patches.Confident, "scattered patches are not confident");
        var ragged = EyeOutline.FromMask(OutlineMask(InAlmond, (x, y) => x > 40 && x < 74 && y > 44 && y < 50 || x > 40 && x < 48 && y >= 50 && y < 70 || x > 66 && x < 74 && y >= 50 && y < 62), 0, OutlineSize);
        Check(ragged != null && !ragged.HasIris, "a ragged iris blob is not drawn");
        Check(!EyeOutline.FromMask(OutlineMask(InAlmond, InEllipse(58, 92, 17, 17, 0)), 0, OutlineSize).HasIris, "an iris disc outside the opening is not drawn");
    }

    /// <summary>The headset off in the real live view: the engine says no eye (the model alone still says one), a picture with an eye-like shape arrives, and nothing is drawn; the eye that is there still gets its overlay.</summary>
    static void EyeOutlineHeadsetOff()
    {
        EnsureWpfApp();
        EyeOverlayData[] Shown(bool leftPresent, bool noModel)
        {
            var tap = new EyeLiveTap();
            var view = new EyeLiveView(() => tap, () => "Tracking", () => "", true);
            view.Refresh();
            var snap = LiveCnnSnapshot(1, new EyeGateCounters());
            snap.NoModel = noModel;
            if (noModel) { snap.RawL = snap.RawR = default; }
            else { snap.RawL.Present = leftPresent; snap.RawL.HasSeen = true; snap.RawL.Seen = 0.9f; }
            if (tap.Due(EyeEngine.Now)) tap.Publish(snap);
            view.Refresh();
            var l = (EyeOverlayLayer)view.FindName("LeftOverlay"); var r = (EyeOverlayLayer)view.FindName("RightOverlay");
            for (int waited = 0; (l.Data == null || r.Data == null) && waited < 10000; waited += 20) PumpFor(20);
            var got = new[] { l.Data, r.Data };
            view.Stop();
            return got;
        }
        var off = Shown(false, false);
        Check(off[0] != null && off[0].NoEye && off[0].ShownPupil == null && !off[0].HasModel && off[1] != null && !off[1].NoEye && off[1].HasModel,
              "the engine sees no left eye: nothing drawn on it, though its picture has a pupil and the model alone says yes; the right eye is drawn");
        var on = Shown(true, false);
        Check(!on[0].NoEye && on[0].HasModel, "the eye is back: drawn again");
        var none = Shown(true, true);
        Check(!none[0].NoEye && !none[1].NoEye, "no model yet: nothing is known about the eyes, so the image searches still draw");
    }

    static void EyeOutlineOverlay()
    {
        var flat = Enumerable.Repeat((byte)128, 112 * 112).ToArray();
        var outline = EyeOutline.FromMask(OutlineMask(InAlmond, InEllipse(58, 54, 19, 16, 25)), 0, OutlineSize);
        int k = EyeRaw.LidU.Length;
        var raw = new EyeRaw { Present = true, Open = 1, Wide = 0.8f, HasIris = true, IrisU = 0.5f, IrisV = 0.5f, IrisR = 0.18f, IrisVisible = 0.9f,
                               LidUpper = Enumerable.Repeat(0.40f, k).ToArray(), LidLower = Enumerable.Repeat(0.62f, k).ToArray() };
        var d = EyeOverlayData.For(flat, 112, raw, null, null, outline);
        Check(d.OutlineLids && d.OutlineIris && !d.TrackedLids && !d.LidsFromModel && d.ShownIris == null && !d.IrisFromModel && d.Lids == null,
              "a confident outline is the one source of the lids and of the iris");
        var vague = EyeOverlayData.For(flat, 112, raw, null, null, new EyeOutlineFix { Confidence = 0.2, UpperX = outline.UpperX, UpperY = outline.UpperY, LowerX = outline.LowerX, LowerY = outline.LowerY, HasIris = true });
        Check(!vague.OutlineLids && !vague.OutlineIris && vague.LidsFromModel && vague.IrisFromModel, "an unsure outline changes nothing");

        var covered = EyeOverlayData.For(flat, 112, raw, null, null, EyeOutline.FromMask(OutlineMask(InAlmond), 0, OutlineSize));
        Check(covered.OutlineLids && !covered.OutlineIris && covered.ShownIris == null && !covered.IrisFromModel, "lids outlined but the iris too covered: no other iris is drawn beside them");
        var off = EyeOverlayData.Absent(112);
        Check(off.NoEye && !off.OutlineLids && !off.OutlineIris && !off.HasModel && off.ShownPupil == null && off.ShownIris == null && !off.TrackedLids && !off.LidsFromModel && !off.IrisFromModel,
              "headset off (the engine sees no eye): no pupil, iris, lids or gaze on the gasket");
        Check(EyeOutline.FromMask(OutlineMask(InAlmond, InEllipse(60, 56, 20, 6, 95)), 0, OutlineSize).HasIris, "a far look to the side: the narrow iris is still outlined");
        // the teal of the wide reading: along the upper lid curve with an outline, not as a straight line
        var layer = new EyeOverlayLayer();
        layer.Set(d);
        layer.Measure(new Size(224, 224)); layer.Arrange(new Rect(0, 0, 224, 224)); layer.UpdateLayout();
        var shot = new RenderTargetBitmap(224, 224, 96, 96, PixelFormats.Pbgra32);
        shot.Render(layer);
        var px = new byte[224 * 224 * 4];
        shot.CopyPixels(px, 224 * 4, 0);
        bool Teal(int x, int y) { int i = (y * 224 + x) * 4; return px[i + 3] > 150 && px[i + 2] < 90 && px[i + 1] > 140 && px[i] > 160; }
        bool NearTeal(double x, double y) => Enumerable.Range(-2, 5).Any(dy => Teal((int)(x * 2), (int)(y * 2) + dy));
        Check(new[] { 36.0, 46, 70, 80 }.All(x => NearTeal(x, AlmondUpper(x))), "wide with an outline: the upper lid curve itself is teal");
        int longest = 0;
        for (int y = 0; y < 224; y++)
        {
            int run = 0;
            for (int x = 0; x < 224; x++) { run = Teal(x, y) ? run + 1 : 0; longest = Math.Max(longest, run); }
        }
        Check(longest < 60, "and no straight wide line (longest teal run " + longest + " px)");
    }

    static void EyeOutlineNetwork()
    {
        // a right eye goes into the network mirrored and comes back mirrored: the almond of its mirrored mask, mirrored, is the same eye
        var left = EyeOutline.FromMask(OutlineMask(InAlmond, InEllipse(58, 54, 19, 16, 25)), 0, OutlineSize);
        var back = EyeOutline.FromMask(OutlineMask((x, y) => InAlmond(112 - x, y), InEllipse(54, 54, 19, 16, -25)), 0, OutlineSize);
        EyeOutline.Mirror(back, 112);
        Check(back.UpperX.Length == left.UpperX.Length && Enumerable.Range(0, left.UpperX.Length).All(k => Math.Abs(back.UpperX[k] - left.UpperX[k]) < 0.1
              && Math.Abs(back.UpperY[k] - left.UpperY[k]) < 0.1 && Math.Abs(back.LowerY[k] - left.LowerY[k]) < 0.1)
              && Math.Abs(back.IrisX - left.IrisX) < 0.1 && Math.Abs(back.IrisAngleDeg - left.IrisAngleDeg) < 0.5, "a right eye's outline is mirrored back onto its picture");
        OrtRuntime.Ensure(EyeInRuntimeRoot);
        var flat = Enumerable.Repeat((byte)128, 112 * 112).ToArray();
        EyeOutline.Find(flat, 112, false);
        EyeOutline.Find(flat, 112, true);
        Check(typeof(EyeOutline).Assembly.GetManifestResourceNames().Contains(EyeOutline.ResourceName) && EyeOutline.Error == null,
              "the outline network is in the build and runs on a flat grey picture, either eye (" + (EyeOutline.Error ?? "no error") + ")");
    }
}
