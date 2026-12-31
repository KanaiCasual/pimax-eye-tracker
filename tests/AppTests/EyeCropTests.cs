using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using DreamAirEye.Backend;
using DreamAirEye.Eye;

// The eye crop the trainer uses (config.json model.crop, EyeCrop): saved and read back with the file's other keys kept, refused when
// it can't be a crop, and handed to the trainer as its --crop / --crop-rect flag; and a whole-frame the app model never moved by a slip.
static partial class Program
{
    static void EyeCropConfig()
    {
        string dir = Path.Combine(sandbox, "eye-crop");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "config.json");
        File.WriteAllText(path, "{\"config_version\":5,\"model\":{\"ipd_mm\":61.5,\"future_key\":{\"a\":1}},\"live\":{\"gaze_gain\":1.25}}");
        var c = EyeConfig.Load(path);
        Check(c.Crop.Mode == EyeCrop.Kind.Auto && c.Crop.Rect(false) == null && new EyeConfig().Crop.Mode == EyeCrop.Kind.Auto, "no crop in the file: automatic (the trainer picks it)");

        c.Crop = EyeCrop.Full; c.Save(path);
        string text = File.ReadAllText(path);
        var full = EyeConfig.Load(path);
        Check(full.Crop.Mode == EyeCrop.Kind.Full && full.Crop.Rect(true).SequenceEqual(new[] { 0.0, 0.0, 1.0, 1.0 }) && text.Contains("\"crop\":\"full\"")
              && text.Contains("\"future_key\":{\"a\":1}") && text.Contains("\"config_version\":5") && full.IpdMm == 61.5 && full.GazeGain == 1.25,
              "the whole frame saved as model.crop \"full\" and read back; the file's other keys (and ones the app doesn't know) kept");

        var mine = EyeCrop.Custom(new[] { 0.05, 0.0, 0.7, 0.65 }, new[] { 0.3, 0.025, 0.955, 0.6 });
        full.Crop = mine; full.Save(path);
        var back = EyeConfig.Load(path);
        Check(mine != null && back.Crop.Mode == EyeCrop.Kind.Custom && back.Crop.Same(mine) && back.Crop.Rect(false).SequenceEqual(new[] { 0.05, 0.0, 0.7, 0.65 })
              && back.Crop.Rect(true).SequenceEqual(new[] { 0.3, 0.025, 0.955, 0.6 }) && File.ReadAllText(path).Contains("\"future_key\":{\"a\":1}"),
              "the user's own rectangles saved per eye ({\"left\": [...], \"right\": [...]}) and read back exactly, other keys kept");
        back.Crop.Rect(false)[0] = 0.5;
        Check(back.Crop.Rect(false)[0] == 0.05, "a crop can't be changed through the rectangle it hands out");

