// Eye tracking: whether the model sees an eye in a camera's picture at all (its present output, contract v3.3).
using System;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// One eye's "an eye is in the picture" from the model's present output (<see cref="EyeRaw.Seen"/>, a probability per frame),
    /// held steady: the eye counts as gone once the model has said no for <see cref="OffS"/> in a row and as back once it has said yes
    /// for <see cref="OnS"/>. Gone is slower than back so one odd frame never blanks the eye, and a shut eye (a blink) is an eye the
    /// model says yes to. Without the output (an older model) or without a frame, nothing is known and the eye counts as there.
    /// A pause in the frames longer than <see cref="GapS"/> starts the run again, as in <see cref="EyePresence"/>.
    /// </summary>
    public sealed class EyeSeenFilter
    {
        public const double OffS = 0.5, OnS = 0.2, GapS = 0.5;
        /// <summary>Probability above which the model says an eye is there.</summary>
        public const float Threshold = 0.5f;

        bool present = true;
        double lastT = double.NaN, runSince = double.NaN;
        bool runYes;

        /// <summary>An eye is in the picture (true while nothing is known).</summary>
        public bool Present => present;

        /// <summary>One frame's value at time <paramref name="t"/> (seconds); <paramref name="has"/> false when the model has no present output or the eye had no frame.</summary>
        public bool Feed(double t, bool has, float seen)
        {
            if (!has)
            {
                // no value: a stale frame or an older model. The run is broken; after a while of nothing nothing is known again.
                runSince = double.NaN;
                if (!double.IsNaN(lastT) && t - lastT > GapS) Reset();
                return present;
            }
            if (!double.IsNaN(lastT) && t - lastT > GapS) runSince = double.NaN;
            lastT = t;
            bool yes = seen >= Threshold;
            if (double.IsNaN(runSince) || yes != runYes) { runSince = t; runYes = yes; }
            if (yes != present && t - runSince >= (yes ? OnS : OffS)) present = yes;
            return present;
        }

        /// <summary>Nothing known again (another model, or no output): the eye counts as there.</summary>
        public void Reset()
        {
            present = true; lastT = runSince = double.NaN; runYes = false;
        }
    }
}
