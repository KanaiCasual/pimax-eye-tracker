using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DreamAirEye.Eye;

static partial class Program
{
    sealed class RecordingCamera : IEyeFrameSource
    {
        GrayFrame frame;
        public long Seq => frame?.Seq ?? -1;
        public GrayFrame Latest() => frame;
        public bool Connected => frame != null;
        public double Fps => Connected ? 120 : 0;
        public string Error { get; set; }
        public event Action FrameArrived;

        public void Push(long seq, double t, byte[] pixels)
        {
            frame = new GrayFrame(200, 200, pixels) { Seq = seq, T = t };
            FrameArrived?.Invoke();
        }
    }

    static void EyeCameraRecording()
    {
        // Different eyes, unequal quadrants and four grey levels, with edges on JPEG block boundaries.
        var a = new byte[200 * 200];
        var b = new byte[a.Length];
        for (int y = 0; y < 200; y++)
            for (int x = 0; x < 200; x++)
            {
                int i = y * 200 + x;
                a[i] = (byte)(16 + (x >= 80 ? 60 : 0) + (y >= 120 ? 140 : 0));
                b[i] = (byte)(255 - a[i]);
            }

        void CheckFrame(string folder, string side, byte[] expected, string seq, string time)
        {
            var row = File.ReadLines(Path.Combine(folder, "labels.csv")).Select(l => l.Split(',')).Single(r => r[1] == side);
            var jpeg = File.ReadAllBytes(Path.Combine(folder, side + ".bin"));
            Check(row[2] == "0" && int.Parse(row[3]) == jpeg.Length && row[4] == seq && row[5] == time,
                  side + ": one accepted frame, with its own JPEG range, camera sequence and session time");
            using (var stream = new MemoryStream(jpeg, false))
            {
                var image = new JpegBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                Check(image.Format == PixelFormats.Gray8, side + ": saved as a single-channel JPEG");
            }
            var decoded = EyePreprocess.Decode(jpeg);
            Check(decoded != null && decoded.Width == 200 && decoded.Height == 200
                  && !decoded.Pixels.Where((v, i) => Math.Abs(v - expected[i]) > 2).Any(),
                  side + ": all four grey levels stay in the original camera orientation, without a crop or mirror");
        }

        string sessions = Path.Combine(sandbox, "eye-camera-recording");
        var rc = new EyeRecorderSettings { SaveFpsCap = 60 };
        var steps = new List<EyeStep> { new EyeStep { Kind = "fixation", Phase = "centre", Duration = 1 } };
        var left = new RecordingCamera();
        var right = new RecordingCamera();
        var rec = new EyeRecording(steps, rc, sessions, 64, null, left, right);
        rec.Advance(10);
        left.Push(1, 10.5, b);
        right.Push(1, 10.5, a);
        rec.Advance(11);
        left.Push(2, 11.125, a);
        left.Push(3, 11.13, b); // within the FPS cap
        right.Push(7, 11.25, b);
        right.Push(7, 11.5, a); // duplicate sequence
        rec.Advance(12);
        rec.End(false, null); // drains the background writer
        CheckFrame(rec.Folder, "left", a, "2", "0.125");
        CheckFrame(rec.Folder, "right", b, "7", "0.25");

        var section = new EyeSection(EyeSections.Close, rc, null, sessions, 64, left, right);
        section.Advance(20);
        left.Push(4, 20.5, a); // during the pause
        section.Continue();
        section.Advance(21);
        section.Advance(22.2);
        left.Push(5, 22.25, b);
        right.Push(8, 22.25, a); // a section with one eye only is not kept
        section.End(false, null);
        CheckFrame(section.Folder, "left", b, "5", "2.25");

        var missing = new RecordingCamera { Error = "Right camera is busy." };
        var timeout = new EyeRecording(steps, rc, sessions, 64, null, left, missing);
        string message = null;
        timeout.Finished += (folder, text) => message = text;
        timeout.Advance(30);
        left.Push(6, 31, a);
        var prompt = timeout.Advance(31 + EyeRecording.StreamWaitS);
        timeout.End(false, null);
        Check(prompt.Done && timeout.Folder == null && message.Contains(missing.Error),
              "a missing camera reports its own error");
    }
}