        // what can't be a crop is ignored: the default (automatic) stays
        string[] bad =
        {
            "\"crop\":\"middle\"", "\"crop\":3", "\"crop\":{\"left\":[0,0,0.68,0.68]}", "\"crop\":{\"left\":[0,0,0.68],\"right\":[0.32,0,1,0.68]}",
            "\"crop\":{\"left\":[-0.1,0,0.68,0.68],\"right\":[0.32,0,1,0.68]}", "\"crop\":{\"left\":[0,0,0.68,0.68],\"right\":[0.32,0,1.2,0.68]}",
            "\"crop\":{\"left\":[0,0,0.2,0.68],\"right\":[0.32,0,1,0.68]}", "\"crop\":{\"left\":[0.6,0,0.1,0.68],\"right\":[0.32,0,1,0.68]}",
            "\"crop\":{\"left\":[0,0,\"x\",0.68],\"right\":[0.32,0,1,0.68]}",
        };
        int ignored = 0;
        foreach (var b in bad)
        {
            File.WriteAllText(path, "{\"model\":{" + b + "}}");
            if (EyeConfig.Load(path).Crop.Mode == EyeCrop.Kind.Auto) ignored++;
        }
        File.WriteAllText(path, "{\"model\":{\"crop\":{\"left\":[0,0,0.68,0.68],\"right\":[0.32,0,1,0.68]}}}");
        var typed = EyeConfig.Load(path).Crop;
        Check(ignored == bad.Length && typed.Mode == EyeCrop.Kind.Custom && typed.Rect(true).SequenceEqual(new[] { 0.32, 0.0, 1.0, 0.68 }),
              "an unknown word, a missing eye, three numbers, a rectangle outside the frame, under 0.3 of it or back to front: ignored (" + ignored + " of " + bad.Length + "); a written one read");
        Check(EyeCrop.Custom(new[] { 0.06, 0.0, 0.36, 0.3 }, new[] { 0.0, 0.0, 1.0, 1.0 }) != null && EyeCrop.Custom(new[] { 0.06, 0.0, 0.35, 0.3 }, new[] { 0.0, 0.0, 1.0, 1.0 }) == null,
              "a custom rectangle of exactly 0.3 of the frame is allowed (0.36 − 0.06 in floating point), 0.29 is not");
    }

    static void EyeCropTrainerFlag()
    {
        const string head = "-u -m dae_eye.train --data \"C:\\x\\sessions\" --out \"C:\\x\" --ipd 63.5";
        var mine = EyeCrop.Custom(new[] { 0.05, 0.0, 0.7, 0.65 }, new[] { 0.3, 0.025, 0.955, 0.6 });
        Check(EyeTrainer.Arguments(@"C:\x\sessions", @"C:\x", 63.5, 0, crop: EyeCrop.Auto) == head + " --crop auto"
              && EyeTrainer.Arguments(@"C:\x\sessions", @"C:\x", 63.5, 3, true, EyeCrop.Full) == head + " --epochs 3 --fresh --crop full"
              && EyeTrainer.Arguments(@"C:\x\sessions", @"C:\x", 63.5, 0, crop: mine) == head + " --crop-rect \"0.05,0,0.7,0.65;0.3,0.025,0.955,0.6\""
              && EyeTrainer.Arguments(@"C:\x\sessions", @"C:\x", 63.5, 0) == head,
              "the trainer is told the crop: --crop auto, --crop full, or --crop-rect \"left;right\" with invariant decimals (no crop given: none)");
    }

    static void EyeCropWholeFrameModel()
    {
        // a model trained on the whole frame (train.py --crop full): crop [0, 0, 1, 1], crop_px [0, 0, 200, 200]
        string json = V3MetaJson(2.0).Replace("\"left\": [0.0, 0.0, 0.68, 0.68], \"right\": [0.32, 0.0, 1.0, 0.68]", "\"left\": [0.0, 0.0, 1.0, 1.0], \"right\": [0.0, 0.0, 1.0, 1.0]")
                                     .Replace("\"left\": [0, 0, 136, 136], \"right\": [64, 0, 136, 136]", "\"left\": [0, 0, 200, 200], \"right\": [0, 0, 200, 200]");
        var spec = EyeInputSpec.FromMeta(JsonDict(json), out string refusal);
        var px = new byte[200 * 200];
        for (int i = 0; i < px.Length; i++) px[i] = (byte)((i * 7 + (i / 200) * 13) & 255);
        var frame = new GrayFrame(200, 200, px);
        var o = new EyeSlipOffset(-17, 23);
        spec.CropRect(true, 200, 200, o, out int x, out int y, out int w, out int h);
        spec.InputToCamera(true, 0.5, 0.5, 200, 200, o, out double cx, out double cy);
        Check(spec != null && refusal == null && spec.V3Model && x == 0 && y == 0 && w == 200 && h == 200 && cx == 100 && cy == 100
              && spec.Prep(frame, true, o).SequenceEqual(EyePreprocess.PrepU8(frame, true, 112)),
              "a whole-frame the app model: a slip offset can't move its crop (it would leave the frame), the input is the whole frame as prep_u8");
    }
}
