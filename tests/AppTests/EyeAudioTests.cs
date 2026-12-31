using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DreamAirEye.Eye;
using Windows.Media.SpeechSynthesis;

// What the eye scripts play (EyeAudio.cs): tones and voice mixed in memory, so cues that meet add up instead of cutting into each other.
static partial class Program
{
    static short[] MixerRender(EyeMixer m, double seconds)
    {
        var buf = new short[(int)(seconds * EyeMixer.Rate)];
        m.Render(buf, 0, buf.Length);
        return buf;
    }

    static int MaxStep(short[] s, int from = 0, int to = -1)
    {
        if (to < 0) to = s.Length;
        int max = 0;
        for (int i = Math.Max(1, from); i < to; i++) max = Math.Max(max, Math.Abs(s[i] - s[i - 1]));
        return max;
    }

    static byte[] WaveFile(int rate, int channels, short[] mono)
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        int dataLen = mono.Length * channels * 2;
        w.Write(new[] { 'R', 'I', 'F', 'F' }); w.Write(36 + dataLen); w.Write(new[] { 'W', 'A', 'V', 'E', 'f', 'm', 't', ' ' });
        w.Write(16); w.Write((short)1); w.Write((short)channels); w.Write(rate); w.Write(rate * channels * 2); w.Write((short)(channels * 2)); w.Write((short)16);
        w.Write(new[] { 'd', 'a', 't', 'a' }); w.Write(dataLen);
        foreach (short s in mono) for (int c = 0; c < channels; c++) w.Write(s);
        return ms.ToArray();
    }

    static void EyeAudioTone()
    {
        var m = new EyeMixer();
        Check(m.Beep(440, 100), "a tone is accepted");
        var s = MixerRender(m, 0.2);
        int n = (int)(0.1 * EyeMixer.Rate);
        int peak = s.Take(n).Max(x => Math.Abs((int)x));
        Check(Math.Abs(peak - EyeMixer.ToneGain * 32767) < 0.03 * 32767, $"the tone is at its level, peak {peak}");
        Check(Math.Abs(s[0]) < 60 && Math.Abs(s[n - 1]) < 400, $"it starts and ends at silence, no click ({s[0]}, {s[n - 1]})");
        // A plain sine this loud never steps more than 2π·f/fs of its peak between samples; a click is a step far beyond that.
        double allowed = 2 * Math.PI * 440 / EyeMixer.Rate * peak * 1.6;
        Check(MaxStep(s) < allowed, $"no step in the tone beyond a sine's own slope ({MaxStep(s)} < {allowed:0})");
        Check(s.Skip(n + 50).All(x => x == 0), "silence after the tone");
        Check(!m.Busy, "nothing left sounding");
    }

    static void EyeAudioCuesMeet()
    {
        var m = new EyeMixer(); m.Beep(440, 120); m.Beep(990, 120);
        var both = MixerRender(m, 0.12);
        var a = new EyeMixer(); a.Beep(440, 120); var sa = MixerRender(a, 0.12);
        var b = new EyeMixer(); b.Beep(990, 120); var sb = MixerRender(b, 0.12);
        int worst = 0;
        for (int i = 0; i < both.Length; i++) worst = Math.Max(worst, Math.Abs(both[i] - (sa[i] + sb[i])));
        Check(worst <= 2, $"two tones at once are their sum, not one cutting the other (worst difference {worst})");
        int flat = both.Count(x => Math.Abs(x) >= 32767);
        Check(flat == 0, "and never reach a flat cut");

        // Three loud cues at once (1.2 of full scale summed) bend over; they are not cut flat.
        var loud = new EyeMixer();
        for (int k = 0; k < 3; k++) loud.Beep(300 + 97 * k, 200);
        var sl = MixerRender(loud, 0.2);
        int top = sl.Skip(1000).Take(8000).Max(x => (int)x);
        Check(top > 0.85 * 32767 && top < 0.998 * 32767, $"a pile of cues is bent below the rail ({top})");
        Check(sl.Count(x => Math.Abs(x) >= 32767) == 0, "and nothing sits flat at the rail");
    }

    static void EyeAudioGuideTone()
    {
        // The slow blink's tone: asked every 50 ms, pitch falling from 500 Hz (open) to 250 Hz (shut) over a second.
        var m = new EyeMixer();
        var all = new List<short>();
        for (int k = 0; k < 20; k++)
        {
            m.Guide((int)Math.Round(500 - 250 * k / 19.0));
            all.AddRange(MixerRender(m, 0.05));
        }
        var s = all.ToArray();
        Check(Math.Abs(s[0]) < 60, "the tone fades in");
        Check(s.Skip(2000).Max() > 0.07 * 32767 && s.Max() < 0.22 * 32767, $"at its own level, well under a beep's ({s.Max()} of {EyeMixer.ToneGain * 32767:0})");
        // It was the same amplitude at every pitch, so it sounded much louder as it rose (800 Hz about 8 dB over 300 Hz): the level now
        // follows the ear's sensitivity, so the shut pitch has the larger amplitude and the open pitch the smaller.
        double Rms(int from, int len) { double a = 0; for (int i = from; i < from + len; i++) a += (double)s[i] * s[i]; return Math.Sqrt(a / len); }
        double high = Rms(2205, 4410), low = Rms(s.Length - 8000, 4410);
        Check(high < 0.7 * low && high > 0.3 * low, $"it is quieter at its high pitch than at its low one ({high:0} against {low:0} near the end), as the ear's sensitivity asks");
        Check(Math.Abs(EyeMixer.GuideLoudness(EyeMixer.GuideRefHz) - 1) < 1e-9 && EyeMixer.GuideLoudness(500) < 0.5 && EyeMixer.GuideLoudness(500) > 0.38 && EyeMixer.GuideLoudness(800) < EyeMixer.GuideLoudness(500),
              "the loudness compensation: 1 at 250 Hz, about 0.43 at 500 Hz, still less higher up");
        // A tone that jumped between 20 separate pitches would step; this one glides.
        double slope = 2 * Math.PI * 500 / EyeMixer.Rate * s.Max() * 1.6;
        Check(MaxStep(s, 100) < slope, $"it glides between the pitches without a step ({MaxStep(s, 100)} < {slope:0})");
        int Crossings(int from, int len) { int c = 0; for (int i = from + 1; i < from + len; i++) if (s[i - 1] <= 0 && s[i] > 0) c++; return c; }
        int early = Crossings(2205, 4410), late = Crossings(s.Length - 8000, 4410);
        Check(early > late * 1.5 && late > 0, $"its pitch falls: {early} cycles in 0.1 s near the start against {late} near the end");

        // It ends by itself shortly after the last ask, fading out.
        var tail = MixerRender(m, 0.6);
        Check(tail.Skip((int)(0.5 * EyeMixer.Rate)).All(x => x == 0), "it stops by itself after the last ask");
        Check(MaxStep(tail) < slope, "and fades out without a click");
        Check(!m.Busy, "nothing left sounding");
    }

    static void EyeAudioBeepOverVoice()
    {
        var voice = new short[EyeMixer.Rate * 2];
        for (int i = 0; i < voice.Length; i++) voice[i] = (short)(Math.Sin(2 * Math.PI * 180 * i / EyeMixer.Rate) * 20000);
        int Peak(short[] a, int from, int len) => a.Skip(from).Take(len).Max(x => Math.Abs((int)x));
        // 180 Hz voice + a 1 kHz beep: the voice part alone is what is left after taking the beep's own (second) render away
        var withBeepM = new EyeMixer(); withBeepM.Speak(voice); MixerRender(withBeepM, 0.3); withBeepM.Beep(990, 200);
        var with = MixerRender(withBeepM, 0.5);
        var plain = new EyeMixer(); plain.Speak(voice); MixerRender(plain, 0.3);
        var without = MixerRender(plain, 0.5);
        var beepOnly = new EyeMixer(); beepOnly.Beep(990, 200); var b = MixerRender(beepOnly, 0.5);
        int mid = (int)(0.12 * EyeMixer.Rate);
        double voiceDuring = 0, voiceNormal = 0;
        for (int i = mid; i < mid + 2000; i++) { voiceDuring = Math.Max(voiceDuring, Math.Abs(with[i] - b[i])); voiceNormal = Math.Max(voiceNormal, Math.Abs((int)without[i])); }
        Check(voiceDuring < 0.6 * voiceNormal && voiceDuring > 0.3 * voiceNormal, $"the voice drops under a beep ({voiceDuring:0} against {voiceNormal:0})");
        int after = (int)(0.45 * EyeMixer.Rate);
        Check(Peak(with, after, 1000) > 0.9 * Peak(without, after, 1000), "and is back to its level soon after");
    }

    static void EyeAudioSameCueTwice()
    {
        var m = new EyeMixer();
        Check(m.Beep(440, 60), "the first tick plays");
        MixerRender(m, 0.01);
        Check(!m.Beep(440, 60), "the same tick asked again 10 ms later is the same cue");
        Check(m.Beep(520, 60), "a different pitch is its own cue");
        MixerRender(m, 0.2);
        Check(m.Beep(440, 60), "the same pitch later is a new cue");
    }

    static void EyeAudioVoice()
    {
        var tone = new short[EyeMixer.Rate * 2];
        for (int i = 0; i < tone.Length; i++) tone[i] = (short)(Math.Sin(2 * Math.PI * 220 * i / EyeMixer.Rate) * 20000);
        var m = new EyeMixer();
        m.Speak(tone);
        var first = MixerRender(m, 0.3);
        Check(Math.Abs(first[0]) < 100, "a line fades in");
        Check(first.Skip(1000).Max() > 19000, "then plays at its level");

        m.Speak(tone.Select(x => (short)(x / 2)).ToArray());
        var cut = MixerRender(m, 0.2);
        Check(MaxStep(cut) < 2 * 2 * Math.PI * 220 / EyeMixer.Rate * 20000, $"a new line takes over without a chop ({MaxStep(cut)})");

        m.CancelSpeech();
        var after = MixerRender(m, 0.1);
        Check(after.Skip((int)(0.04 * EyeMixer.Rate)).All(x => x == 0), "cancelled speech is silent after its short fade");
        Check(!m.Busy, "nothing left sounding");
    }

    static void EyeAudioPrepare()
    {
        // 0.3 s of silence, 0.5 s of a 300 Hz tone, 0.3 s of silence, at 24 kHz.
        var src = new short[(int)(1.1 * 24000)];
        for (int i = (int)(0.3 * 24000); i < (int)(0.8 * 24000); i++) src[i] = (short)(Math.Sin(2 * Math.PI * 300 * i / 24000.0) * 9000);
        var pcm = EyeSpeech.Prepare(WaveFile(24000, 1, src));
        Check(pcm != null, "a 24 kHz wave is read");
        double seconds = pcm.Length / (double)EyeMixer.Rate;
        Check(seconds > 0.5 && seconds < 0.6, $"the silence around the line is cut, leaving {seconds:0.000} s");
        int peak = pcm.Max(x => Math.Abs((int)x));
        Check(Math.Abs(peak - EyeMixer.VoicePeak * 32767) < 0.02 * 32767, $"and its peak is the voice's level ({peak})");
        Check(Math.Abs(pcm[pcm.Length - 1]) < 20, "it ends on silence");
        var stereo = EyeSpeech.Prepare(WaveFile(22050, 2, src.Take(22050).ToArray()));
        Check(stereo != null && stereo.Length > 100, "a stereo wave is read too");
        Check(EyeSpeech.Prepare(new byte[100]) == null && EyeSpeech.Prepare(null) == null, "a file that is not a wave gives nothing");
        Check(EyeSpeech.Prepare(WaveFile(24000, 1, new short[24000])) == null, "a wave with no sound in it gives nothing");
    }

    static void EyeAudioOutput()
    {
        var m = new EyeMixer();
        var o = new EyeAudioOut(m);
        if (!o.Open) { Console.WriteLine("  (no audio output device here: the stream check is skipped)"); o.Dispose(); return; }
        Thread.Sleep(100);
        int a = o.BlocksWritten;
        Thread.Sleep(500);
        int b = o.BlocksWritten;
        o.Dispose();
        // 20 ms blocks: 25 in half a second. A stream that stalls or runs ahead is what makes cues late or doubled.
        Check(b - a >= 20 && b - a <= 30, $"the output takes a block every 20 ms, {b - a} in half a second");
    }

    static void EyeAudioSpeechRender()
    {
        SpeechSynthesizer synth = null;
        try { synth = new SpeechSynthesizer(); } catch (Exception) { }
        if (synth == null) { Console.WriteLine("  (no Windows voice here: the voice check is skipped)"); return; }
        using (synth)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var pcm = EyeSpeech.Render(synth, "Keep looking at the dot. Next, slide the headset to the left, when you hear the beep.");
            Check(pcm != null, "Windows' voice makes the line");
            double s = pcm.Length / (double)EyeMixer.Rate;
            Check(s > 3 && s < 9, $"as a few seconds of speech ({s:0.0} s, made in {sw.ElapsedMilliseconds} ms)");
            Check(pcm.Max(x => Math.Abs((int)x)) > 0.6 * 32767, "at the voice's level");
            // The line's two sentences leave a rest between them.
            int quiet = 0, longest = 0;
            foreach (short x in pcm) { if (Math.Abs(x) < 300) { quiet++; longest = Math.Max(longest, quiet); } else quiet = 0; }
            Check(longest > 0.12 * EyeMixer.Rate, $"with a rest between the sentences ({longest * 1000 / EyeMixer.Rate} ms)");
            Check(EyeSpeech.Render(synth, "A < B & C.") != null, "text with markup characters is spoken, not rejected");
        }
    }

    static void EyeAudioLinesFit()
    {
        var rc = new EyeRecorderSettings();
        int checkedSteps = 0; var tooLong = new List<string>();
        foreach (var steps in new[] { EyeProtocol.Build(rc, new Random(1)), EyeProtocol.Build(rc, new Random(2), quick: true) })
            foreach (var s in steps)
            {
                // A line that has to be over before the start beep: eyelid holds, ramps and the headset pushes. The rest says its line while the dots go on.
                if (s.Kind != "eyelid" && s.Kind != "ramp" && s.Arrow == 0 || !s.BeepStart) continue;
                string said = s.Say ?? s.Text.Replace("\n", " ");
                int words = said.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Length;
                checkedSteps++;
                if (words > EyeProtocol.SpokenWordsFor(s.Settle)) tooLong.Add($"{s.Phase} ({words} words in {s.Settle:0.0} s): {said}");
            }
        Check(checkedSteps > 40, $"the check looked at the timed steps ({checkedSteps})");
        Check(tooLong.Count == 0, "every line is short enough to be said before its start beep" + (tooLong.Count == 0 ? "" : ": " + string.Join(" | ", tooLong.Distinct().Take(4))));
    }
}

static partial class Program
{
    static void EyeAudioVoiceChoice()
    {
        (string, bool, string) V(string n, bool f, string l) => (n, f, l);
        // this PC's voices: Windows' default is the male George; the voice before the mixer was Hazel
        var pc = new[] { V("Microsoft George", false, "en-GB"), V("Microsoft Hazel", true, "en-GB"), V("Microsoft Susan", true, "en-GB") };
        Check(EyeSpeech.ChooseVoice(pc) == 1, "Hazel is chosen, not Windows' default male voice");
        Check(EyeSpeech.ChooseVoice(new[] { V("Microsoft David", false, "en-US"), V("Microsoft Zira", true, "en-US") }) == 1, "without Hazel, a female English voice");
        Check(EyeSpeech.ChooseVoice(new[] { V("Microsoft Mark", false, "en-US"), V("Microsoft Hortense", true, "fr-FR") }) == 1, "without one, any female voice");
        Check(EyeSpeech.ChooseVoice(new[] { V("Microsoft David", false, "en-US") }) == -1, "with only male voices, Windows' default stays");
    }
}
