using System;
using System.Globalization;
using System.Linq;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// The eyelid finder (EyeLids) on synthetic eye images with known lid curves; the model's v3.2 iris and lid outputs (EyeModel.FromOutputs);
// the live view's overlay choosing the tracked lids or the openness estimate, and its slip line.
static partial class Program
{
    static double UpperTruth(double x) => 40 + 0.012 * (x - 56) * (x - 56) - 0.15 * (x - 56);
    static double LowerTruth(double x) => 72 - 0.008 * (x - 56) * (x - 56) - 0.15 * (x - 56);

    /// <summary>
    /// A 112² IR-like eye: bright skin (190) with a little texture, the eye between <paramref name="upper"/> and <paramref name="lower"/>
    /// darker (70), a lash line (35) two rows thick centred on the upper margin, a pupil (25) at (56, 56) when the eye is open.
    /// </summary>
    static byte[] SyntheticEye(Func<double, double> upper, Func<double, double> lower, bool pupil)
    {
        var img = new byte[112 * 112];
        uint seed = 12345;
        for (int y = 0; y < 112; y++)
            for (int x = 0; x < 112; x++)
            {
                seed = seed * 1664525 + 1013904223;
                double noise = (seed >> 24) / 255.0 * 8 - 4;
                double cx = x + 0.5, cy = y + 0.5, u = upper(cx), l = lower(cx), v = 190;
                if (cy > u && cy < l) v = 70;
                if (Math.Abs(cy - u) <= 1) v = 35;
                if (pupil && (cx - 56) * (cx - 56) + (cy - 56) * (cy - 56) < 49) v = 25;
                img[y * 112 + x] = (byte)Math.Max(0, Math.Min(255, v + noise));
            }
        return img;
    }

    static void EyeLidFinder()
    {
        string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);
        // an open eye: both curves within 1.5 px over the drawn span, the gap at the centre column, confident
        var open = EyeLids.Find(SyntheticEye(UpperTruth, LowerTruth, true), 112, 112, 56, 56, 18);
        double errU = 0, errL = 0;
        for (int k = 0; k < open.UpperX.Length; k++)
        {
            errU = Math.Max(errU, Math.Abs(open.UpperY[k] - UpperTruth(open.UpperX[k])));
            errL = Math.Max(errL, Math.Abs(open.LowerY[k] - LowerTruth(open.LowerX[k])));
        }
        double span = open.UpperX.Last() - open.UpperX.First();
        Check(errU <= 1.5 && errL <= 1.5 && span >= 30 && Math.Abs(open.Gap - (LowerTruth(56) - UpperTruth(56))) <= 2 && open.Confident,
              "an open synthetic eye with a lash line and a pupil: upper lid within " + F(errU) + " px, lower within " + F(errL) + " px over " + F(span) + " px, gap "
              + F(open.Gap) + " (true " + F(LowerTruth(56) - UpperTruth(56)) + "), confidence " + F(open.Confidence));

        // a closed eye: the lids meet on a dark crease (the lash line); the gap is about 0 and the fix is still believed
        Func<double, double> crease = x => 58 + 0.006 * (x - 56) * (x - 56) - 0.2 * (x - 56);
        var closed = EyeLids.Find(SyntheticEye(crease, crease, false), 112, 112, 56, 56, 18);
        Check(closed != null && closed.Gap <= 4 && closed.Confidence >= EyeLids.ConfidentAt && Math.Abs(closed.UpperAt(56) - crease(56)) <= 2.5,
              "a closed synthetic eye (a 2-row crease): gap " + F(closed?.Gap ?? double.NaN) + " px at the crease (upper lid at " + F(closed?.UpperAt(56) ?? double.NaN) + ", crease "
              + F(crease(56)) + "), confidence " + F(closed?.Confidence ?? double.NaN));

        // a flat image has no lids worth drawing
        var flat = EyeLids.Find(Enumerable.Repeat((byte)128, 112 * 112).ToArray(), 112, 112, 56, 56, double.NaN);
        Check(flat != null && !flat.Confident, "a flat grey image: not confident (" + F(flat?.Confidence ?? double.NaN) + ")");

