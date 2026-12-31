using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.SpeechSynthesis;
using Windows.Storage.Streams;

namespace DreamAirEye.Eye
{
    /// <summary>
    /// What the eye scripts play, built as one sound instead of one call per cue. The old cues were Console.Beep on a thread each (a
    /// blocking, legacy call: two at once cut into each other, and the start varied) and a Windows Desktop voice that every new line
    /// cut off in the middle of a word. Here every cue is mixed in memory by <see cref="EyeMixer"/> and written to one output
    /// stream that stays open (<see cref="EyeAudioOut"/>): tones have a soft start and end, so they never click, two cues that meet
    /// just add up, a tone asked twice at once plays once, and a new voice line fades the old one out instead of chopping it.
    /// </summary>
    public sealed class EyeMixer
    {
        public const int Rate = 44100;
        /// <summary>Tone level (of full scale); the voice is normalised to <see cref="VoicePeak"/>.</summary>
        public const float ToneGain = 0.4f, VoicePeak = 0.7f;
        /// <summary>A tone asked again within this many seconds of the same one starting is the same cue.</summary>
        public const double SameToneWithinS = 0.06;
        public const double AttackS = 0.006, ReleaseS = 0.02, VoiceFadeInS = 0.01, VoiceFadeOutS = 0.025;
        /// <summary>The held guide tone: level, how long it holds after the last ask, its fades, and how fast it follows a new pitch (seconds).</summary>
        public const float GuideGain = 0.2f;
        public const double GuideHoldS = 0.3, GuideFadeInS = 0.03, GuideFadeOutS = 0.08, GuideGlideS = 0.02;
        /// <summary>The voice drops to this under a beep (so a beep is never buried in speech) and comes back over <see cref="DuckReleaseS"/>.</summary>
        public const float DuckTo = 0.45f;
        public const double DuckAttackS = 0.005, DuckReleaseS = 0.15;
        const int MaxTones = 8;

        sealed class Tone { public int Hz, Total, Pos; public double Phase; }
        sealed class Voice { public short[] Pcm; public int Pos, FadeInLeft, FadeOutLeft, FadeOutTotal; }

        readonly object gate = new object();
        readonly List<Tone> tones = new List<Tone>();
        Voice voice, fading;
        double guideTarget, guideHz, guidePhase, guideAmp, duck = 1;
        int guideHold;

        /// <summary>The held guide tone at <paramref name="hz"/> (see <see cref="IEyeCues.Tone"/>).</summary>
        public void Guide(int hz)
        {
            if (hz < 50) return;
            lock (gate)
            {
                if (guideAmp <= 0 && guideHold <= 0) guideHz = hz;
                guideTarget = hz;
                guideHold = (int)(GuideHoldS * Rate);
            }
        }

        /// <summary>A tone of <paramref name="hz"/> for <paramref name="ms"/>; false when it was dropped as the same cue asked twice.</summary>
        public bool Beep(int hz, int ms)
        {
            if (hz < 50 || ms < 10) return false;
            lock (gate)
            {
                foreach (var t in tones) if (t.Hz == hz && t.Pos < SameToneWithinS * Rate) return false;
                if (tones.Count >= MaxTones) return false;
                tones.Add(new Tone { Hz = hz, Total = (int)(ms * 0.001 * Rate) });
                return true;
            }
        }

        /// <summary>Starts a spoken line (mono, <see cref="Rate"/>); what is still being said fades out as it starts.</summary>
        public void Speak(short[] pcm)
        {
            lock (gate)
            {
                StopVoiceLocked();
                if (pcm == null || pcm.Length == 0) return;
                voice = new Voice { Pcm = pcm, FadeInLeft = (int)(VoiceFadeInS * Rate) };
            }
        }

        /// <summary>Lets what is being said fade out.</summary>
        public void CancelSpeech() { lock (gate) StopVoiceLocked(); }

        void StopVoiceLocked()
        {
            if (voice != null)
            {
                int n = (int)(VoiceFadeOutS * Rate);
                fading = voice; fading.FadeOutLeft = fading.FadeOutTotal = n; voice = null;
            }
        }

