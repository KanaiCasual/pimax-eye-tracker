using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace DreamAirEye.Eye
{
    /// <summary>One recording in a headset type's sessions folder, as the Recordings window lists it.</summary>
    public sealed class EyeRecordingInfo
    {
        public string Folder;
        /// <summary>From the folder's name (its start time); null when the name isn't one.</summary>
        public DateTime? Started;
        /// <summary>"Full recording", "Refresh", "Top-up", "Short test recording" or the calibration section's name.</summary>
        public string What;
        /// <summary>Frames saved, both eyes; from meta.json, else the rows of labels.csv.</summary>
        public long Frames;
        /// <summary>From start to end in meta.json; NaN without one.</summary>
        public double Seconds = double.NaN;
        public long Bytes;
        /// <summary>Reached its end (<see cref="EyeRecordings.Complete"/>): only these are trained on.</summary>
        public bool Complete;
        /// <summary>The categories (<see cref="EyeCategories"/>) this recording has prompts of, in recording order.</summary>
        public List<string> Categories = new List<string>();
        /// <summary>The categories of it that are left out of training (<see cref="EyeRecordings.SetIgnored"/>).</summary>
        public HashSet<string> Ignored = new HashSet<string>();

        public string Title => (Started?.ToString("d MMM yyyy, HH:mm", CultureInfo.CurrentCulture) ?? Path.GetFileName(Folder)) + " · " + What;

        public string Details
        {
            get
            {
                var parts = new List<string>();
                if (!double.IsNaN(Seconds)) parts.Add(Seconds >= 90 ? Math.Round(Seconds / 60).ToString("0", CultureInfo.CurrentCulture) + " min" : Math.Round(Seconds).ToString("0", CultureInfo.CurrentCulture) + " s");
                parts.Add(Frames.ToString("N0", CultureInfo.CurrentCulture) + " frames");
                parts.Add((Bytes / 1e6).ToString("0", CultureInfo.CurrentCulture) + " MB");
                if (!Complete) parts.Add("incomplete, not used for training");
                if (Ignored.Count > 0) parts.Add("left out of training: " + string.Join(", ", EyeCategories.Ids.Where(Ignored.Contains).Select(EyeCategories.Name)));
                return string.Join(" · ", parts);
            }
        }
    }

    /// <summary>
    /// A headset type's recordings (sessions folder): which reached their end, listing them, and removing one. A recording or
    /// calibration section that doesn't reach its done screen is incomplete: it is removed when it stops, and the trainer leaves out
    /// any that are left (dae_eye's Session.complete, the same rule).
    /// </summary>
    public static class EyeRecordings
    {
        /// <summary>How a recording folder goes: to the Recycle Bin. AppTests deletes outright, so its sandbox stays out of it.</summary>
        public static Action<string> RemoveFolder = dir => Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(dir,
            Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

        static Dictionary<string, object> Meta(string folder)
        {
            try { return new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Path.Combine(folder, "meta.json"), Encoding.UTF8)) as Dictionary<string, object>; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { return null; }
        }

        static bool Complete(Dictionary<string, object> m) =>
            m != null && m.TryGetValue("ended", out var end) && end is string s && s.Length > 0 && !(m.TryGetValue("aborted", out var a) && a is bool b && b);

        /// <summary>meta.json "note" of a refresh recording (<see cref="EyeProtocol.BuildRefresh"/>).</summary>
        public const string RefreshNote = "refresh";

        static bool IsRefresh(Dictionary<string, object> m) => m != null && m.TryGetValue("note", out var n) && n as string == RefreshNote;

        /// <summary>
        /// A refresh recording: a few prompts of a category, so it neither counts as the category's last recording nor is measured
        /// from for the calibration.
        /// </summary>
        public static bool IsRefresh(string folder) => IsRefresh(Meta(folder));

        static string KindOf(Dictionary<string, object> m)
        {
            object v;
            return m == null ? "Recording"
                : m.TryGetValue("quick", out v) && v is bool q && q ? "Short test recording"
                : IsRefresh(m) ? "Refresh"
                : m.TryGetValue("topup", out v) && v is bool tu && tu || m.TryGetValue("note", out v) && v as string == "top-up" ? "Top-up"
                : "Full recording";
        }

        /// <summary>There is a complete full recording (not a top-up, refresh, category or short test): what a refresh adds to.</summary>
        public static bool HasFull(string sessionsDir) =>
            EyeSessionFiles.Sessions(sessionsDir).Any(dir => Meta(dir) is Dictionary<string, object> m && Complete(m) && KindOf(m) == "Full recording"
                && !m.ContainsKey("category") && !m.ContainsKey("section"));

        /// <summary>The file that lists what training leaves out of a recording (dae_eye's IGNORED_FILE).</summary>
        public const string IgnoredFile = "ignored.json";

        static IEnumerable<Dictionary<string, object>> StepsOf(Dictionary<string, object> m) =>
            m != null && m.TryGetValue("steps", out var v) && v is System.Collections.IEnumerable list ? list.OfType<Dictionary<string, object>>() : Enumerable.Empty<Dictionary<string, object>>();

        static string CategoryOfStep(Dictionary<string, object> st) =>
            st.TryGetValue("discarded", out var d) && d is bool gone && gone ? null : // an abandoned attempt: nothing of it was kept
            st.TryGetValue("category", out var c) && c is string cs && cs.Length > 0 ? cs : st.TryGetValue("phase", out var p) ? EyeCategories.OfPhase(p as string ?? "") : null;

        /// <summary>
        /// The category of a labels.csv row (its step index and phase): the one meta.json records for the step, as the same phase can
        /// belong to more than one (Wide's relaxed hold); only a recording from before the categories goes by the phase.
        /// </summary>
        public static Func<int, string, string> CategoryByStep(string folder)
        {
            var steps = StepsOf(Meta(folder)).ToList();
            if (!steps.Any(st => st.TryGetValue("category", out var c) && c is string)) return (i, phase) => EyeCategories.OfPhase(phase);
            return (i, phase) => i >= 0 && i < steps.Count ? CategoryOfStep(steps[i]) : null;
        }

        /// <summary>The categories a recording has prompts of, in recording order: from the "category" of its steps, else their phases (recordings from before the categories).</summary>
        public static List<string> CategoriesIn(string folder) => CategoriesIn(Meta(folder));

        static List<string> CategoriesIn(Dictionary<string, object> m)
        {
            var have = new HashSet<string>(StepsOf(m).Select(CategoryOfStep).Where(c => c != null && EyeCategories.Is(c)));
            return EyeCategories.Ids.Where(have.Contains).ToList();
        }

        /// <summary>The categories of a recording that training leaves out (ignored.json); none without the file or when it can't be read.</summary>
        public static HashSet<string> Ignored(string folder)
        {
            try
            {
                if (new JavaScriptSerializer().DeserializeObject(File.ReadAllText(Path.Combine(folder, IgnoredFile), Encoding.UTF8)) is Dictionary<string, object> d
                    && d.TryGetValue("categories", out var c) && c is System.Collections.IEnumerable list)
                    return new HashSet<string>(list.OfType<string>().Where(EyeCategories.Is));
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is InvalidOperationException) { }
            return new HashSet<string>();
        }

        /// <summary>
        /// Leaves a category of a recording out of training (or back in): writes (or removes) ignored.json, which lists the category and
        /// the indexes of its steps (the trainer drops the rows of those steps). The recording itself is untouched. Null when done, else why not.
        /// </summary>
        public static string SetIgnored(string folder, string category, bool ignore)
        {
            if (!EyeCategories.Is(category)) return "No category " + category + ".";
            var m = Meta(folder);
            if (m == null) return "The recording has no readable meta.json.";
            var set = Ignored(folder);
            if (ignore) set.Add(category); else set.Remove(category);
            string path = Path.Combine(folder, IgnoredFile);
            try
            {
                if (set.Count == 0) { if (File.Exists(path)) File.Delete(path); return null; }
                var steps = StepsOf(m).Select((st, i) => (st, i)).Where(x => { var c = CategoryOfStep(x.st); return c != null && set.Contains(c); }).Select(x => x.i).ToList();
                var cats = EyeCategories.Ids.Where(set.Contains).ToList();
                File.WriteAllText(path, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { ["categories"] = cats, ["steps"] = steps }), new UTF8Encoding(false));
                return null;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { return e.Message; }
        }

        /// <summary>
        /// The newest complete recording that has prompts of <paramref name="category"/> and does not leave it out of training: a category
        /// recorded on its own, a full recording, a top-up, or an older calibration section's (never a refresh, <see cref="IsRefresh(string)"/>).
        /// Null when there is none.
        /// </summary>
        public static string Latest(string sessionsDir, string category)
        {
            foreach (var dir in EyeSessionFiles.Sessions(sessionsDir))
            {
                var m = Meta(dir);
                if (!Complete(m) || IsRefresh(m) || !CategoriesIn(m).Contains(category) || Ignored(dir).Contains(category)) continue;
                return dir;
            }
            return null;
        }

        /// <summary>Reached its end: meta.json (written when it ends) says when, and not that it was stopped. Crashed ones have none.</summary>
        public static bool Complete(string folder) => Complete(Meta(folder));

        /// <summary>The recordings (folders with labels.csv), newest first.</summary>
        public static List<EyeRecordingInfo> List(string sessionsDir)
        {
            var list = new List<EyeRecordingInfo>();
            foreach (var dir in EyeSessionFiles.Sessions(sessionsDir))
            {
                var m = Meta(dir);
                var info = new EyeRecordingInfo { Folder = dir, Complete = Complete(m) };
                if (DateTime.TryParseExact(Path.GetFileName(dir), "yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) info.Started = t;
                object v;
                string section = m != null && m.TryGetValue("category", out v) && v is string cat ? cat : m != null && m.TryGetValue("section", out v) ? v as string : null;
                info.Categories = CategoriesIn(m);
                info.Ignored = Ignored(dir);
                info.What = section != null ? (EyeCategories.Is(section) ? "Quick training: " : "") + EyeSections.Name(section)
                    : KindOf(m);
                if (m != null && m.TryGetValue("frames_saved", out v) && v is Dictionary<string, object> fs)
                    info.Frames = fs.Values.Sum(x => (long)EyeConfig.Number(x));
                else
                    try { info.Frames = Math.Max(0, File.ReadLines(Path.Combine(dir, "labels.csv")).LongCount() - 1); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                if (m != null && m.TryGetValue("started", out var s0) && m.TryGetValue("ended", out var s1)
                    && DateTime.TryParse(s0 as string, CultureInfo.InvariantCulture, DateTimeStyles.None, out var a) && DateTime.TryParse(s1 as string, CultureInfo.InvariantCulture, DateTimeStyles.None, out var b))
                    info.Seconds = (b - a).TotalSeconds;
                try { info.Bytes = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                list.Add(info);
            }
            return list;
        }

        /// <summary>Removes a recording folder (<see cref="RemoveFolder"/>); null when it is gone, else why not.</summary>
        public static string Remove(string folder)
        {
            try { RemoveFolder(folder); return Directory.Exists(folder) ? "it is still there" : null; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is OperationCanceledException || e is System.Security.SecurityException) { return e.Message; }
        }
    }
}
