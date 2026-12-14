// The leak filter: adaptive canceller, residual suppressor and delay tracker.
// A line-by-line C# port of the numpy version (filter/r36_aec.py, kept in git tag v1.2): same
// constants, same steps, same order of operations, so it behaves the same.
//
// The headphone signal leaks electrically into the mic line. The leak is a short, linear copy of
// what is being played, but its timing against the loopback reference drifts by a fraction of a
// sample per second, so a filter calibrated once goes stale within seconds (worst above 2 kHz).
// This one keeps learning from whatever is playing: a frequency-domain NLMS filter, with a
// background filter that adapts and a foreground filter that is only replaced when the background
// one is measurably better (so the user's own speech cannot wreck it).
//
// Measured on the real headset, the leak is not purely linear: part of it follows the rectified
// signal of each channel. Feeding |L| and |R| as extra references takes the achievable suppression
// from about 16 dB to about 20 dB; richer nonlinear models (powers, hinges, long memory, clock-jitter
// tracking) added nothing, and the remainder stays proportional to the playback level.
//
// So subtraction alone tops out near 20 dB. A second stage (Suppressor) therefore turns down, per
// frequency, whatever is left of the leak whenever it is not covered by the user's voice, the way
// conference-call echo cancellers do.
//
// Self-check: "R36 Filtre.exe --selftest"
using System;
using System.Collections.Generic;
using System.Globalization;

static class Dsp
{
    public const int Rate = 48000;
    public const int Block = 256;              // filter length and processing block (5.3 ms)
    public const int Second = Rate / Block;    // blocks per second
    public const int Lead = Block / 4;         // tap where the leak's main peak is kept
    // The leak path is a few taps long. Letting only taps near the peak be non-zero makes what the
    // filter learns from one note apply to every other frequency at once; with all 256 taps free,
    // each new note in music hit frequencies it had not learned yet and leaked until it caught up.
    public const int SupportFrom = Lead - 16, SupportTo = Lead + 48;
    public const int MaxLag = Rate * 150 / 1000;
    public const double Active = 1e-7;         // mean-square reference level below which nothing is learned (-70 dBFS)
    public const int Channels = 4;             // mid, side, and the rectified signal as mid/side
    public const bool Suppress = true;         // second stage on/off (off is only useful for measuring the first stage)
    public const double FloorGain = 0.05;      // the second stage never turns a frequency down by more than 26 dB
    public const double Oversubtract = 4.0;    // how much more than the typical leftover is assumed to be leak
    public const double Quantile = 0.5;        // "typical leftover" = the median of leftover/estimate while something plays
    public const double LeakShare = 1.5;       // also turn a frequency down by this much times the share of the mic sound that is leak

    // numpy's float64 sum of a contiguous array (pairwise summation), so means match the original.
    public static double Sum(double[] a, int start, int n)
    {
        if (n < 8)
        {
            double res = 0.0;
            for (int i = 0; i < n; i++) res += a[start + i];
            return res;
        }
        if (n <= 128)
        {
            double r0 = a[start], r1 = a[start + 1], r2 = a[start + 2], r3 = a[start + 3];
            double r4 = a[start + 4], r5 = a[start + 5], r6 = a[start + 6], r7 = a[start + 7];
            int i;
            for (i = 8; i < n - (n % 8); i += 8)
            {
                r0 += a[start + i]; r1 += a[start + i + 1]; r2 += a[start + i + 2]; r3 += a[start + i + 3];
                r4 += a[start + i + 4]; r5 += a[start + i + 5]; r6 += a[start + i + 6]; r7 += a[start + i + 7];
            }
            double res = ((r0 + r1) + (r2 + r3)) + ((r4 + r5) + (r6 + r7));
            for (; i < n; i++) res += a[start + i];
            return res;
        }
        int n2 = n / 2;
        n2 -= n2 % 8;
        return Sum(a, start, n2) + Sum(a, start + n2, n - n2);
    }

    public static double Mean(double[] a) { return Sum(a, 0, a.Length) / a.Length; }

    public static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    // Radix-2 complex FFT tables, one per size.
    sealed class Plan
    {
        public int[] Reverse;
        public double[] Cos, Sin;
    }