        /// <summary>
        /// How much louder a pure tone must be, relative to <see cref="GuideRefHz"/>, to sound as loud as it (the 40-phon equal-loudness
        /// contour, ISO 226, between the points below, straight in log frequency). At the same amplitude a tone of 800 Hz sounds about
        /// 8 dB louder than one of 300 Hz, so a guide tone that rose in pitch also rose in loudness.
        /// </summary>
        public static double GuideLoudness(double hz)
        {
            double[] f = { 100, 125, 160, 200, 250, 315, 400, 500, 630, 800, 1000 };
            double[] spl = { 64.4, 60.6, 56.7, 53.4, 50.4, 47.6, 45.0, 43.1, 41.3, 40.1, 40.0 };
            double s;
            if (hz <= f[0]) s = spl[0];
            else if (hz >= f[f.Length - 1]) s = spl[spl.Length - 1];
            else
            {
                int k = 0;
                while (hz > f[k + 1]) k++;
                double u = Math.Log(hz / f[k]) / Math.Log(f[k + 1] / f[k]);
                s = spl[k] + (spl[k + 1] - spl[k]) * u;
            }
            return Math.Pow(10, (s - 50.4) / 20); // 50.4 dB: the level at GuideRefHz
        }
        public const double GuideRefHz = 250;

        /// <summary>True while a voice line is being played.</summary>
        public bool Speaking { get { lock (gate) return voice != null; } }

        /// <summary>True while a tone or a voice line is still sounding.</summary>
        public bool Busy { get { lock (gate) return tones.Count > 0 || voice != null || fading != null || guideAmp > 0 || guideHold > 0; } }

        /// <summary>Mixes the next <paramref name="count"/> samples into <paramref name="dst"/> (silence when nothing plays).</summary>
        public void Render(short[] dst, int offset, int count)
        {
            lock (gate)
            {
                double duckAttack = 1 - Math.Exp(-1 / (DuckAttackS * Rate)), duckRelease = 1 - Math.Exp(-1 / (DuckReleaseS * Rate)), glide = 1 - Math.Exp(-1 / (GuideGlideS * Rate));
                double guideLevel = GuideGain * GuideLoudness(guideHz); // per buffer: the pitch moves slowly
                for (int i = 0; i < count; i++)
                {
                    float x = 0;
                    if (guideHold > 0) { guideHold--; guideAmp = Math.Min(1, guideAmp + 1 / (GuideFadeInS * Rate)); }
                    else guideAmp = Math.Max(0, guideAmp - 1 / (GuideFadeOutS * Rate));
                    if (guideAmp > 0)
                    {
                        guideHz += (guideTarget - guideHz) * glide;
                        x += (float)(Math.Sin(guidePhase) * guideLevel * Smooth(guideAmp));
                        guidePhase += 2 * Math.PI * guideHz / Rate;
                        if (guidePhase > 2 * Math.PI) guidePhase -= 2 * Math.PI;
                    }
                    for (int k = tones.Count - 1; k >= 0; k--)
                    {
                        var t = tones[k];
                        if (t.Pos >= t.Total) { tones.RemoveAt(k); continue; }
                        x += (float)(Math.Sin(t.Phase) * ToneGain * ToneEnvelope(t));
                        t.Phase += 2 * Math.PI * t.Hz / Rate;
                        if (t.Phase > 2 * Math.PI) t.Phase -= 2 * Math.PI;
                        t.Pos++;
                    }
                    duck += ((tones.Count > 0 ? DuckTo : 1) - duck) * (tones.Count > 0 ? duckAttack : duckRelease);
                    x += (float)(duck * (VoiceSample(ref voice, false) + VoiceSample(ref fading, true)));
                    dst[offset + i] = ToShort(x);
                }
            }
        }

        static double ToneEnvelope(Tone t)
        {
            int attack = Math.Max(1, Math.Min((int)(AttackS * Rate), t.Total / 4)), release = Math.Max(1, Math.Min((int)(ReleaseS * Rate), t.Total / 3));
            double a = 1;
            if (t.Pos < attack) a = Smooth((double)t.Pos / attack);
            int left = t.Total - t.Pos;
            if (left < release) a = Math.Min(a, Smooth((double)left / release));
            return a;
        }

        /// <summary>0..1 with no corner at either end (a half cosine).</summary>
        static double Smooth(double u) => 0.5 - 0.5 * Math.Cos(Math.PI * Math.Max(0, Math.Min(1, u)));

