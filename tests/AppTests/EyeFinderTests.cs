using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using DreamAirEye.Eye;

// The image finders on synthetic IR eye images: the pupil (EyePupil.Find) through glints and next to lashes, the iris circle
// (EyeIris.Find), a closed eye that has neither, and labels_auto.json (EyeAutoLabels) in the contract's format and camera pixels.
static partial class Program
{
    /// <summary>
    /// A synthetic IR eye, continuous pixel coordinates (pixel (x, y)'s centre at (x + 0.5, y + 0.5)): bright skin with a gentle ramp,
    /// an almond of white between the lids (half height 1.15 iris radii, so the lids cover the iris's top and bottom), a mid-grey
    /// iris, a dark pupil, a dark lash line along the upper lid with strands above it; <paramref name="glints"/>: LED glints on the
    /// pupil (one near its centre, two on its edge) and one on the iris. <paramref name="closed"/>: no eye, the lids meet on a dark
    /// crease with lashes hanging from it. Slight deterministic noise.
    /// </summary>
    static byte[] SynthEye(int w, int h, double cx, double cy, double pupilR, double irisR, bool glints, bool closed, int seed = 1)
    {
        var img = new byte[w * h];
        var rng = new Random(seed);
        double ax = 2.6 * irisR, ay = 1.15 * irisR;
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double px = x + 0.5, py = y + 0.5, dx = px - cx, dy = py - cy;
                double v = 168 + 10.0 * x / w;
                double almond = dx * dx / (ax * ax) + dy * dy / (ay * ay);
                if (!closed)
                {
                    if (almond <= 1)
                    {
                        double d = Math.Sqrt(dx * dx + dy * dy);
                        v = d < pupilR ? 24 : d < irisR ? 88 : 158;
                    }
                    // the lash line along the upper lid
                    if (dy < 0 && Math.Abs(Math.Sqrt(almond) - 1) * ay < 1.2) v = 40;
                }
                else if (Math.Abs(dy - 0.15 * dx * dx / ax) < 1.0 && Math.Abs(dx) < ax) v = 60; // the crease
                img[y * w + x] = (byte)Math.Max(0, Math.Min(255, v + rng.Next(-3, 4)));
            }
        void Line(double x0, double y0, double x1, double y1, byte v)
        {
            int n = (int)Math.Ceiling(2 * Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0))) + 1;
            for (int i = 0; i <= n; i++)
            {
                int x = (int)Math.Floor(x0 + (x1 - x0) * i / n), y = (int)Math.Floor(y0 + (y1 - y0) * i / n);
                if (x >= 0 && x < w && y >= 0 && y < h) img[y * w + x] = v;
            }
        }
        // lash strands: up and out from the upper lid when open, down from the crease when closed
        for (int k = -6; k <= 6; k++)
        {
            double t = k / 7.0, bx = cx + t * ax, by = closed ? cy + 0.15 * t * t * ax : cy - ay * Math.Sqrt(Math.Max(0, 1 - t * t));
            double len = 0.55 * irisR, dirX = 0.35 * t, dirY = closed ? 1 : -1;
            Line(bx, by, bx + dirX * len, by + dirY * len, 35);
        }
        if (glints && !closed)
        {
            void Glint(double gx, double gy)
            {
                for (int y = (int)Math.Floor(gy - 1); y <= (int)Math.Floor(gy + 1); y++)
                    for (int x = (int)Math.Floor(gx - 1); x <= (int)Math.Floor(gx + 1); x++)
                        if (x >= 0 && x < w && y >= 0 && y < h) img[y * w + x] = 255;
            }
            Glint(cx - 0.3 * pupilR, cy - 0.25 * pupilR);
            Glint(cx + pupilR, cy);
            Glint(cx - 0.7 * pupilR, cy + 0.7 * pupilR);
            Glint(cx + 0.6 * irisR, cy - 0.75 * irisR);
        }
        return img;
    }

    static string Px(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    static void EyeFinders()
    {
        // a big pupil (radius 11.5 at 112: 415 px, past the old 320 px limit) with a glint near its centre and two on its edge, lashes above
        double cx = 57.3, cy = 55.8;
        var eye = SynthEye(112, 112, cx, cy, 11.5, 19, true, false);
        var p = EyePupil.Find(eye, 112, 112);
        Check(p is EyePupilFix f && f.Confident && Math.Abs(f.X + 0.5 - cx) <= 1 && Math.Abs(f.Y + 0.5 - cy) <= 1,
              "a large pupil with glints on it and lashes above: found within 1 px (" + (p is EyePupilFix g ? Px(g.X + 0.5) + ", " + Px(g.Y + 0.5) + ", confidence " + Px(g.Confidence) : "none")
              + "; it is at " + Px(cx) + ", " + Px(cy) + ")");
        // a small pupil seen from the side: a 0.45 ellipse is still a pupil
        var side = SynthEye(112, 112, 50, 60, 0, 16, false, false);
        for (int y = 0; y < 112; y++)
            for (int x = 0; x < 112; x++)
            {
                double dx = (x + 0.5 - 50) / 0.45, dy = y + 0.5 - 60;
                if (dx * dx + dy * dy < 9 * 9) side[y * 112 + x] = 24;
            }
        var ps = EyePupil.Find(side, 112, 112);
        Check(ps is EyePupilFix s && s.Confident && Math.Abs(s.X + 0.5 - 50) <= 1 && Math.Abs(s.Y + 0.5 - 60) <= 1 && s.Elongation < 0.6,
              "a pupil seen from the side (an upright ellipse, 0.45 as wide as tall): found within 1 px (" + (ps is EyePupilFix t ? Px(t.X + 0.5) + ", " + Px(t.Y + 0.5) + ", elongation " + Px(t.Elongation) : "none") + ")");

        // the iris from the pupil, and alone (the pupil covered by a big glint patch the finder can't see through)
        var iris = EyeIris.Find(eye, 112, 112, p);
        Check(iris is EyeIrisFix i && i.Confident && Math.Abs(i.X - cx) <= 1.5 && Math.Abs(i.Y - cy) <= 1.5 && Math.Abs(i.R - 19) <= 1.9,
              "the iris (radius 19) from the pupil: centre within 1.5 px, radius within 10 % (" + (iris is EyeIrisFix j ? Px(j.X) + ", " + Px(j.Y) + " r " + Px(j.R) + ", confidence " + Px(j.Confidence) : "none") + ")");
        var alone = EyeIris.Find(eye, 112, 112, null);
        Check(alone is EyeIrisFix a && a.Confident && Math.Abs(a.X - cx) <= 1.5 && Math.Abs(a.Y - cy) <= 1.5 && Math.Abs(a.R - 19) <= 1.9,
              "the iris without the pupil (from the darkest part of the image): centre within 1.5 px, radius within 10 % (" + (alone is EyeIrisFix b ? Px(b.X) + ", " + Px(b.Y) + " r " + Px(b.R) : "none") + ")");
        // at camera resolution in a crop (the auto labels' case): 136 px, iris 23
        var cam = SynthEye(136, 136, 70.2, 64.7, 9, 23, true, false, 2);
        var cp = EyePupil.Find(cam, 136, 136);
        var ci = EyeIris.Find(cam, 136, 136, cp);
        Check(cp is EyePupilFix q && q.Confident && Math.Abs(q.X + 0.5 - 70.2) <= 1 && Math.Abs(q.Y + 0.5 - 64.7) <= 1
              && ci is EyeIrisFix c && c.Confident && Math.Abs(c.X - 70.2) <= 1.5 && Math.Abs(c.Y - 64.7) <= 1.5 && Math.Abs(c.R - 23) <= 2.3,
              "a 136 px camera crop: pupil within 1 px, iris within 1.5 px and 10 % (" + (ci is EyeIrisFix d ? Px(d.X) + ", " + Px(d.Y) + " r " + Px(d.R) : "no iris") + ")");

        // a closed eye: the lids meet on a dark crease with lashes; no pupil, no iris
        var shut = SynthEye(112, 112, cx, cy, 11.5, 19, false, true);
        var sp = EyePupil.Find(shut, 112, 112);
        var si = EyeIris.Find(shut, 112, 112, sp);
        Check(!(sp?.Confident ?? false) && !(si?.Confident ?? false),
              "a closed eye (a crease and lashes): no confident pupil (" + (sp is EyePupilFix u ? Px(u.Confidence) : "none") + ") nor iris (" + (si is EyeIrisFix v ? Px(v.Confidence) : "none") + ")");
        // an iris the image cuts in half at its edge is not reported: its centre must be inside
        var edge = SynthEye(112, 112, 6, 56, 8, 19, false, false, 3);
        var ei = EyeIris.Find(edge, 112, 112, null);
        Check(!(ei is EyeIrisFix e) || (e.X >= 0.4 * e.R && e.X <= 112 - 0.4 * e.R && e.Y >= 0.4 * e.R && e.Y <= 112 - 0.4 * e.R),
              "an eye at the image's edge: any iris it reports lies mostly inside the image");

        EyeAutoLabelsFile();
    }

    /// <summary>labels_auto.json on a small synthetic recording: the contract's keys in order, camera pixels of the raw frame, the right eye unmirrored.</summary>
    static void EyeAutoLabelsFile()
    {
        string type = Path.Combine(sandbox, "eye-autolabels", "DreamAir"), dir = Path.Combine(type, "sessions", "2026-12-15_10-00-00");
        if (Directory.Exists(type)) Directory.Delete(type, true);
        Directory.CreateDirectory(dir);
        // the installed model's crops: left x 20..160, y 10..150; right x 50..190, y 30..170
        File.WriteAllText(Path.Combine(type, "model_meta.json"), "{\"format\": \"dae-eye\", \"version\": 3, \"input_size\": 112, \"right_eye_mirrored\": true, "
            + "\"resize\": \"area\", \"normalise\": \"per_image_std4\", \"crop\": {\"left\": [0.1, 0.05, 0.8, 0.75], \"right\": [0.25, 0.15, 0.95, 0.85]}}");
        // frames: 0/1 open (left eye at 92.4, 78.6; right eye at 121.7, 96.2), 2/3 closed, 4/5 open again
        var csv = new StringBuilder("frame_id,eye,byte_offset,byte_len,stream_seq,t_session,step_index,kind,phase,settle\n");
        var bins = new[] { new MemoryStream(), new MemoryStream() };
        double[][] at = { new[] { 92.4, 78.6 }, new[] { 121.7, 96.2 } };
        for (int f = 0; f < 6; f++)
        {
            int e = f % 2;
            bool shut = f / 2 == 1;
            var img = SynthEye(200, 200, at[e][0], at[e][1], 10, 24, true, shut, 10 + f);
            byte[] jpeg = Jpeg(img, 200, 200);
            csv.Append(f).Append(',').Append(e == 0 ? "left" : "right").Append(',').Append(bins[e].Length).Append(',').Append(jpeg.Length)
               .Append(',').Append(f / 2).Append(',').Append((f / 2 * 0.033).ToString(CultureInfo.InvariantCulture)).Append(",1,")
               .Append(shut ? "eyelid,closed" : "fixation,grid").Append(",0\n");
            bins[e].Write(jpeg, 0, jpeg.Length);
        }
        File.WriteAllText(Path.Combine(dir, "labels.csv"), csv.ToString());
        File.WriteAllBytes(Path.Combine(dir, "left.bin"), bins[0].ToArray());
        File.WriteAllBytes(Path.Combine(dir, "right.bin"), bins[1].ToArray());

        Check(!EyeAutoLabels.Current(dir), "auto labels: a recording without labels_auto.json is not current");
        var seen = new List<double>();
        EyeAutoLabels.Write(dir, CancellationToken.None, seen.Add);
        var root = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Path.Combine(dir, "labels_auto.json"))) as Dictionary<string, object>;
        var frames = root?["frames"] as object[] ?? new object[0];
        var keys = new[] { "frame_id", "eye", "pupil", "pupil_conf", "iris", "iris_conf", "lid_upper", "lid_lower", "lid_conf" };
        Check(root != null && root.Keys.SequenceEqual(new[] { "version", "source", "frame", "frames" }) && Convert.ToInt32(root["version"]) == EyeAutoLabels.Version
              && (string)root["source"] == "dae-finders" && ((object[])root["frame"]).Select(Convert.ToInt32).SequenceEqual(new[] { 200, 200 })
              && frames.All(o => ((Dictionary<string, object>)o).Keys.SequenceEqual(keys)),
              "labels_auto.json: version, source, frame [200, 200], frames; each frame's keys in the contract's order");
        Dictionary<string, object> Entry(int id) => frames.Cast<Dictionary<string, object>>().FirstOrDefault(o => Convert.ToInt32(o["frame_id"]) == id);
        double[] Nums(object o) => o is object[] a ? a.Select(Convert.ToDouble).ToArray() : null;
        bool Near(Dictionary<string, object> en, string eyeName, double x, double y)
        {
            var pu = en != null ? Nums(en["pupil"]) : null;
            var ir = en != null ? Nums(en["iris"]) : null;
            return en != null && (string)en["eye"] == eyeName && pu != null && Math.Abs(pu[0] - x) <= 1 && Math.Abs(pu[1] - y) <= 1
                   && ir != null && Math.Abs(ir[0] - x) <= 1.5 && Math.Abs(ir[1] - y) <= 1.5 && Math.Abs(ir[2] - 24) <= 2.4;
        }
        Check(Near(Entry(0), "left", 92.4, 78.6) && Near(Entry(1), "right", 121.7, 96.2) && Near(Entry(4), "left", 92.4, 78.6) && Near(Entry(5), "right", 121.7, 96.2),
              "labels_auto.json: the open frames' pupils within 1 px and irises within 1.5 px and 10 % of where they are in the camera frame (both eyes, the right unmirrored, crops undone)");
        var c2 = Entry(2); var c3 = Entry(3);
        Check((c2 == null || (c2["pupil"] == null && c2["iris"] == null)) && (c3 == null || (c3["pupil"] == null && c3["iris"] == null)),
              "labels_auto.json: the closed frames have no pupil and no iris");
        Check(EyeAutoLabels.Current(dir) && seen.Count >= 2 && seen.First() == 0 && seen.Last() == 1 && !File.Exists(Path.Combine(dir, "labels_auto.json.tmp")),
              "auto labels: current after writing; progress from 0 to 1; no temporary file left");
        File.WriteAllText(Path.Combine(dir, "labels_auto.json"), File.ReadAllText(Path.Combine(dir, "labels_auto.json")).Replace("{\"version\": " + EyeAutoLabels.Version + ",", "{\"version\": 0,"));
        Check(!EyeAutoLabels.Current(dir), "auto labels: a file of another version is not current");
    }

    static byte[] Jpeg(byte[] gray, int w, int h)
    {
        using (var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb))
        {
            var data = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            var row = new byte[data.Stride];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++) row[x * 3] = row[x * 3 + 1] = row[x * 3 + 2] = gray[y * w + x];
                System.Runtime.InteropServices.Marshal.Copy(row, 0, data.Scan0 + y * data.Stride, row.Length);
            }
            bmp.UnlockBits(data);
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            var ps = new EncoderParameters(1) { Param = { [0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L) } };
            using (var ms = new MemoryStream()) { bmp.Save(ms, codec, ps); return ms.ToArray(); }
        }
    }
}