    static readonly Dictionary<int, Plan> plans = new Dictionary<int, Plan>();

    static Plan GetPlan(int n)
    {
        lock (plans)
        {
            Plan p;
            if (plans.TryGetValue(n, out p)) return p;
            int bits = 0;
            while ((1 << bits) < n) bits++;
            if ((1 << bits) != n) throw new ArgumentException("FFT size must be a power of two");
            p = new Plan { Reverse = new int[n], Cos = new double[n / 2], Sin = new double[n / 2] };
            for (int i = 0; i < n; i++)
            {
                int r = 0;
                for (int b = 0; b < bits; b++) if ((i & (1 << b)) != 0) r |= 1 << (bits - 1 - b);
                p.Reverse[i] = r;
            }
            for (int k = 0; k < n / 2; k++)
            {
                double angle = -2 * Math.PI * k / n;
                p.Cos[k] = Math.Cos(angle);
                p.Sin[k] = Math.Sin(angle);
            }
            plans[n] = p;
            return p;
        }
    }

    // In place; inverse uses conjugate twiddles and does not scale.
    static void Transform(double[] re, double[] im, bool inverse)
    {
        int n = re.Length;
        Plan p = GetPlan(n);
        for (int i = 0; i < n; i++)
        {
            int j = p.Reverse[i];
            if (j <= i) continue;
            double t = re[i]; re[i] = re[j]; re[j] = t;
            t = im[i]; im[i] = im[j]; im[j] = t;
        }
        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1, step = n / size;
            for (int start = 0; start < n; start += size)
            {
                for (int k = 0; k < half; k++)
                {
                    double wr = p.Cos[k * step], wi = inverse ? -p.Sin[k * step] : p.Sin[k * step];
                    int a = start + k, b = a + half;
                    double tr = re[b] * wr - im[b] * wi, ti = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - tr; im[b] = im[a] - ti;
                    re[a] += tr; im[a] += ti;
                }
            }
        }
    }

    // numpy.fft.rfft(x, n): x zero-padded to n samples; n/2 + 1 bins.
    public static void Rfft(double[] x, int n, out double[] re, out double[] im)
    {
        double[] r = new double[n], i = new double[n];
        Array.Copy(x, r, Math.Min(n, x.Length));
        Transform(r, i, false);
        re = new double[n / 2 + 1];
        im = new double[n / 2 + 1];
        Array.Copy(r, re, n / 2 + 1);
        Array.Copy(i, im, n / 2 + 1);
        im[0] = 0;
        im[n / 2] = 0;
    }

    // numpy.fft.irfft(X): n = 2 * (bins - 1) real samples, scaled by 1/n. Like numpy, the imaginary
    // parts of the first and last bin are ignored.
    public static double[] Irfft(double[] re, double[] im)
    {
        int bins = re.Length, n = 2 * (bins - 1);
        double[] r = new double[n], i = new double[n];
        r[0] = re[0];
        r[n / 2] = re[n / 2];
        for (int k = 1; k < n / 2; k++)
        {
            r[k] = re[k]; i[k] = im[k];
            r[n - k] = re[k]; i[n - k] = -im[k];
        }
        Transform(r, i, true);
        double scale = 1.0 / n;
        for (int k = 0; k < n; k++) r[k] *= scale;
        return r;
    }
}

// A stream of audio frames on a common clock (frame numbers), filled as packets arrive.
interface ITimeline
{
    long? Latest { get; }                      // one past the newest frame, null before any audio
    float[] Extract(long first, int count);    // count frames, interleaved; frames not held are 0
}

sealed class Canceller
{
    const int Bins = Dsp.Block + 1;
    double[][] fgRe = NewBank(), fgIm = NewBank(), bgRe = NewBank(), bgIm = NewBank();
    double[] power;                            // null until something has played
    readonly double mu;
    double pf = 1e-12, pb = 1e-12, pd = 1e-12;
    public int Updates;   // times the foreground filter was improved
    public int Active;    // blocks with something playing
    public int Stale;     // active blocks since the last improvement
    public int Worse;     // recent active blocks in which the output was louder than the input
    public int Resets;    // times the filter was forgotten because it kept making things worse