        static float VoiceSample(ref Voice v, bool fadingOut)
        {
            if (v == null) return 0;
            if (v.Pos >= v.Pcm.Length) { v = null; return 0; }
            double g = 1.0 / 32768.0;
            if (!fadingOut && v.FadeInLeft > 0) { g *= Smooth(1 - (double)v.FadeInLeft / (VoiceFadeInS * Rate)); v.FadeInLeft--; }
            if (fadingOut)
            {
                if (v.FadeOutLeft <= 0) { v = null; return 0; }
                g *= Smooth((double)v.FadeOutLeft / v.FadeOutTotal); v.FadeOutLeft--;
            }
            return (float)(v.Pcm[v.Pos++] * g);
        }

        static short ToShort(float x)
        {
            // Two cues that meet add up; past 0.8 the sum bends over instead of cutting flat (flat cuts are the static).
            float a = Math.Abs(x);
            if (a > 0.8f) x = Math.Sign(x) * (0.8f + 0.2f * (float)Math.Tanh((a - 0.8f) / 0.2f));
            return (short)Math.Round(x * 32767f);
        }
    }

    /// <summary>
    /// One 16-bit mono output stream on the default device (winmm, so it needs nothing installed), fed from <see cref="EyeMixer"/> in
    /// 20 ms blocks by one thread. It stays open and writes silence between cues, so the device is awake when a tone comes and the
    /// first tone is not clipped. A machine without an output device is silent, not broken.
    /// </summary>
    public sealed class EyeAudioOut : IDisposable
    {
        const int Blocks = 5, BlockSamples = EyeMixer.Rate / 50;
        const uint WaveMapper = 0xFFFFFFFF, WhdrDone = 1;

        [StructLayout(LayoutKind.Sequential)]
        struct WaveFormat { public ushort Tag, Channels; public uint SamplesPerSec, BytesPerSec; public ushort BlockAlign, Bits, Size; }

        [StructLayout(LayoutKind.Sequential)]
        struct WaveHeader { public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved; }

