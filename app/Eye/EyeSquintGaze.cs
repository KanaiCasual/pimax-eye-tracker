// Gaze while an eye squints hard: the pupil is under the lids, the picture has nothing to say about where the eye points, and the model's
// gaze slides to the centre. The gaze is then held where it was last read well.
using System;

namespace DreamAirEye.Eye
{
    /// <summary>A model that can say how well it reads the gaze of a squinted eye (<see cref="EyeSquintGaze.Floor"/>).</summary>
    public interface ISquintGazeSource
    {
        /// <summary>model_meta.json heldout.squint_gaze_hard_err_deg of the running model; NaN when unknown.</summary>
        double SquintGazeErrDeg { get; }
    }

    /// <summary>
    /// Holds an eye's gaze through a squint. Measured on the user's 2026-12-15 recording (every frame with the gaze target 10° or more off
    /// centre, by the model's own squint reading): below 0.3 the model gives 98 % of the target's angle (1.3° off); 0.3–0.5 88 %; 0.5–0.65
    /// 69 %; 0.65–0.8 38 % (9° off); from 0.8 on 23–30 % (12–15° off) with the pupil found in the picture in 0–3 % of the frames. At 0.9 and
    /// over the lids are almost shut (only lashes are seen). That model had never been taught a squinted eye's gaze: every recording
    /// marked the squint prompts "no gaze". Taught from the dot's place on those prompts (2026-12-21), the same recordings gave 9° at a
    /// hard squint on an unseen recording (14° untaught) and 0.5° on the ones it trained on: it learns the five squint spots by heart, so
    /// the squint prompts now cover 13 places and two moving dots, and the hold gives way as the model's measured squint gaze error
    /// falls (<see cref="Floor"/>). The model's own pupil / iris "visible" outputs stay at 0.85 to 1.0 throughout and tell nothing.
    /// <para>
    /// So the gaze is trusted fully up to <see cref="TrustFrom"/> and not at all from <see cref="TrustTo"/>, linearly between, and what is
    /// not trusted is taken from the gaze last read at (nearly) full trust. The held gaze is kept <c>squint_gaze_hold_s</c> seconds, then
    /// let go over <see cref="FadeS"/> so a squint that goes on is not held for ever.
    /// </para>
    /// </summary>
    public sealed class EyeSquintGaze
    {
        public const double TrustFrom = 0.35, TrustTo = 0.85;
        /// <summary>The trust at which the gaze counts as read well and becomes the held one.</summary>
        public const double FullAt = 0.99;
        public const double FadeS = 1.0;
        public const double DefaultHoldS = 3.0;

        double heldYaw, heldPitch, fullT = double.NaN;
        bool has;

        /// <summary>
        /// The squint gaze error (the model's, on hard squints, on its held-out recording) at which the hold is still fully needed, and the
        /// one at which it is not needed at all: between, the share of the gaze that is trusted whatever the squint grows linearly
        /// (<see cref="Floor"/>). A model never taught the gaze of a squinted eye was 14° off there (the 2026-12-21 measurement); one taught
        /// it from the five squint spots, 9°; unknown: the hold as it always was. Replayed through this very hold on an unseen recording
        /// (2026-12-22, a model with a 7.1° hard-squint error, squint prompts read over 0.8): hold off 6.8° mean error; this hold at the
        /// old floor of 0.6 8.5°; the hold as it was for an untaught model 12.0°. At that accuracy the hold costs more than the model's
        /// own slide to the centre, so it is off from 8° and under and fades in to full by 14°.
        /// </summary>
        public const double FloorFromDeg = 14, FloorToDeg = 8;

        /// <summary>The share of the model's gaze trusted at any squint, 0..1, from its measured squint gaze error (NaN: 0).</summary>
        public static double Floor(double squintGazeErrDeg)
        {
            if (double.IsNaN(squintGazeErrDeg)) return 0;
            double k = (FloorFromDeg - squintGazeErrDeg) / (FloorFromDeg - FloorToDeg);
            return k < 0 ? 0 : k > 1 ? 1 : k;
        }

        /// <summary>How far the gaze of an eye reading <paramref name="squint"/> (the model's, 0..1) can be trusted: 1 down to <paramref name="floor"/> (0 for a model that cannot read a squinted eye).</summary>
        public static double Trust(double squint, double floor = 0)
        {
            double k = (TrustTo - squint) / (TrustTo - TrustFrom);
            k = k < 0 ? 0 : k > 1 ? 1 : k;
            return floor + (1.0 - floor) * k;
        }

        public void Reset() { has = false; fullT = double.NaN; }

        /// <summary>
        /// The gaze to use at time <paramref name="t"/>: the model's (<paramref name="yaw"/>, <paramref name="pitch"/>) moved toward the held one
        /// by what is not trusted. Nothing held yet, or <paramref name="holdS"/> 0 (off): the model's gaze as it is.
        /// </summary>
        public void Apply(double trust, double holdS, double t, ref double yaw, ref double pitch)
        {
            if (holdS <= 0) { has = false; return; }
            if (trust >= FullAt) { heldYaw = yaw; heldPitch = pitch; fullT = t; has = true; return; }
            if (!has) return;
            double age = t - fullT;
            double fade = age <= holdS ? 1.0 : Math.Max(0.0, 1.0 - (age - holdS) / FadeS);
            double k = (1.0 - trust) * fade;
            yaw += k * (heldYaw - yaw);
            pitch += k * (heldPitch - pitch);
        }
    }
}