    public Canceller(double mu = 1.2) { this.mu = mu; }  // block 256 / mu 1.2 measured best on the real headset

    static double[][] NewBank()
    {
        double[][] bank = new double[Dsp.Channels][];
        for (int c = 0; c < Dsp.Channels; c++) bank[c] = new double[Bins];
        return bank;
    }

    static double[][] Copy(double[][] bank)
    {
        double[][] copy = new double[bank.Length][];
        for (int c = 0; c < bank.Length; c++) copy[c] = (double[])bank[c].Clone();
        return copy;
    }

    // Leak estimate in the last BLOCK samples: the filter bank applied to the references.
    static double[] Estimate(double[][] re, double[][] im, double[][] xRe, double[][] xIm)
    {
        double[] sumRe = new double[Bins], sumIm = new double[Bins];
        for (int c = 0; c < Dsp.Channels; c++)
            for (int k = 0; k < Bins; k++)
            {
                double ar = re[c][k], ai = im[c][k], br = xRe[c][k], bi = xIm[c][k];
                sumRe[k] += ar * br - ai * bi;
                sumIm[k] += ar * bi + ai * br;
            }
        return Dsp.Irfft(sumRe, sumIm);
    }

    // x: 2*BLOCK frames of stereo reference (interleaved) whose last BLOCK frames line up with d (BLOCK mic samples).
    public double[] Process(float[] x, double[] d)
    {
        const int n = 2 * Dsp.Block;
        double[] l = new double[n], r = new double[n];
        for (int i = 0; i < n; i++) { l[i] = x[2 * i]; r[i] = x[2 * i + 1]; }
        // mid/side: the leak is mostly L+R, and mid/side are far less correlated than L/R
        double[][] refs = new double[Dsp.Channels][];
        for (int c = 0; c < Dsp.Channels; c++) refs[c] = new double[n];
        for (int i = 0; i < n; i++)
        {
            refs[0][i] = (l[i] + r[i]) * 0.5;
            refs[1][i] = (l[i] - r[i]) * 0.5;
        }
        // the rectified signal's DC carries no leak and would dominate the step size
        double meanL = Math.Abs(l[0]), meanR = Math.Abs(r[0]);
        for (int i = 1; i < n; i++) { meanL += Math.Abs(l[i]); meanR += Math.Abs(r[i]); }
        meanL /= n;
        meanR /= n;
        for (int i = 0; i < n; i++)
        {
            double al = Math.Abs(l[i]) - meanL, ar = Math.Abs(r[i]) - meanR;
            refs[2][i] = (al + ar) * 0.5;
            refs[3][i] = (al - ar) * 0.5;
        }
        double[][] xRe = new double[Dsp.Channels][], xIm = new double[Dsp.Channels][];
        for (int c = 0; c < Dsp.Channels; c++) Dsp.Rfft(refs[c], n, out xRe[c], out xIm[c]);

        double[] ef = new double[Dsp.Block];
        double[] fgEstimate = Estimate(fgRe, fgIm, xRe, xIm);
        for (int i = 0; i < Dsp.Block; i++) ef[i] = d[i] - fgEstimate[Dsp.Block + i];

        double[] recent = new double[n];
        for (int i = 0; i < Dsp.Block; i++)
        {
            recent[i] = refs[0][Dsp.Block + i] * refs[0][Dsp.Block + i];
            recent[Dsp.Block + i] = refs[1][Dsp.Block + i] * refs[1][Dsp.Block + i];
        }
        if (Dsp.Mean(recent) < Dsp.Active) return ef;
        Active++;
        Stale++;

        double[] eb = new double[Dsp.Block];
        double[] bgEstimate = Estimate(bgRe, bgIm, xRe, xIm);
        for (int i = 0; i < Dsp.Block; i++) eb[i] = d[i] - bgEstimate[Dsp.Block + i];

        // Normalise by the power of all references together: the rectified channels are correlated
        // with each other, and per-channel normalisation made the filter diverge on the real device.
        double[] mag = new double[Bins];
        for (int c = 0; c < Dsp.Channels; c++)
            for (int k = 0; k < Bins; k++) mag[k] += xRe[c][k] * xRe[c][k] + xIm[c][k] * xIm[c][k];
        if (power == null) power = mag;
        else for (int k = 0; k < Bins; k++) power[k] = 0.9 * power[k] + 0.1 * mag[k];
        double floor = 1e-3 * Dsp.Mean(power) + 1e-12;

        double[] padded = new double[n];
        Array.Copy(eb, 0, padded, Dsp.Block, Dsp.Block);
        double[] eRe, eIm;
        Dsp.Rfft(padded, n, out eRe, out eIm);
        for (int c = 0; c < Dsp.Channels; c++)
        {
            double[] gRe = new double[Bins], gIm = new double[Bins];
            for (int k = 0; k < Bins; k++)
            {
                double xr = xRe[c][k], xi = -xIm[c][k];        // conj(X)
                double pr = xr * eRe[k] - xi * eIm[k], pi = xr * eIm[k] + xi * eRe[k];
                double scale = 1.0 / (power[k] + floor);      // numpy divides complex by real this way
                gRe[k] = pr * scale;
                gIm[k] = pi * scale;
            }
            double[] g = Dsp.Irfft(gRe, gIm);
            for (int i = 0; i < n; i++) if (i < Dsp.SupportFrom || i >= Dsp.SupportTo) g[i] = 0;
            double[] stepRe, stepIm;
            Dsp.Rfft(g, n, out stepRe, out stepIm);
            for (int k = 0; k < Bins; k++)
            {
                bgRe[c][k] += mu * stepRe[k];
                bgIm[c][k] += mu * stepIm[k];
            }
        }

        double dd = Dsp.Dot(d, d), ff = Dsp.Dot(ef, ef);
        pd = 0.8 * pd + 0.2 * dd;
        pf = 0.8 * pf + 0.2 * ff;
        pb = 0.8 * pb + 0.2 * Dsp.Dot(eb, eb);
        if (pb < 0.9 * pf)
        {
            fgRe = Copy(bgRe); fgIm = Copy(bgIm); pf = pb;
            Updates++;
            Stale = 0;
        }
        else if (pb > 2 * pf)
        {
            bgRe = Copy(fgRe); bgIm = Copy(fgIm); pb = pf;
        }
        // Never hand on a block the filter made louder (new notes can hit frequencies it has not
        // learned yet). If that keeps happening the filter is wrong, typically aimed at the wrong
        // delay after a device glitch: forget it, and let the tracker re-lock if it cannot recover.
        bool louder = ff > dd;
        Worse = louder ? Worse + 1 : Math.Max(0, Worse - 1);
        if (Worse > Dsp.Second / 3)
        {
            fgRe = NewBank(); fgIm = NewBank(); bgRe = NewBank(); bgIm = NewBank();
            pf = pb = pd;
            Worse = Updates = Stale = 0;
            Resets++;
        }
        return louder ? d : ef;
    }