        [DllImport("winmm.dll"), SuppressUnmanagedCodeSecurity] static extern int waveOutOpen(out IntPtr h, uint dev, ref WaveFormat f, IntPtr cb, IntPtr inst, uint flags);
        [DllImport("winmm.dll"), SuppressUnmanagedCodeSecurity] static extern int waveOutPrepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll"), SuppressUnmanagedCodeSecurity] static extern int waveOutUnprepareHeader(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll"), SuppressUnmanagedCodeSecurity] static extern int waveOutWrite(IntPtr h, IntPtr hdr, int size);
        [DllImport("winmm.dll"), SuppressUnmanagedCodeSecurity] static extern int waveOutReset(IntPtr h);
        [DllImport("winmm.dll"), SuppressUnmanagedCodeSecurity] static extern int waveOutClose(IntPtr h);

        readonly EyeMixer mixer;
        readonly Thread thread;
        readonly ManualResetEventSlim stop = new ManualResetEventSlim();
        IntPtr handle;
        readonly IntPtr[] headers = new IntPtr[Blocks], data = new IntPtr[Blocks];
        int blocksWritten;
        long drainUntilTicks;

        /// <summary>Blocks handed to the device so far (a steady count is a steady stream).</summary>
        public int BlocksWritten => Volatile.Read(ref blocksWritten);
        /// <summary>False when there is no output device (everything is then silently dropped).</summary>
        public bool Open => handle != IntPtr.Zero;

        public EyeAudioOut(EyeMixer mixer)
        {
            this.mixer = mixer;
            var f = new WaveFormat { Tag = 1, Channels = 1, SamplesPerSec = EyeMixer.Rate, BlockAlign = 2, BytesPerSec = EyeMixer.Rate * 2, Bits = 16 };
            try { if (waveOutOpen(out handle, WaveMapper, ref f, IntPtr.Zero, IntPtr.Zero, 0) != 0) handle = IntPtr.Zero; }
            catch (Exception) { handle = IntPtr.Zero; }
            if (handle == IntPtr.Zero) return;
            int hs = Marshal.SizeOf(typeof(WaveHeader));
            var block = new short[BlockSamples];
            for (int i = 0; i < Blocks; i++)
            {
                data[i] = Marshal.AllocHGlobal(BlockSamples * 2);
                headers[i] = Marshal.AllocHGlobal(hs);
                Marshal.StructureToPtr(new WaveHeader { Data = data[i], Length = (uint)(BlockSamples * 2) }, headers[i], false);
                waveOutPrepareHeader(handle, headers[i], hs);
                Fill(i, block);
            }
            thread = new Thread(Run) { IsBackground = true, Name = "Eye cues audio", Priority = ThreadPriority.AboveNormal };
            thread.Start();
        }

        void Fill(int i, short[] block)
        {
            mixer.Render(block, 0, BlockSamples);
            Marshal.Copy(block, 0, data[i], BlockSamples);
            waveOutWrite(handle, headers[i], Marshal.SizeOf(typeof(WaveHeader)));
            Interlocked.Increment(ref blocksWritten);
        }

        void Run()
        {
            var block = new short[BlockSamples];
            int next = 0;
            while (!stop.IsSet)
            {
                var h = (WaveHeader)Marshal.PtrToStructure(headers[next], typeof(WaveHeader));
                if ((h.Flags & WhdrDone) != 0) { Fill(next, block); next = (next + 1) % Blocks; continue; }
                if (stop.Wait(4)) break;
                if (drainUntilTicks != 0 && !mixer.Busy && Environment.TickCount >= drainUntilTicks) break;
            }
        }

        /// <summary>Lets what is sounding finish (up to 4 s), then closes the stream. Returns at once.</summary>
        public void Dispose()
        {
            if (handle == IntPtr.Zero) return;
            drainUntilTicks = Math.Max(1, Environment.TickCount + 250);
            var t = thread;
            Task.Run(() =>
            {
                try
                {
                    if (!t.Join(4000)) stop.Set();
                    stop.Set(); t.Join(1000);
                    int hs = Marshal.SizeOf(typeof(WaveHeader));
                    waveOutReset(handle);
                    for (int i = 0; i < Blocks; i++)
                    {
                        waveOutUnprepareHeader(handle, headers[i], hs);
                        Marshal.FreeHGlobal(headers[i]); Marshal.FreeHGlobal(data[i]);
                    }
                    waveOutClose(handle); handle = IntPtr.Zero;
                }
                catch (Exception) { }
            });
        }
    }

    /// <summary>Spoken lines as audio in memory (Windows' own voice, the one chosen in Settings → Speech), so they can be mixed with the tones.</summary>
    public static class EyeSpeech
    {
        /// <summary>
        /// The voice for the lines: Microsoft Hazel (the one the app spoke with before the voices were mixed in memory), else a female
        /// English voice, else a female voice, else Windows' own default (which on this PC is the male George). Index into
        /// <paramref name="voices"/>, or -1 for the default.
        /// </summary>
        public static int ChooseVoice(IReadOnlyList<(string Name, bool Female, string Language)> voices)
        {
            for (int i = 0; i < voices.Count; i++) if (voices[i].Name.IndexOf("Hazel", StringComparison.OrdinalIgnoreCase) >= 0) return i;
            for (int i = 0; i < voices.Count; i++) if (voices[i].Female && (voices[i].Language ?? "").StartsWith("en", StringComparison.OrdinalIgnoreCase)) return i;
            for (int i = 0; i < voices.Count; i++) if (voices[i].Female) return i;
            return -1;
        }

        /// <summary>Sets <paramref name="synth"/> to <see cref="ChooseVoice"/>'s voice; it keeps Windows' default when none is installed.</summary>
        public static void UseVoice(SpeechSynthesizer synth)
        {
            try
            {
                var all = SpeechSynthesizer.AllVoices;
                var list = new List<(string, bool, string)>();
                foreach (var v in all) list.Add((v.DisplayName, v.Gender == VoiceGender.Female, v.Language));
                int k = ChooseVoice(list);
                if (k >= 0) synth.Voice = all[k];
            }
            catch (Exception) { }
        }

        /// <summary>A little slower than the voice's own pace, with a short rest between sentences: the lines are heard with eyes on a dot.</summary>
        const string Rate = "0.95";
        const int SentencePauseMs = 180;

        /// <summary>The line spoken, as mono samples at <see cref="EyeMixer.Rate"/>, trimmed of the silence around it; null when Windows has no voice.</summary>
        public static short[] Render(SpeechSynthesizer synth, string text)
        {
            if (synth == null || string.IsNullOrWhiteSpace(text)) return null;
            byte[] wav = Task.Run(() => SynthesizeAsync(synth, text)).GetAwaiter().GetResult();
            return wav == null ? null : Prepare(wav);
        }

        static async Task<byte[]> SynthesizeAsync(SpeechSynthesizer synth, string text)
        {
            string lang = "en-US";
            try { lang = synth.Voice.Language; } catch (Exception) { }
            string body = System.Text.RegularExpressions.Regex.Replace(SecurityElement.Escape(text), @"([.!?])\s+", "$1 <break time=\"" + SentencePauseMs + "ms\"/> ");
            string ssml = "<speak version=\"1.0\" xmlns=\"http://www.w3.org/2001/10/synthesis\" xml:lang=\"" + lang + "\"><prosody rate=\"" + Rate + "\">" + body + "</prosody></speak>";
            using (var stream = await synth.SynthesizeSsmlToStreamAsync(ssml))
            {
                var bytes = new byte[stream.Size];
                using (var input = stream.GetInputStreamAt(0))
                using (var reader = new DataReader(input))
                {
                    await reader.LoadAsync((uint)stream.Size);
                    reader.ReadBytes(bytes);
                }
                return bytes;
            }
        }

        /// <summary>A 16-bit PCM wave file → mono samples at <see cref="EyeMixer.Rate"/>, the silence at both ends cut, peak at <see cref="EyeMixer.VoicePeak"/>.</summary>
        public static short[] Prepare(byte[] wav)
        {
            if (!ParseWave(wav, out int channels, out int rate, out int dataAt, out int dataLen)) return null;
            int frames = dataLen / (2 * channels);
            if (frames < 16) return null;
            var mono = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                float s = 0;
                for (int c = 0; c < channels; c++) s += BitConverter.ToInt16(wav, dataAt + (i * channels + c) * 2);
                mono[i] = s / channels / 32768f;
            }
            // Resample to the mixer's rate (a straight line between neighbours: the voice is band-limited well under half of either rate).
            int outLen = (int)((long)frames * EyeMixer.Rate / rate);
            var res = new float[outLen];
            for (int i = 0; i < outLen; i++)
            {
                double p = (double)i * rate / EyeMixer.Rate; int j = (int)p; double fr = p - j;
                res[i] = j + 1 < frames ? (float)(mono[j] * (1 - fr) + mono[j + 1] * fr) : mono[Math.Min(j, frames - 1)];
            }
            // Cut the silence the voice puts before and after a line (it would only delay the cue), keeping a breath of it.
            const float Quiet = 0.012f;
            int a = 0, b = outLen - 1;
            while (a < outLen && Math.Abs(res[a]) < Quiet) a++;
            while (b > a && Math.Abs(res[b]) < Quiet) b--;
            if (b - a < 64) return null;
            a = Math.Max(0, a - EyeMixer.Rate / 200); b = Math.Min(outLen - 1, b + EyeMixer.Rate / 30);
            float peak = 0;
            for (int i = a; i <= b; i++) peak = Math.Max(peak, Math.Abs(res[i]));
            float gain = EyeMixer.VoicePeak / Math.Max(peak, 0.05f);
            var pcm = new short[b - a + 1];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)Math.Max(-32767, Math.Min(32767, Math.Round(res[a + i] * gain * 32767f)));
            // And the line's own end gets a short fade, so it never ends on a step.
            int fade = Math.Min(pcm.Length, EyeMixer.Rate / 40);
            for (int i = 0; i < fade; i++) pcm[pcm.Length - 1 - i] = (short)(pcm[pcm.Length - 1 - i] * ((double)i / fade));
            return pcm;
        }

        static bool ParseWave(byte[] w, out int channels, out int rate, out int dataAt, out int dataLen)
        {
            channels = rate = dataAt = dataLen = 0;
            if (w == null || w.Length < 44 || w[0] != 'R' || w[1] != 'I' || w[2] != 'F' || w[3] != 'F') return false;
            int pos = 12; bool fmt = false;
            while (pos + 8 <= w.Length)
            {
                string id = System.Text.Encoding.ASCII.GetString(w, pos, 4);
                int len = BitConverter.ToInt32(w, pos + 4);
                if (len < 0) return false;
                if (id == "fmt " && pos + 8 + 16 <= w.Length)
                {
                    if (BitConverter.ToUInt16(w, pos + 8) != 1 || BitConverter.ToUInt16(w, pos + 22) != 16) return false;
                    channels = BitConverter.ToUInt16(w, pos + 10); rate = BitConverter.ToInt32(w, pos + 12); fmt = true;
                }
                else if (id == "data")
                {
                    dataAt = pos + 8; dataLen = Math.Min(len, w.Length - dataAt);
                    return fmt && channels >= 1 && rate >= 8000;
                }
                pos += 8 + len + (len & 1);
            }
            return false;
        }
    }

    /// <summary>
    /// The real cues: tones and spoken lines mixed into one stream (<see cref="EyeMixer"/>, <see cref="EyeAudioOut"/>). A new line fades
    /// out what is still being said; lines are made off the caller's thread and kept, so a line heard before starts at once.
    /// </summary>
    public sealed class SystemCues : IEyeCues, IDisposable
    {
        readonly bool voice;
        readonly EyeMixer mixer = new EyeMixer();
        readonly EyeAudioOut output;
        readonly Dictionary<string, short[]> lines = new Dictionary<string, short[]>();
        readonly object gate = new object();
        readonly Queue<(string Text, int Generation)> requests = new Queue<(string, int)>();
        readonly ManualResetEventSlim wake = new ManualResetEventSlim();
        Thread worker;
        int generation, pendingGeneration;
        bool disposed;

        /// <summary>A line is being made or played: what the get-ready countdown waits for (<see cref="IEyeCues.Speaking"/>).</summary>
        public bool Speaking { get { lock (gate) return voice && (pendingGeneration != 0 || mixer.Speaking); } }

        public SystemCues(bool voice = true)
        {
            this.voice = voice;
            output = new EyeAudioOut(mixer);
            if (voice)
            {
                worker = new Thread(MakeLines) { IsBackground = true, Name = "Eye cues voice" };
                worker.Start();
            }
        }

        public void Say(string text)
        {
            if (!voice) return;
            lock (gate)
            {
                generation++;
                pendingGeneration = 0;
                requests.Clear();
                mixer.CancelSpeech();
                if (string.IsNullOrEmpty(text) || disposed) return;
                text = text.Replace("\n", " ");
                if (lines.TryGetValue(text, out var pcm)) { mixer.Speak(pcm); return; }
                pendingGeneration = generation;
                requests.Enqueue((text, generation));
            }
            wake.Set();
        }

        public void Beep(int hz, int ms) => mixer.Beep(hz, ms);

        public void Tone(int hz) => mixer.Guide(hz);

        void MakeLines()
        {
            SpeechSynthesizer synth = null;
            try { synth = new SpeechSynthesizer(); EyeSpeech.UseVoice(synth); } catch (Exception) { }
            try
            {
                while (!disposed)
                {
                    (string Text, int Generation) r;
                    lock (gate)
                    {
                        if (requests.Count == 0) { wake.Reset(); r = default; }
                        else r = requests.Dequeue();
                    }
                    if (r.Text == null) { wake.Wait(500); continue; }
                    lock (gate) if (r.Generation != generation) continue;
                    short[] pcm = null;
                    try { pcm = EyeSpeech.Render(synth, r.Text); } catch (Exception) { }
                    lock (gate)
                    {
                        if (pcm != null) lines[r.Text] = pcm;
                        if (r.Generation == generation && pcm != null && !disposed) mixer.Speak(pcm);
                        if (pendingGeneration == r.Generation) pendingGeneration = 0; // made (and now playing), or it could not be made
                    }
                }
            }
            finally { try { synth?.Dispose(); } catch (Exception) { } }
        }

        /// <summary>Lets the last line finish (up to about 4 s), then closes the output.</summary>
        public void Dispose()
        {
            lock (gate) { disposed = true; requests.Clear(); }
            wake.Set();
            output.Dispose();
        }
    }
}
