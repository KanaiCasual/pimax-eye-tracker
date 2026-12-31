using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// After training, the calibration measured on the old model is redone on the new one from the categories' saved recordings, so the
    /// sections don't have to be run again: each calibration section that was done and has a saved recording (every run is kept; some older
    /// ones, from when keeping was a switch, are not) has its
    /// newest complete recording run through the new model and measured as the section measures (<see cref="EyeSections.Measure"/>).
    /// The eyelid sections go first (oldest done first, so the newest one's curve stays), as the others measure through the curve; Set
    /// wide neutral is taken from the newest eyelid recording's relaxed open hold. The gaze (quick calibration, Recentre) is left as it is:
    /// that is about how the headset sits, not about the model.
    /// </summary>
    public static class EyeRecalibration
    {
        // Wide is not here: measured on recordings the model just trained on it reads about 0.98 at its most wide, but live a widen reads far less,
        // so the scale would make a real widen read near nothing. It keeps the scale it had; the neutral still comes from the relaxed hold.
        static readonly string[] After = { EyeSections.Winks, EyeSections.Squint };

        /// <summary>The newest complete recording with prompts of category <paramref name="id"/> that training doesn't leave out (<see cref="EyeRecordings.Latest"/>); null if none.</summary>
        public static string LatestSession(string sessionsDir, string id) => EyeRecordings.Latest(sessionsDir, id);

        /// <summary>
        /// A saved recording as the section saw it: each left frame (only those of <paramref name="category"/>'s prompts when given) with the
        /// right frame nearest in time (within 25 ms) through <paramref name="predict"/>, labelled with its step, phase and settle.
        /// </summary>
        public static List<EyeSectionSample> Samples(string folder, Func<GrayFrame, GrayFrame, EyeRaw[]> predict, CancellationToken cancel = default, string category = null)
        {
            var rows = EyeSessionFiles.ReadLabels(folder);
            var of = category == null ? null : EyeRecordings.CategoryByStep(folder);
            var left = rows.Where(r => r.Eye == 0 && !double.IsNaN(r.T) && (of == null || of(r.StepIndex, r.Phase) == category)).OrderBy(r => r.T).ToList();
            var right = rows.Where(r => r.Eye == 1 && !double.IsNaN(r.T)).OrderBy(r => r.T).ToList();
            var samples = new List<EyeSectionSample>(left.Count);
            using (var img = new EyeSessionImages(folder))
            {
                int j = 0;
                foreach (var l in left)
                {
                    cancel.ThrowIfCancellationRequested();
                    while (j + 1 < right.Count && Math.Abs(right[j + 1].T - l.T) <= Math.Abs(right[j].T - l.T)) j++;
                    if (j >= right.Count || Math.Abs(right[j].T - l.T) > 0.025) continue;
                    var gl = img.Gray(l); var gr = img.Gray(right[j]);
                    if (gl == null || gr == null) continue;
                    var raw = predict(gl, gr);
                    if (raw == null || raw.Length < 2) continue;
                    samples.Add(new EyeSectionSample { T = l.T, Step = l.StepIndex, Phase = l.Phase, Settle = l.Settle, L = raw[0], R = raw[1] });
                }
            }
            return samples;
        }

        /// <summary>
        /// Re-measures <paramref name="cal"/> in place with the new model; what was redone and what could not be, in a sentence (null
        /// when no section was ever done). A section that can't be re-measured keeps its old values.
        /// </summary>
        public static string Run(EyeCalibration cal, string sessionsDir, Func<GrayFrame, GrayFrame, EyeRaw[]> predict, CancellationToken cancel = default)
        {
            var lids = new[] { EyeSections.Relaxed }.Where(id => cal.Done(id) != null).ToList();
            var ids = lids.Concat(After.Where(id => cal.Done(id) != null)).ToList();
            bool neutral = cal.Done(EyeSections.Neutral) != null;
            if (ids.Count == 0 && !neutral) return null;
            var redone = new List<string>(); var missed = new List<string>();
            var cache = new Dictionary<string, List<EyeSectionSample>>();
            List<EyeSectionSample> Of(string id)
            {
                if (!cache.TryGetValue(id, out var s))
                {
                    string dir = LatestSession(sessionsDir, id);
                    cache[id] = s = dir == null ? null : Samples(dir, predict, cancel, id); // a full recording holds many categories: only this one's frames go through the model
                }
                return s;
            }
            if (neutral)
            {
                var src = Of(EyeSections.Relaxed); // from any saved recording with those prompts, whether or not that section was ever run
                if (src != null && Neutral(src, cal)) redone.Add("Set wide neutral");
                else missed.Add("Set wide neutral (no saved eyelid recording with relaxed open eyes)");
            }
            foreach (var id in ids)
            {
                var s = Of(id);
                if (s == null) missed.Add(EyeSections.Name(id) + " (its frames weren't kept)");
                else if (EyeSections.Measure(id, s, cal, out string why)) redone.Add(EyeSections.Name(id));
                else missed.Add(EyeSections.Name(id) + " (" + why.TrimEnd('.') + ")");
            }
            var text = new StringBuilder();
            if (redone.Count > 0) text.Append("Calibration redone for the new model from your saved recordings: ").Append(string.Join(", ", redone)).Append('.');
            if (missed.Count > 0) text.Append(text.Length > 0 ? " " : "").Append("Not redone, run again to update: ").Append(string.Join("; ", missed)).Append('.');
            return text.ToString();
        }

        /// <summary>
        /// Wide and squint neutral from the relaxed open hold (held frames, each eye's median). No check against the most wide or
        /// squinted: those came from the old model and are re-measured right after.
        /// </summary>
        static bool Neutral(List<EyeSectionSample> s, EyeCalibration cal)
        {
            var held = s.Where(x => x.Phase == "open_relaxed" && !x.Settle).ToList();
            var wd = new double[2]; var sq = new double[2];
            for (int e = 0; e < 2; e++)
            {
                var raw = held.Select(x => e == 0 ? x.L : x.R).Where(r => r.Present).ToList();
                if (raw.Count < EyeQuickMeasure.MinFrames) return false;
                wd[e] = EyeCalibration.Median(raw.Select(r => (double)r.Wide).ToList());
                sq[e] = EyeCalibration.Median(raw.Select(r => (double)r.Squint).ToList());
            }
            for (int e = 0; e < 2; e++) { cal.Eyes[e].WideNeutral = wd[e]; cal.Eyes[e].SquintNeutral = sq[e]; }
            return true;
        }
    }
}