    public double Erle { get { return 10 * Math.Log10(pd / pf); } }

    public int Peak()
    {
        double[] taps = Dsp.Irfft(fgRe[0], fgIm[0]);
        int best = 0;
        for (int i = 1; i < Dsp.Block; i++) if (Math.Abs(taps[i]) > Math.Abs(taps[best])) best = i;
        return best;
    }

    // The reference is now read k samples later, so move the taps k samples earlier.
    public void Shift(int k)
    {
        foreach (double[][][] bank in new[] { new[] { fgRe, fgIm }, new[] { bgRe, bgIm } })
            for (int c = 0; c < Dsp.Channels; c++)
            {
                double[] taps = Dsp.Irfft(bank[0][c], bank[1][c]);
                double[] moved = new double[2 * Dsp.Block];
                if (k >= 0) Array.Copy(taps, k, moved, 0, Dsp.Block - k);
                else Array.Copy(taps, 0, moved, -k, Dsp.Block + k);
                double[] re, im;
                Dsp.Rfft(moved, 2 * Dsp.Block, out re, out im);
                bank[0][c] = re;
                bank[1][c] = im;
            }
    }
}

// Second stage: per-frequency gain that turns down what is left of the leak.
//
// It knows the leak estimate the canceller subtracted, and learns how much of it typically
// survives (the median of leftover/estimate; measured: speech level drops under 1 dB).
// Frequencies where the output is no louder than that expected leftover are turned down;
// frequencies carrying speech are much louder than it and pass untouched. With nothing
// playing the estimate is zero and the signal passes through bit-exact, 5.3 ms late.
sealed class Suppressor
{
    const int Bins = Dsp.Block + 1;
    readonly double[] window = new double[2 * Dsp.Block];
    double[] e = new double[Dsp.Block], y = new double[Dsp.Block], tail = new double[Dsp.Block];
    readonly double[] ratio = new double[Bins];   // log of leftover/estimate power
    double[] gain = new double[Bins];

