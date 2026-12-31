using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

// The eyelid finder where the single strongest edge per column is the wrong one: slanted lids, lash strands above the upper lid and a
// shadow below the lower one (the cheek), as the headset's side-on cameras see them; and on the user's own recording.
static partial class Program
{
    static double SlantUpper(double x) => 34 + 0.30 * (x - 56) + 0.010 * (x - 56) * (x - 56);
    static double SlantLower(double x) => 70 + 0.30 * (x - 56) - 0.006 * (x - 56) * (x - 56);

    /// <summary>
    /// A 112² eye with slanted lids: skin 190, the eye between the lids 75, a pupil; plus clutter: dark lash strands 3-7 rows above
    /// the upper lid, and a band 14-27 rows under the lower lid at 100 (a shadow), whose far edge is a dark-to-bright step like the lower lid's.
    /// </summary>
    static byte[] SlantedClutterEye()
    {
        var img = new byte[112 * 112];
        uint seed = 777;
        for (int y = 0; y < 112; y++)
            for (int x = 0; x < 112; x++)
            {
                seed = seed * 1664525 + 1013904223;
                double noise = (seed >> 24) / 255.0 * 8 - 4, cx = x + 0.5, cy = y + 0.5, u = SlantUpper(cx), l = SlantLower(cx), v = 190;
                if (cy > u && cy < l) v = 75;
                if (cy > l + 14 && cy < l + 27) v = 100;
                if (cy < u - 3 && cy > u - 7 && (x % 7 == 0 || x % 11 == 0)) v = 60;
                if (Math.Abs(cy - u) <= 1) v = 40;
                if ((cx - 56) * (cx - 56) + (cy - 52) * (cy - 52) < 64) v = 25;
                img[y * 112 + x] = (byte)Math.Max(0, Math.Min(255, v + noise));
            }
        return img;
    }

    static void EyeLidFinderClutter()
    {
        string F(double v) => v.ToString("0.0", CultureInfo.InvariantCulture);
        var fix = EyeLids.Find(SlantedClutterEye(), 112, 112, 56, 52, 16);
        double errU = 0, errL = 0;
        for (int k = 0; k < fix.UpperX.Length; k++)
        {
            errU = Math.Max(errU, Math.Abs(fix.UpperY[k] - SlantUpper(fix.UpperX[k])));
            errL = Math.Max(errL, Math.Abs(fix.LowerY[k] - SlantLower(fix.LowerX[k])));
        }
        Check(fix.Confident && errU <= 2.5 && errL <= 2.5,
              "slanted lids with lash strands above and a shadow edge below: the lids, not the clutter (upper within " + F(errU) + " px, lower within " + F(errL) + " px, confidence "
              + fix.Confidence.ToString("0.00", CultureInfo.InvariantCulture) + ")");
        var again = EyeLids.Find(SlantedClutterEye(), 112, 112, 56, 52, 16);
        Check(again.UpperY.SequenceEqual(fix.UpperY) && again.LowerY.SequenceEqual(fix.LowerY), "the same image gives the same lids every time");
        // a pupil centre that is a little off still finds the same lids (the live view centres on the pupil it found)
        var off = EyeLids.Find(SlantedClutterEye(), 112, 112, 62, 57, double.NaN);
        double offU = 0, offL = 0;
        for (int k = 0; k < off.UpperX.Length; k++)
        {
            offU = Math.Max(offU, Math.Abs(off.UpperY[k] - SlantUpper(off.UpperX[k])));
            offL = Math.Max(offL, Math.Abs(off.LowerY[k] - SlantLower(off.LowerX[k])));
        }
        Check(off.Confident && offU <= 3 && offL <= 3, "centred 6-5 px off and with the default band: still the lids (upper within " + F(offU) + " px, lower within " + F(offL) + " px)");
    }

    static void EyeLidFinderUserRecording()
    {
        string session = NewestUserSession();
        if (session == null) { Console.WriteLine("  SKIP the user's recording: no recording with a labels.csv in " + EyeUserDir); return; }
        EyeInputSpec spec = EyeInputSpec.WholeFrame();
        string metaPath = Path.Combine(EyeUserDir, "model_meta.json");
        if (File.Exists(metaPath)
            && new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.DeserializeObject(File.ReadAllText(metaPath)) is Dictionary<string, object> meta
            && EyeInputSpec.FromMeta(meta, out _) is EyeInputSpec s) spec = s;
        var rows = EyeSessionFiles.ReadLabels(session).Where(r => !r.Settle && (r.Kind == "fixation" || r.Kind == "pursuit")).ToList();
        if (rows.Count < 200) { Console.WriteLine("  SKIP the user's recording: too few fixation frames"); return; }
        int stride = rows.Count / 300, tried = 0, found = 0;
        using (var images = new EyeSessionImages(session))
            for (int i = 0; i < rows.Count; i += Math.Max(1, stride))
            {
                var g = images.Gray(rows[i]); if (g == null) continue;
                var e = EyeAutoLabels.Label(g, rows[i].Eye == 1, spec);
                tried++; if (e != null && e.LidUpper != null && e.LidLower != null) found++;
            }
        // the finder before this one was sure of the lids in about one frame of eight on this recording's fixation prompts
        Check(tried >= 200 && found >= 0.5 * tried, "the user's recording (" + Path.GetFileName(session) + "): the lids are found with confidence in " + found + " of " + tried + " fixation and pursuit frames (at least half)");
    }
}
