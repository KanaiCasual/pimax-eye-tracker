using System;
using System.Linq;
using DreamAirEye.Eye;
using DreamAirEye.Views;

// The live view's overlay: where the image finders drop out (the lids and the iris are confident in only 0 to 70 % of the frames on the
// user's recording) the model's own lid curves and iris, which are there in every frame and follow the image's to a pixel or two, are drawn.
static partial class Program
{
    static void EyeOverlayModelFallback()
    {
        var flat = Enumerable.Repeat((byte)128, 112 * 112).ToArray();
        int n = EyeRaw.LidU.Length;
        var up = Enumerable.Repeat(0.40f, n).ToArray(); var lo = Enumerable.Repeat(0.62f, n).ToArray();
        var seen = new EyeRaw { Present = true, Open = 1, HasIris = true, IrisU = 0.5f, IrisV = 0.5f, IrisR = 0.18f, IrisVisible = 0.9f, LidUpper = up, LidLower = lo };
        var d = EyeOverlayData.For(flat, 112, seen, null);
        Check(!d.TrackedLids && d.LidsFromModel && d.IrisFromModel,
              "a picture with no confident lids or iris, and a model that has both: its lid curves and iris are drawn as the lids and iris");
        var tracked = EyeOverlayData.For(SyntheticEye(UpperTruth, LowerTruth, true), 112, seen, null);
        Check(tracked.TrackedLids && !tracked.LidsFromModel, "confident lids in the picture win over the model's curves");
        var unsure = seen; unsure.IrisVisible = 0.2f;
        Check(!EyeOverlayData.For(flat, 112, unsure, null).IrisFromModel, "a model that thinks the iris is hidden (a closed eye) gets no iris drawn");
        var plain = new EyeRaw { Present = true, Open = 1 };
        var old = EyeOverlayData.For(flat, 112, plain, null);
        Check(!old.LidsFromModel && !old.IrisFromModel && old.HasModel && !old.TrackedLids,
              "a model without lid and iris outputs: nothing from the model's shapes, the openness lines stand in as before");
    }
}