    public Suppressor()
    {
        // sqrt(numpy.hanning(2*BLOCK + 1)[:-1]), computed the way numpy does
        const int m = 2 * Dsp.Block + 1;
        for (int i = 0; i < 2 * Dsp.Block; i++)
            window[i] = Math.Sqrt(0.5 + 0.5 * Math.Cos(Math.PI * (double)(1 - m + 2 * i) / (m - 1)));
        for (int k = 0; k < Bins; k++) { ratio[k] = Math.Log(0.03); gain[k] = 1; }  // start at -15 dB
    }

    double[] Windowed(double[] previous, double[] current)
    {
        double[] w = new double[2 * Dsp.Block];
        for (int i = 0; i < Dsp.Block; i++)
        {
            w[i] = window[i] * previous[i];
            w[Dsp.Block + i] = window[Dsp.Block + i] * current[i];
        }
        return w;
    }

    // numpy.convolve(p, ones(5) / 5, "same")
    static double[] Smooth(double[] p)
    {
        double[] s = new double[p.Length];
        for (int i = 0; i < p.Length; i++)
        {
            double sum = 0;
            for (int j = Math.Max(0, i - 2); j <= Math.Min(p.Length - 1, i + 2); j++) sum += p[j] * 0.2;
            s[i] = sum;
        }
        return s;
    }

    static double[] Power(double[] re, double[] im)
    {
        double[] p = new double[re.Length];
        for (int k = 0; k < re.Length; k++) p[k] = re[k] * re[k] + im[k] * im[k];
        return p;
    }

    // e: canceller output block, y: the leak estimate it subtracted. Returns the previous block.
    public double[] Process(double[] eNew, double[] yNew)
    {
        double[] eRe, eIm, yRe, yIm;
        Dsp.Rfft(Windowed(e, eNew), 2 * Dsp.Block, out eRe, out eIm);
        Dsp.Rfft(Windowed(y, yNew), 2 * Dsp.Block, out yRe, out yIm);
        e = eNew;
        y = yNew;
        double[] pe = Smooth(Power(eRe, eIm)), py = Smooth(Power(yRe, yIm));
        for (int k = 0; k < Bins; k++)
        {
            if (!(py[k] > 1e-9)) continue;     // nothing playing at this frequency
            bool above = Math.Log(pe[k] + 1e-30) > ratio[k] + Math.Log(py[k] + 1e-30);
            ratio[k] += above ? 0.02 * Dsp.Quantile : -0.02 * (1 - Dsp.Quantile);
        }
        for (int k = 0; k < Bins; k++) ratio[k] = Math.Min(Math.Max(ratio[k], Math.Log(1e-4)), 0);
        if (Dsp.Suppress)
        {
            // Two views of "this frequency is leak, not voice": the output is no louder than the
            // leftover we expect, or the mic sound there is mostly explained by the leak estimate
            // (which also catches the moments when the canceller itself did badly).
            double[] sumRe = new double[Bins], sumIm = new double[Bins];
            for (int k = 0; k < Bins; k++) { sumRe[k] = eRe[k] + yRe[k]; sumIm[k] = eIm[k] + yIm[k]; }
            double[] pd = Smooth(Power(sumRe, sumIm));
            for (int k = 0; k < Bins; k++)
            {
                double leak = Math.Max(Dsp.Oversubtract * Math.Exp(ratio[k]) * py[k] / (pe[k] + 1e-30),
                                       Dsp.LeakShare * py[k] / (pd[k] + 1e-30));
                double g = Math.Min(Math.Max(1 - leak, Dsp.FloorGain), 1);
                gain[k] = Math.Min(g, 0.6 * gain[k] + 0.4 * g);   // close fast, open gently
                eRe[k] *= gain[k];
                eIm[k] *= gain[k];
            }
        }
        double[] frame = Dsp.Irfft(eRe, eIm);
        double[] output = new double[Dsp.Block];
        for (int i = 0; i < Dsp.Block; i++) output[i] = tail[i] + frame[i] * window[i];
        double[] next = new double[Dsp.Block];
        for (int i = 0; i < Dsp.Block; i++) next[i] = frame[Dsp.Block + i] * window[Dsp.Block + i];
        tail = next;
        return output;
    }
}