        // the live view's overlay: tracked lids when confident, else the openness lines as an estimate
        var raw = new EyeRaw { Present = true, Open = 1 };
        var tracked = EyeOverlayData.For(SyntheticEye(UpperTruth, LowerTruth, true), 112, raw, null);
        var fallback = EyeOverlayData.For(Enumerable.Repeat((byte)128, 112 * 112).ToArray(), 112, raw, null);
        Check(tracked.TrackedLids && !fallback.TrackedLids && fallback.HasModel && fallback.UpperLidY < fallback.LowerLidY
              && !EyeOverlayData.UseTrackedLids(null) && !EyeOverlayData.UseTrackedLids(new EyeLidFix { Confidence = 0.9 })
              && !EyeOverlayData.UseTrackedLids(new EyeLidFix { Confidence = EyeLids.ConfidentAt - 0.01, UpperX = new double[3] }),
              "the overlay draws the lids found in the image when confident; on a flat image (or an unsure fix) the openness lines stand in");
        Check(EyeOverlayData.FinderNote(false, true) == EyeOverlayLayer.PupilNotFoundIrisFound && EyeOverlayData.FinderNote(false, false) == EyeOverlayLayer.PupilNotFound
              && EyeOverlayData.FinderNote(true, true) == null,
              "without a pupil the overlay says whether the iris was found");

        // the slip line
        string following = EyeLiveValues.SlipLine(new EyeSlipStatus { Active = true, Offset = new EyeSlipOffset(3, -1), Peak = 0.87, Condition = EyeSlipCondition.Following });
        string edge = EyeLiveValues.SlipLine(new EyeSlipStatus { Active = true, Offset = new EyeSlipOffset(-9, 0), Peak = double.NaN, Condition = EyeSlipCondition.AtEdge });
        Check(EyeLiveValues.SlipLine(new EyeSlipStatus { Active = false, Offset = new EyeSlipOffset(3, 0) }) == ""
              && following.Contains("3 px right, 1 px up") && following.Contains("following") && following.Contains("0" + CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator + "87")
              && edge.Contains("9 px left") && edge.Contains("camera edge") && !edge.Contains("match"),
              "slip line: off says nothing; on, the offset, the match and what it is doing (" + following + " / " + edge + ")");
    }

    static void EyeModelV32Outputs()
    {
        // one eye's outputs: gaze, logvar, openness, squint, wide, brows, pupil [3], iris [4], lid_curve [10]
        float[][] Outputs(float lidLast) => new[]
        {
            new[] { 0.5f, 0.1f }, new[] { 0f, 0f }, new[] { 0.9f }, new[] { 0f }, new[] { 0f }, new[] { 0f }, new[] { 0f },
            new[] { 0.4f, 0.5f, 2f }, new[] { 0.3f, 0.45f, 0.18f, -2f },
            new[] { 0.40f, 0.36f, 0.34f, 0.35f, 0.38f, 0.60f, 0.64f, 0.66f, 0.65f, lidLast },
        };
        var left = EyeModel.FromOutputs(Outputs(0.61f), 0, false, 20f, 7, true, 8, 9);
        var right = EyeModel.FromOutputs(Outputs(0.61f), 0, true, 20f, 7, true, 8, 9);
        bool Near(float a, double b) => Math.Abs(a - b) < 1e-5;
        Check(left.HasIris && Near(left.IrisU, 0.3) && Near(left.IrisV, 0.45) && Near(left.IrisR, 0.18) && left.IrisVisible < 0.5
              && left.HasLids && Near(left.LidUpper[0], 0.40) && Near(left.LidUpper[4], 0.38) && Near(left.LidLower[0], 0.60) && Near(left.LidLower[4], 0.61),
              "v3.2 left eye: the iris (u, v, r, sigmoid of the logit) and the lid points as the model gives them");
        Check(right.HasIris && Near(right.IrisU, 0.7) && Near(right.IrisV, 0.45) && Near(right.PupilU, 0.6)
              && Near(right.LidUpper[0], 0.38) && Near(right.LidUpper[4], 0.40) && Near(right.LidLower[0], 0.61) && Near(right.LidLower[4], 0.60) && Near(right.LidUpper[2], 0.34),
              "v3.2 right eye: unmirrored (u → 1 − u), its lid points reversed so they run left to right as displayed");
        var bad = EyeModel.FromOutputs(Outputs(float.NaN), 0, false, 20f, 7, true, 8, 9);
        var old = EyeModel.FromOutputs(Outputs(0.61f), 0, true, 20f, 7, true);
        Check(!bad.HasLids && bad.HasIris && !old.HasIris && !old.HasLids && old.HasPupil,
              "a non-finite lid point leaves the lids out; a v3.1 reading (no iris or lid index) has neither");
    }
}
