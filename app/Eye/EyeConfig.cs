// Eye tracking engine configuration: DreamAirEye\eye\<TypeKey>\config.json.
// The "live" key names and defaults are those of Dream Air Eye Tracking (eyetrack/config.py), Copyright (C) 2026
// Venti FBT LLC, used with the author's permission (see ATTRIBUTION.txt), so a user can copy values across.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Web.Script.Serialization;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// Engine settings. Sections and keys:
    /// <list type="bullet">
    /// <item>top level: <c>engine</c> ("cnn" | "none").</item>
    /// <item><c>model</c>: <c>ipd_mm</c>, <c>provider</c> ("auto" | "cpu" | "directml"), <c>threads</c>, <c>crop</c> (<see cref="EyeCrop"/>).</item>
    /// <item><c>live</c>: the original's post-processing keys, the outlier gate (§6), the outputs and <c>pair_wait_ms</c>.</item>
    /// </list>
    /// Keys this class does not know are kept when the file is saved again.
    /// </summary>
    public sealed class EyeConfig
    {
        public string Engine = "cnn";

        // model
        public double IpdMm = 64.0;
        public string Provider = "auto";
        /// <summary>ORT intra-op threads. 1: S1's benchmark on the user's model, batch 2 at 60 Hz, gave p50 4.6 ms at 29 % of a core; 2 threads saved 0.3 ms for 75 % more CPU.</summary>
        public int Threads = 1;
        /// <summary>The eye crop the next training uses (EyeTrainer.Arguments); the running model keeps its own (model_meta.json).</summary>
        public EyeCrop Crop = EyeCrop.Auto;

        // live: the original's keys
        public double GazeGain = 1.0, PitchOffsetDeg = 0.0, YawOffsetDeg = 0.0, MaxGazeDeg = 45.0;
        public double GazeMinCutoff = 1.2, GazeBeta = 0.04, LidMinCutoff = 6.0, LidBeta = 1.0;
        public bool Pupils = true;
        public double BlinkCloseBelow = 0.35;
        public bool WinkEnabled = true;
        public double LidLink = 0.65, SideLinkBoost = 0.8;
        public bool FuseEyes = true, InvertX = false, InvertY = false;
        public double ExpressionLink = 0.75, WideLidBoost = 0.3, BrowLink = 0.6, BrowGain = 0.0;
        /// <summary>
        /// Keep the gaze aligned by itself (<see cref="EyeAutoAlign"/>), at most <see cref="AlignMaxDeg"/> either way. New keys: the
        /// original's auto_drift and drift_max_deg were copied but never ran, and saved files say auto_drift false.
        /// </summary>
        public bool AutoEyelids = true, AutoAlign = true;
        /// <summary>Follow headset slips (<see cref="EyeSlipFollower"/>): each eye's crop moves with the face in its camera picture. Off: never moved, nothing measured.</summary>
        public bool SlipFollow = true;
        public double AlignMaxDeg = 5.0, SquintGain = 1.0, WideGain = 1.0;

        // live: The app's per-eye processing
        /// <summary>
        /// "independent" (The app's default): each eye's gaze, eyelid, squint and wide come from its own model output and filters; an eye
        /// borrows the other eye's gaze only while it is lost, and the eyelids are linked only during a blink both eyes start within
        /// <see cref="BlinkPairMs"/>. lid_link, side_link_boost, wink_enabled, fuse_eyes, expression_link and max_vergence_deg are not
        /// used there. "fused": the original's live.py post-processing (one fused gaze plus a clamped vergence; eyelids, squint and wide
        /// pulled toward each other), kept for parity with the original. A config without the key is independent.
        /// </summary>
        public string EyeMode = "independent";
        public bool Independent => !string.Equals(EyeMode, "fused", StringComparison.OrdinalIgnoreCase);
        /// <summary>Independent mode: an eye that stops borrowing blends back from the borrowed gaze to its own over this long.</summary>
        public double BorrowBlendMs = 100.0;
        /// <summary>Independent mode: a borrowing eye gets the other eye's gaze plus the last offset seen between them, decaying to 0 with this time constant.</summary>
        public double BorrowOffsetDecayS = 1.0;
        /// <summary>Independent mode: both eyes starting to close within this long is a blink; only then are the eyelids linked (until both reopen).</summary>
        public double BlinkPairMs = 80.0;
        /// <summary>Independent mode, gate rule 2: eyes pointing apart (right yaw minus left yaw) by more than this is not physical.</summary>
        public double MaxDivergenceDeg = 12.0;

        // live: outlier gate (design §6). OutlierGate false with eye_mode "fused" = the original's post-processing exactly.
        public bool OutlierGate = true;
        public double GateLogvarAbs = -2.5, GateLogvarRel = 2.0, MaxVergenceDeg = 10.0, MaxPitchDiffDeg = 6.0;
        public double JumpDeg = 8.0, JumpConfirmDeg = 3.0;
        public int JumpConfirmFrames = 1, JumpMaxHeldFrames = 6, LidConfirmFrames = 2;
        public double HoldMs = 150.0;
        /// <summary>Seconds a hard squint keeps the gaze last read well (<see cref="EyeSquintGaze"/>); 0 turns the hold off.</summary>
        public double SquintGazeHoldS = EyeSquintGaze.DefaultHoldS;

        // live: outputs and frame pairing
        public bool SendVrcft = true, SendEtvr = false;
        public int EtvrPort = 8889;
        public double PairWaitMs = 3.0;

        sealed class Key
        {
            public string Section, Name;
            public Func<EyeConfig, object> Get;
            public Action<EyeConfig, object> Set;
            /// <summary>The value may be a JSON object (the others skip one).</summary>
            public bool Object;
        }

        /// <summary>
        /// A JSON number as JavaScriptSerializer returns it (int, long, decimal or double) to double. A decimal goes through its
        /// digits: .NET Framework's decimal-to-double conversion is not always the nearest double.
        /// </summary>
        public static double Number(object o) =>
            o is decimal m ? double.Parse(m.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture) : Convert.ToDouble(o, CultureInfo.InvariantCulture);

        static double D(object o) => Number(o);
        static bool B(object o) => o is bool b ? b : Number(o) != 0;
        static int I(object o) => (int)Math.Round(D(o));
        static string S(object o) => Convert.ToString(o, CultureInfo.InvariantCulture);

        static Key K(string section, string name, Func<EyeConfig, object> get, Action<EyeConfig, object> set) =>
            new Key { Section = section, Name = name, Get = get, Set = set };

        static readonly Key[] Keys =
        {
            K("", "engine", c => c.Engine, (c, v) => c.Engine = S(v)),
            K("model", "ipd_mm", c => c.IpdMm, (c, v) => c.IpdMm = D(v)),
            K("model", "provider", c => c.Provider, (c, v) => c.Provider = S(v)),
            K("model", "threads", c => c.Threads, (c, v) => c.Threads = I(v)),
            new Key { Section = "model", Name = "crop", Get = c => c.Crop.ToJson(), Set = (c, v) => c.Crop = EyeCrop.FromJson(v) ?? c.Crop, Object = true },
            K("live", "gaze_gain", c => c.GazeGain, (c, v) => c.GazeGain = D(v)),
            K("live", "pitch_offset_deg", c => c.PitchOffsetDeg, (c, v) => c.PitchOffsetDeg = D(v)),
            K("live", "yaw_offset_deg", c => c.YawOffsetDeg, (c, v) => c.YawOffsetDeg = D(v)),
            K("live", "max_gaze_deg", c => c.MaxGazeDeg, (c, v) => c.MaxGazeDeg = D(v)),
            K("live", "gaze_min_cutoff", c => c.GazeMinCutoff, (c, v) => c.GazeMinCutoff = D(v)),
            K("live", "gaze_beta", c => c.GazeBeta, (c, v) => c.GazeBeta = D(v)),
            K("live", "lid_min_cutoff", c => c.LidMinCutoff, (c, v) => c.LidMinCutoff = D(v)),
            K("live", "lid_beta", c => c.LidBeta, (c, v) => c.LidBeta = D(v)),
            K("live", "pupils", c => c.Pupils, (c, v) => c.Pupils = B(v)),
            K("live", "blink_close_below", c => c.BlinkCloseBelow, (c, v) => c.BlinkCloseBelow = D(v)),
            K("live", "wink_enabled", c => c.WinkEnabled, (c, v) => c.WinkEnabled = B(v)),
            K("live", "lid_link", c => c.LidLink, (c, v) => c.LidLink = D(v)),
            K("live", "side_link_boost", c => c.SideLinkBoost, (c, v) => c.SideLinkBoost = D(v)),
            K("live", "fuse_eyes", c => c.FuseEyes, (c, v) => c.FuseEyes = B(v)),
            K("live", "invert_x", c => c.InvertX, (c, v) => c.InvertX = B(v)),
            K("live", "invert_y", c => c.InvertY, (c, v) => c.InvertY = B(v)),
            K("live", "expression_link", c => c.ExpressionLink, (c, v) => c.ExpressionLink = D(v)),
            K("live", "wide_lid_boost", c => c.WideLidBoost, (c, v) => c.WideLidBoost = D(v)),
            K("live", "brow_link", c => c.BrowLink, (c, v) => c.BrowLink = D(v)),
            K("live", "brow_gain", c => c.BrowGain, (c, v) => c.BrowGain = D(v)),
            K("live", "auto_eyelids", c => c.AutoEyelids, (c, v) => c.AutoEyelids = B(v)),
            K("live", "auto_align", c => c.AutoAlign, (c, v) => c.AutoAlign = B(v)),
            K("live", "slip_follow", c => c.SlipFollow, (c, v) => c.SlipFollow = B(v)),
            K("live", "align_max_deg", c => c.AlignMaxDeg, (c, v) => c.AlignMaxDeg = D(v)),
            K("live", "squint_gain", c => c.SquintGain, (c, v) => c.SquintGain = D(v)),
            K("live", "wide_gain", c => c.WideGain, (c, v) => c.WideGain = D(v)),
            K("live", "eye_mode", c => c.EyeMode, (c, v) => c.EyeMode = S(v)),
            K("live", "borrow_blend_ms", c => c.BorrowBlendMs, (c, v) => c.BorrowBlendMs = D(v)),
            K("live", "borrow_offset_decay_s", c => c.BorrowOffsetDecayS, (c, v) => c.BorrowOffsetDecayS = D(v)),
            K("live", "blink_pair_ms", c => c.BlinkPairMs, (c, v) => c.BlinkPairMs = D(v)),
            K("live", "max_divergence_deg", c => c.MaxDivergenceDeg, (c, v) => c.MaxDivergenceDeg = D(v)),
            K("live", "outlier_gate", c => c.OutlierGate, (c, v) => c.OutlierGate = B(v)),
            K("live", "gate_logvar_abs", c => c.GateLogvarAbs, (c, v) => c.GateLogvarAbs = D(v)),
            K("live", "gate_logvar_rel", c => c.GateLogvarRel, (c, v) => c.GateLogvarRel = D(v)),
            K("live", "max_vergence_deg", c => c.MaxVergenceDeg, (c, v) => c.MaxVergenceDeg = D(v)),
            K("live", "max_pitch_diff_deg", c => c.MaxPitchDiffDeg, (c, v) => c.MaxPitchDiffDeg = D(v)),
            K("live", "jump_deg", c => c.JumpDeg, (c, v) => c.JumpDeg = D(v)),
            K("live", "jump_confirm_deg", c => c.JumpConfirmDeg, (c, v) => c.JumpConfirmDeg = D(v)),
            K("live", "jump_confirm_frames", c => c.JumpConfirmFrames, (c, v) => c.JumpConfirmFrames = I(v)),
            K("live", "jump_max_held_frames", c => c.JumpMaxHeldFrames, (c, v) => c.JumpMaxHeldFrames = I(v)),
            K("live", "lid_confirm_frames", c => c.LidConfirmFrames, (c, v) => c.LidConfirmFrames = I(v)),
            K("live", "hold_ms", c => c.HoldMs, (c, v) => c.HoldMs = D(v)),
            K("live", "squint_gaze_hold_s", c => c.SquintGazeHoldS, (c, v) => c.SquintGazeHoldS = D(v)),
            K("live", "send_vrcft", c => c.SendVrcft, (c, v) => c.SendVrcft = B(v)),
            K("live", "send_etvr", c => c.SendEtvr, (c, v) => c.SendEtvr = B(v)),
            K("live", "etvr_port", c => c.EtvrPort, (c, v) => c.EtvrPort = I(v)),
            K("live", "pair_wait_ms", c => c.PairWaitMs, (c, v) => c.PairWaitMs = D(v)),
        };

        /// <summary>The file as read, so unknown keys survive a save.</summary>
        Dictionary<string, object> loaded = new Dictionary<string, object>();

        public EyeConfig Clone()
        {
            var c = (EyeConfig)MemberwiseClone();
            c.loaded = new Dictionary<string, object>(loaded);
            return c;
        }

        /// <summary>Applies one section's values (a key the class does not know, or a value of the wrong type, is skipped).</summary>
        public void Apply(string section, IDictionary<string, object> values)
        {
            if (values == null) return;
            foreach (var k in Keys)
            {
                if (k.Section != section || !values.TryGetValue(k.Name, out var v) || v == null || (v is IDictionary<string, object> && !k.Object)) continue;
                try { k.Set(this, v); } catch (FormatException) { } catch (InvalidCastException) { }
            }
        }

        /// <summary>Defaults when the file is missing or unreadable.</summary>
        public static EyeConfig Load(string path)
        {
            var c = new EyeConfig();
            Dictionary<string, object> root = null;
            try
            {
                if (File.Exists(path)) root = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(path, Encoding.UTF8)) as Dictionary<string, object>;
            }
            catch (IOException) { } catch (UnauthorizedAccessException) { } catch (ArgumentException) { } catch (InvalidOperationException) { }
            if (root == null) return c;
            c.loaded = root;
            c.Apply("", root);
            foreach (var section in new[] { "model", "live" })
                if (root.TryGetValue(section, out var s)) c.Apply(section, s as IDictionary<string, object>);
            return c;
        }

        public void Save(string path)
        {
            var root = new Dictionary<string, object>(loaded);
            foreach (var g in Keys.GroupBy(k => k.Section))
            {
                IDictionary<string, object> target = root;
                if (g.Key != "")
                {
                    var sec = root.TryGetValue(g.Key, out var s) && s is IDictionary<string, object> d ? new Dictionary<string, object>(d) : new Dictionary<string, object>();
                    root[g.Key] = sec;
                    target = sec;
                }
                foreach (var k in g) target[k.Name] = k.Get(this);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)));
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, new JavaScriptSerializer().Serialize(root), new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
            loaded = root;
        }
    }

    /// <summary>
    /// config.json <c>model.crop</c>, the eye crop the trainer uses: "auto" (it picks the eye's square from the recordings), "full" (the
    /// whole camera frame) or <c>{"left": [x0, y0, x1, y1], "right": [...]}</c>, the user's own rectangles normalised to the raw
    /// (unmirrored) camera frame. A rectangle that is not square is stretched to the square network input, as any crop.
    /// Immutable.
    /// </summary>
    public sealed class EyeCrop
    {
        public enum Kind { Auto, Full, Custom }

        /// <summary>The smallest custom rectangle each way, as a fraction of the frame (train.py CROP_MIN).</summary>
        public const double MinSize = 0.3;

        public static readonly EyeCrop Auto = new EyeCrop(Kind.Auto, null, null), Full = new EyeCrop(Kind.Full, null, null);

        public readonly Kind Mode;
        readonly double[] left, right;

        EyeCrop(Kind mode, double[] left, double[] right) { Mode = mode; this.left = left; this.right = right; }

        /// <summary>The user's rectangles, rounded to 4 decimals; null when either is not inside 0..1 or smaller than <see cref="MinSize"/> either way.</summary>
        public static EyeCrop Custom(double[] left, double[] right)
        {
            var l = Rounded(left); var r = Rounded(right);
            return l != null && r != null ? new EyeCrop(Kind.Custom, l, r) : null;
        }

        static double[] Rounded(double[] v)
        {
            if (v == null || v.Length != 4 || v.Any(x => double.IsNaN(x) || double.IsInfinity(x))) return null;
            var r = v.Select(x => Math.Round(x, 4)).ToArray();
            return r.All(x => x >= 0 && x <= 1) && r[2] - r[0] >= MinSize - 1e-9 && r[3] - r[1] >= MinSize - 1e-9 ? r : null;
        }

        /// <summary>One eye's rectangle [x0, y0, x1, y1] (a copy): the custom one, the whole frame for <see cref="Full"/>, null for <see cref="Auto"/>.</summary>
        public double[] Rect(bool rightEye) =>
            Mode == Kind.Custom ? (double[])(rightEye ? right : left).Clone() : Mode == Kind.Full ? new[] { 0.0, 0.0, 1.0, 1.0 } : null;

        /// <summary>The config value: "auto", "full" or the rectangles; null when it is none of them.</summary>
        public static EyeCrop FromJson(object v)
        {
            if (v is string s) return string.Equals(s, "auto", StringComparison.OrdinalIgnoreCase) ? Auto : string.Equals(s, "full", StringComparison.OrdinalIgnoreCase) ? Full : null;
            if (!(v is IDictionary<string, object> d)) return null;
            double[] Side(string key)
            {
                if (!d.TryGetValue(key, out var o) || !(o is object[] a) || a.Length != 4) return null;
                try { return a.Select(x => x == null || x is bool || x is string ? double.NaN : EyeConfig.Number(x)).ToArray(); }
                catch (Exception e) when (e is FormatException || e is InvalidCastException || e is OverflowException) { return null; }
            }
            return Custom(Side("left"), Side("right"));
        }

        public object ToJson() =>
            Mode == Kind.Auto ? "auto" : Mode == Kind.Full ? (object)"full"
            : new Dictionary<string, object> { ["left"] = left.Cast<object>().ToArray(), ["right"] = right.Cast<object>().ToArray() };

        /// <summary>The trainer's crop flag: <c>--crop auto|full</c> or <c>--crop-rect "x0,y0,x1,y1;x0,y0,x1,y1"</c> (left;right).</summary>
        public string TrainerArgument()
        {
            if (Mode != Kind.Custom) return "--crop " + (Mode == Kind.Full ? "full" : "auto");
            string Side(double[] r) => string.Join(",", r.Select(x => x.ToString("0.####", CultureInfo.InvariantCulture)));
            return "--crop-rect \"" + Side(left) + ";" + Side(right) + "\"";
        }

        public bool Same(EyeCrop o) =>
            o != null && o.Mode == Mode && (Mode != Kind.Custom || (left.SequenceEqual(o.left) && right.SequenceEqual(o.right)));
    }
}