// Pulls mic blocks from two timelines, finds and follows the reference-to-mic delay, and returns
// the cleaned mic signal.
sealed class Tracker
{
    readonly ITimeline reference, mic;
    readonly Action<string> log;
    long? next;
    public long? Delay;
    Canceller canceller;
    readonly Suppressor suppressor = new Suppressor();
    long blocks;
    // No delay search before this block: the 1 s search window must hold only real audio. Right
    // after start-up it is part empty in both streams, and those two edges look like a perfect
    // match at zero delay (seen on the real device: "LOCKED delay=0.00 ms").
    readonly long hold = 2 * Dsp.Second;
    int checkedAt;        // canceller.Active at the last delay check

    public Tracker(ITimeline reference, ITimeline mic, Action<string> log)
    {
        this.reference = reference;
        this.mic = mic;
        this.log = log;
    }

    public long Next { get { return next ?? 0; } }

    static string Ms(double samples) { return (samples / Dsp.Rate * 1000).ToString("F2", CultureInfo.InvariantCulture); }

    public float[] Pull()
    {
        List<double[]> output = new List<double[]>();
        if (next == null)
        {
            if (mic.Latest == null) return new float[0];
            next = mic.Latest;
        }
        while (mic.Latest.Value - next.Value >= Dsp.Block)
        {
            long needed = next.Value + Dsp.Block - (Delay ?? 0);
            if ((reference.Latest == null || reference.Latest.Value < needed) && mic.Latest.Value - next.Value < Dsp.Rate / 12)
                break;
            float[] block = mic.Extract(next.Value, Dsp.Block);
            blocks++;
            double[] d = new double[Dsp.Block];
            for (int i = 0; i < Dsp.Block; i++) d[i] = block[i];
            double[] e = d;
            if (Delay == null)
            {
                if (blocks % (Dsp.Second / 2) == 0 && blocks >= hold) Lock();
            }
            else
            {
                float[] x = reference.Extract(next.Value - Delay.Value - Dsp.Block, 2 * Dsp.Block);
                e = canceller.Process(x, d);
                if (blocks % Dsp.Second == 0) Follow();
            }
            double[] leak = new double[Dsp.Block];
            for (int i = 0; i < Dsp.Block; i++) leak[i] = d[i] - e[i];
            output.Add(suppressor.Process(e, leak));
            next += Dsp.Block;
        }
        float[] result = new float[output.Count * Dsp.Block];
        for (int b = 0; b < output.Count; b++)
            for (int i = 0; i < Dsp.Block; i++)
                result[b * Dsp.Block + i] = (float)Math.Min(Math.Max(output[b][i], -1), 1);
        return result;
    }

    // Delay measured directly from the last second of audio, or null if nothing clear is playing.
    long? Measure()
    {
        long first = next.Value - Dsp.Rate;
        float[] stereo = reference.Extract(first, Dsp.Rate);
        double[] refMid = new double[Dsp.Rate], power = new double[Dsp.Rate];
        for (int i = 0; i < Dsp.Rate; i++)
        {
            refMid[i] = ((double)stereo[2 * i] + stereo[2 * i + 1]) / 2;
            power[i] = refMid[i] * refMid[i];
        }
        if (Dsp.Mean(power) < 10 * Dsp.Active) return null;
        float[] micBlock = mic.Extract(first, Dsp.Rate);
        double[] m = new double[Dsp.Rate];
        for (int i = 0; i < Dsp.Rate; i++) m[i] = micBlock[i];
        double quality;
        int lag = FindDelay(refMid, m, out quality);
        return quality >= 12 ? (long?)lag : null;
    }

    // Lag (samples) of mic behind ref by whitened cross-correlation, and how sharp the peak is.
    public static int FindDelay(double[] refMid, double[] mic, out double quality)
    {
        int size = 1 << (int)Math.Ceiling(Math.Log(mic.Length + Dsp.MaxLag, 2));
        double[] mRe, mIm, rRe, rIm;
        Dsp.Rfft(mic, size, out mRe, out mIm);
        Dsp.Rfft(refMid, size, out rRe, out rIm);
        double step = 1.0 / (size * (1.0 / Dsp.Rate));     // numpy.fft.rfftfreq spacing
        double[] cRe = new double[mRe.Length], cIm = new double[mRe.Length];
        for (int k = 0; k < mRe.Length; k++)
        {
            double freq = k * step;
            if (!(freq > 300 && freq < 7000)) continue;
            double re = mRe[k] * rRe[k] - mIm[k] * -rIm[k], im = mRe[k] * -rIm[k] + mIm[k] * rRe[k];
            double scale = 1.0 / (Math.Sqrt(re * re + im * im) + 1e-15);
            cRe[k] = re * scale;
            cIm[k] = im * scale;
        }
        double[] full = Dsp.Irfft(cRe, cIm);
        double[] corr = new double[Dsp.MaxLag];
        int lag = 0;
        for (int i = 0; i < Dsp.MaxLag; i++)
        {
            corr[i] = Math.Abs(full[i]);
            if (corr[i] > corr[lag]) lag = i;
        }
        double mean = Dsp.Mean(corr);
        double[] spread = new double[Dsp.MaxLag];
        for (int i = 0; i < Dsp.MaxLag; i++) spread[i] = (corr[i] - mean) * (corr[i] - mean);
        quality = corr[lag] / (Math.Sqrt(Dsp.Mean(spread)) + 1e-15);
        return lag;
    }

    void Lock()
    {
        long? lag = Measure();
        if (lag == null) return;
        Delay = lag.Value - Dsp.Lead;
        canceller = new Canceller();
        checkedAt = 0;
        log("LOCKED delay=" + Ms(lag.Value) + " ms");
    }

    void Follow()
    {
        Canceller c = canceller;
        // While the filter is not clearly working, re-measure the delay every 2 s of playback and
        // move to it if it disagrees (a device glitch moved it, or the first lock was wrong).
        if (c.Erle < 6 && c.Active - checkedAt > 2 * Dsp.Second)
        {
            checkedAt = c.Active;
            long? lag = Measure();
            if (lag != null && Math.Abs(lag.Value - Delay.Value - Dsp.Lead) > 24)
            {
                log("RELOCK " + Ms(Delay.Value + Dsp.Lead) + " -> " + Ms(lag.Value) + " ms (erle=" +
                    c.Erle.ToString("F1", CultureInfo.InvariantCulture) + " dB)");
                Delay = lag.Value - Dsp.Lead;
                canceller = new Canceller();
                checkedAt = 0;
                return;
            }
        }
        if (c.Updates > 0 && c.Erle > 6)  // only trust the peak of a filter that is demonstrably working
        {
            int k = c.Peak() - Dsp.Lead;
            if (Math.Abs(k) > 8)
            {
                Delay += k;
                c.Shift(k);
            }
        }
        if (blocks % (10 * Dsp.Second) == 0 && c.Active > 0)
            log("STATUS erle=" + c.Erle.ToString("F1", CultureInfo.InvariantCulture) + " dB delay=" + Ms(Delay.Value + Dsp.Lead) + " ms");
    }
}

// Timeline stand-in for the self-check (and for replaying recordings).
sealed class ArrayTimeline : ITimeline
{
    readonly float[] data;
    readonly int channels;
    public long? Latest { get; set; }

    public ArrayTimeline(float[] data, int channels)
    {
        this.data = data;
        this.channels = channels;
        Latest = 0;
    }

    public float[] Extract(long first, int count)
    {
        float[] output = new float[count * channels];
        long lo = Math.Max(first, 0), hi = Math.Min(first + count, Latest.Value);
        if (hi > lo) Array.Copy(data, lo * channels, output, (lo - first) * channels, (hi - lo) * channels);
        return output;
    }
}

static class SelfCheck
{
    static double Normal(Random random)
    {
        double u = 1.0 - random.NextDouble(), v = random.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u)) * Math.Cos(2 * Math.PI * v);
    }

    // Simulated leak (linear + rectified part) under stereo "music"; the delay drifts and jumps once.
    // Then: with nothing playing, the user's voice must come out untouched (just one block late).
    public static bool Run(Action<string> print)
    {
        Random random = new Random(1);
        const int n = Dsp.Rate * 20;
        float[] reference = new float[2 * n];
        double[] mix = new double[n], rectified = new double[n];
        for (int i = 0; i < n; i++)
        {
            double common = Normal(random);
            double l = (common + 0.3 * Normal(random)) * 0.05, r = (common + 0.3 * Normal(random)) * 0.05;
            reference[2 * i] = (float)l;
            reference[2 * i + 1] = (float)r;
            mix[i] = l + r;
            rectified[i] = Math.Abs(l) + Math.Abs(r);
        }
        double rectifiedMean = Dsp.Mean(rectified);
        float[] micSignal = new float[n];
        for (int t = 0; t < n; t++)
        {
            double delay = 1150 + 0.3 * t / Dsp.Rate + (t > 9 * Dsp.Rate ? 700 : 0);  // slow drift, plus a device glitch at 9 s
            double at = t - delay, leak = 0;
            if (at >= 0)
            {
                int i = (int)Math.Floor(at);
                double frac = at - i;
                double a = mix[i] + 0.3 * (rectified[i] - rectifiedMean);   // a mic passes no DC
                double b = mix[i + 1] + 0.3 * (rectified[i + 1] - rectifiedMean);
                leak = 0.1 * (a + (b - a) * frac);
            }
            micSignal[t] = (float)(leak + 3e-4 * Normal(random));
        }
        ArrayTimeline refTimeline = new ArrayTimeline(reference, 2), micTimeline = new ArrayTimeline(micSignal, 1);
        Tracker tracker = new Tracker(refTimeline, micTimeline, delegate { });
        List<float> clean = new List<float>();
        for (int end = 480; end < n; end += 480)
        {
            refTimeline.Latest = micTimeline.Latest = end;
            clean.AddRange(tracker.Pull());
        }
        int tail = 5 * Dsp.Rate;
        double micPower = 0, cleanPower = 0;
        for (int i = clean.Count - tail; i < clean.Count; i++)
        {
            micPower += (double)micSignal[480 + i] * micSignal[480 + i];
            cleanPower += (double)clean[i] * clean[i];
        }
        double gain = 10 * Math.Log10(micPower / cleanPower);
        long tracked = tracker.Delay.HasValue ? tracker.Delay.Value + Dsp.Lead : -1;
        print(string.Format(CultureInfo.InvariantCulture,
            "self-check: {0:F1} dB suppression in the last 5 s, delay tracked to {1}", gain, tracked));
        bool ok = gain > 20 && Math.Abs(tracked - 1856) < 40;   // followed the 700-sample jump

        float[] voice = new float[Dsp.Rate];
        for (int i = 0; i < voice.Length; i++) voice[i] = (float)(0.1 * Normal(random));
        refTimeline = new ArrayTimeline(new float[2 * Dsp.Rate], 2);
        micTimeline = new ArrayTimeline(voice, 1);
        tracker = new Tracker(refTimeline, micTimeline, delegate { });
        refTimeline.Latest = micTimeline.Latest = 480;
        tracker.Pull();
        long start = tracker.Next;
        List<float> passed = new List<float>();
        for (int end = 960; end < Dsp.Rate; end += 480)
        {
            refTimeline.Latest = micTimeline.Latest = end;
            passed.AddRange(tracker.Pull());
        }
        double error = 0;
        for (int i = Dsp.Block; i < passed.Count; i++)
            error = Math.Max(error, Math.Abs(passed[i] - voice[start + i - Dsp.Block]));
        print(string.Format(CultureInfo.InvariantCulture, "self-check: voice passes through with max error {0:0.0e+00}", error));
        return ok && error < 1e-5;
    }
}
