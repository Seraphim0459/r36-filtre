"""Adaptive leak canceller for the R36 headset.

The headphone signal leaks electrically into the mic line. The leak is a short, linear copy of
what is being played, but its timing against the loopback reference drifts by a fraction of a
sample per second, so a filter calibrated once goes stale within seconds (worst above 2 kHz).
This one keeps learning from whatever is playing: a frequency-domain NLMS filter, with a
background filter that adapts and a foreground filter that is only replaced when the background
one is measurably better (so the user's own speech cannot wreck it).

Measured on the real headset, the leak is not purely linear: part of it follows the rectified
signal of each channel. Feeding |L| and |R| as extra references takes the achievable suppression
from about 16 dB to about 20 dB; richer nonlinear models (powers, hinges, long memory, clock-jitter
tracking) added nothing, and the remainder stays proportional to the playback level.

So subtraction alone tops out near 20 dB. A second stage (Suppressor) therefore turns down, per
frequency, whatever is left of the leak whenever it is not covered by the user's voice, the way
conference-call echo cancellers do.

Self-check: python r36_aec.py
"""
import numpy as np

RATE = 48000
BLOCK = 256           # filter length and processing block (5.3 ms)
SECOND = RATE // BLOCK  # blocks per second
LEAD = BLOCK // 4     # tap where the leak's main peak is kept
# The leak path is a few taps long. Letting only taps near the peak be non-zero makes what the
# filter learns from one note apply to every other frequency at once; with all 256 taps free,
# each new note in music hit frequencies it had not learned yet and leaked until it caught up.
SUPPORT = np.zeros(2 * BLOCK)
SUPPORT[LEAD - 16:LEAD + 48] = 1
MAX_LAG = RATE * 150 // 1000
ACTIVE = 1e-7         # mean-square reference level below which nothing is learned (-70 dBFS)
CHANNELS = 4          # mid, side, and the rectified signal as mid/side
SUPPRESS = True       # second stage on/off (off is only useful for measuring the first stage)
FLOOR_GAIN = 0.05     # the second stage never turns a frequency down by more than 26 dB
OVERSUBTRACT = 4.0    # how much more than the typical leftover is assumed to be leak
QUANTILE = 0.5        # "typical leftover" = the median of leftover/estimate while something plays
LEAK_SHARE = 1.5      # also turn a frequency down by this much times the share of the mic sound that is leak


class Canceller:
    def __init__(self, mu=1.2):  # block 256 / mu 1.2 measured best on the real headset
        self.fg = np.zeros((CHANNELS, BLOCK + 1), complex)
        self.bg = np.zeros((CHANNELS, BLOCK + 1), complex)
        self.power = None
        self.mu = mu
        self.pf = self.pb = self.pd = 1e-12
        self.updates = 0      # times the foreground filter was improved
        self.active = 0       # blocks with something playing
        self.stale = 0        # active blocks since the last improvement
        self.worse = 0        # recent active blocks in which the output was louder than the input
        self.resets = 0       # times the filter was forgotten because it kept making things worse

    def process(self, x, d):
        """x: (2*BLOCK, 2) reference whose last BLOCK rows line up with d: (BLOCK,) mic."""
        x = x.astype(np.float64)
        d = d.astype(np.float64)
        # mid/side: the leak is mostly L+R, and mid/side are far less correlated than L/R
        ms = np.stack((x[:, 0] + x[:, 1], x[:, 0] - x[:, 1])) * 0.5
        a = np.abs(x)
        a -= a.mean(axis=0)  # the rectified signal's DC carries no leak and would dominate the step size
        X = np.fft.rfft(np.concatenate((ms, np.stack((a[:, 0] + a[:, 1], a[:, 0] - a[:, 1])) * 0.5)), axis=1)
        ef = d - np.fft.irfft((self.fg * X).sum(axis=0))[BLOCK:]
        if np.mean(ms[:, BLOCK:] ** 2) < ACTIVE:
            return ef
        self.active += 1
        self.stale += 1
        eb = d - np.fft.irfft((self.bg * X).sum(axis=0))[BLOCK:]
        # Normalise by the power of all references together: the rectified channels are correlated
        # with each other, and per-channel normalisation made the filter diverge on the real device.
        mag = (np.abs(X) ** 2).sum(axis=0)
        self.power = mag if self.power is None else 0.9 * self.power + 0.1 * mag
        floor = 1e-3 * self.power.mean() + 1e-12
        E = np.fft.rfft(np.concatenate((np.zeros(BLOCK), eb)))
        g = np.fft.irfft(np.conj(X) * E / (self.power + floor), axis=1)
        g *= SUPPORT
        self.bg += self.mu * np.fft.rfft(g, axis=1)
        self.pd = 0.8 * self.pd + 0.2 * (d @ d)
        self.pf = 0.8 * self.pf + 0.2 * (ef @ ef)
        self.pb = 0.8 * self.pb + 0.2 * (eb @ eb)
        if self.pb < 0.9 * self.pf:
            self.fg, self.pf = self.bg.copy(), self.pb
            self.updates += 1
            self.stale = 0
        elif self.pb > 2 * self.pf:
            self.bg, self.pb = self.fg.copy(), self.pf
        # Never hand on a block the filter made louder (new notes can hit frequencies it has not
        # learned yet). If that keeps happening the filter is wrong, typically aimed at the wrong
        # delay after a device glitch: forget it, and let the tracker re-lock if it cannot recover.
        louder = ef @ ef > d @ d
        self.worse = self.worse + 1 if louder else max(0, self.worse - 1)
        if self.worse > SECOND // 3:
            self.fg[:] = self.bg[:] = 0
            self.pf = self.pb = self.pd
            self.worse = self.updates = self.stale = 0
            self.resets += 1
        return d if louder else ef

    @property
    def erle(self):
        return 10 * np.log10(self.pd / self.pf)

    def peak(self):
        return int(np.argmax(np.abs(np.fft.irfft(self.fg[0])[:BLOCK])))

    def shift(self, k):
        """The reference is now read k samples later, so move the taps k samples earlier."""
        for bank in (self.fg, self.bg):
            taps = np.fft.irfft(bank, axis=1)[:, :BLOCK]
            moved = np.zeros((CHANNELS, 2 * BLOCK))
            if k >= 0:
                moved[:, :BLOCK - k] = taps[:, k:]
            else:
                moved[:, -k:BLOCK] = taps[:, :BLOCK + k]
            bank[:] = np.fft.rfft(moved, axis=1)


class Suppressor:
    """Second stage: per-frequency gain that turns down what is left of the leak.

    It knows the leak estimate the canceller subtracted, and learns how much of it typically
    survives (the median of leftover/estimate; measured: speech level drops under 1 dB).
    Frequencies where the output is no louder than that expected leftover are turned down;
    frequencies carrying speech are much louder than it and pass untouched. With nothing
    playing the estimate is zero and the signal passes through bit-exact, 5.3 ms late.
    """

    def __init__(self):
        self.window = np.sqrt(np.hanning(2 * BLOCK + 1)[:-1])
        self.e = np.zeros(BLOCK)
        self.y = np.zeros(BLOCK)
        self.tail = np.zeros(BLOCK)
        self.ratio = np.full(BLOCK + 1, np.log(0.03))  # log of leftover/estimate power, start at -15 dB
        self.gain = np.ones(BLOCK + 1)

    def process(self, e, y):
        """e: canceller output block, y: the leak estimate it subtracted. Returns the previous block."""
        E = np.fft.rfft(self.window * np.concatenate((self.e, e)))
        Y = np.fft.rfft(self.window * np.concatenate((self.y, y)))
        self.e, self.y = e, y
        smooth = np.ones(5) / 5
        pe = np.convolve(np.abs(E) ** 2, smooth, "same")
        py = np.convolve(np.abs(Y) ** 2, smooth, "same")
        playing = py > 1e-9
        above = np.log(pe + 1e-30) > self.ratio + np.log(py + 1e-30)
        self.ratio += np.where(playing, np.where(above, 0.02 * QUANTILE, -0.02 * (1 - QUANTILE)), 0)
        np.clip(self.ratio, np.log(1e-4), 0, out=self.ratio)
        if SUPPRESS:
            # Two views of "this frequency is leak, not voice": the output is no louder than the
            # leftover we expect, or the mic sound there is mostly explained by the leak estimate
            # (which also catches the moments when the canceller itself did badly).
            pd = np.convolve(np.abs(E + Y) ** 2, smooth, "same")
            leak = np.maximum(OVERSUBTRACT * np.exp(self.ratio) * py / (pe + 1e-30), LEAK_SHARE * py / (pd + 1e-30))
            gain = np.clip(1 - leak, FLOOR_GAIN, 1)
            self.gain = np.minimum(gain, 0.6 * self.gain + 0.4 * gain)  # close fast, open gently
            E = E * self.gain
        frame = np.fft.irfft(E) * self.window
        out = self.tail + frame[:BLOCK]
        self.tail = frame[BLOCK:]
        return out


def find_delay(ref_mid, mic):
    """Lag (samples) of mic behind ref by whitened cross-correlation, and how sharp the peak is."""
    size = 1 << int(np.ceil(np.log2(len(mic) + MAX_LAG)))
    cross = np.fft.rfft(mic, size) * np.conj(np.fft.rfft(ref_mid, size))
    freq = np.fft.rfftfreq(size, 1 / RATE)
    cross = np.where((freq > 300) & (freq < 7000), cross / (np.abs(cross) + 1e-15), 0)
    corr = np.abs(np.fft.irfft(cross)[:MAX_LAG])
    lag = int(np.argmax(corr))
    return lag, float(corr[lag] / (np.std(corr) + 1e-15))


class Tracker:
    """Pulls mic blocks from two timelines (objects with .latest and .extract(first, count)),
    finds and follows the reference-to-mic delay, and returns the cleaned mic signal."""

    def __init__(self, ref, mic, log=print):
        self.ref, self.mic, self.log = ref, mic, log
        self.next = None
        self.delay = None
        self.canceller = None
        self.suppressor = Suppressor()
        self.blocks = 0
        # No delay search before this block: the 1 s search window must hold only real audio. Right
        # after start-up it is part empty in both streams, and those two edges look like a perfect
        # match at zero delay (seen on the real device: "LOCKED delay=0.00 ms").
        self.hold = 2 * SECOND
        self.checked = 0      # canceller.active at the last delay check

    def pull(self):
        out = []
        if self.next is None:
            if self.mic.latest is None:
                return np.empty(0, np.float32)
            self.next = self.mic.latest
        while self.mic.latest - self.next >= BLOCK:
            needed = self.next + BLOCK - (self.delay or 0)
            if (self.ref.latest is None or self.ref.latest < needed) and self.mic.latest - self.next < RATE // 12:
                break
            d = self.mic.extract(self.next, BLOCK)[:, 0]
            self.blocks += 1
            d = d.astype(np.float64)
            e = d
            if self.delay is None:
                if self.blocks % (SECOND // 2) == 0 and self.blocks >= self.hold:
                    self.lock()
            else:
                x = self.ref.extract(self.next - self.delay - BLOCK, 2 * BLOCK)
                e = self.canceller.process(x, d)
                if self.blocks % SECOND == 0:
                    self.follow()
            out.append(self.suppressor.process(e, d - e))
            self.next += BLOCK
        if not out:
            return np.empty(0, np.float32)
        return np.clip(np.concatenate(out), -1, 1).astype(np.float32)

    def measure(self):
        """Delay measured directly from the last second of audio, or None if nothing clear is playing."""
        first = self.next - RATE
        ref = self.ref.extract(first, RATE).astype(np.float64).mean(axis=1)
        if np.mean(ref ** 2) < 10 * ACTIVE:
            return None
        lag, quality = find_delay(ref, self.mic.extract(first, RATE)[:, 0].astype(np.float64))
        return lag if quality >= 12 else None

    def lock(self):
        lag = self.measure()
        if lag is not None:
            self.delay = lag - LEAD
            self.canceller = Canceller()
            self.checked = 0
            self.log(f"LOCKED delay={lag / RATE * 1000:.2f} ms")

    def follow(self):
        c = self.canceller
        # While the filter is not clearly working, re-measure the delay every 2 s of playback and
        # move to it if it disagrees (a device glitch moved it, or the first lock was wrong).
        if c.erle < 6 and c.active - self.checked > 2 * SECOND:
            self.checked = c.active
            lag = self.measure()
            if lag is not None and abs(lag - self.delay - LEAD) > 24:
                self.log(f"RELOCK {(self.delay + LEAD) / RATE * 1000:.2f} -> {lag / RATE * 1000:.2f} ms (erle={c.erle:.1f} dB)")
                self.delay = lag - LEAD
                self.canceller = Canceller()
                self.checked = 0
                return
        if c.updates and c.erle > 6:  # only trust the peak of a filter that is demonstrably working
            k = c.peak() - LEAD
            if abs(k) > 8:
                self.delay += k
                c.shift(k)
        if self.blocks % (10 * SECOND) == 0 and c.active:
            self.log(f"STATUS erle={c.erle:.1f} dB delay={(self.delay + LEAD) / RATE * 1000:.2f} ms")


class _Array:
    """Timeline stand-in for the self-check."""

    def __init__(self, data):
        self.data = data.reshape(len(data), -1)
        self.latest = 0

    def extract(self, first, count):
        out = np.zeros((count, self.data.shape[1]), np.float32)
        lo, hi = max(first, 0), min(first + count, self.latest)
        if hi > lo:
            out[lo - first:hi - first] = self.data[lo:hi]
        return out


def demo():
    """Simulated leak (linear + rectified part) under stereo 'music'; the delay drifts and jumps once."""
    rng = np.random.default_rng(1)
    n = RATE * 20
    common = rng.normal(size=n)
    ref = (np.stack((common + 0.3 * rng.normal(size=n), common + 0.3 * rng.normal(size=n)), axis=1) * 0.05)
    t = np.arange(n)
    delay = 1150 + 0.3 * t / RATE + 700 * (t > 9 * RATE)  # slow drift, plus a device glitch at 9 s
    rectified = np.abs(ref).sum(axis=1)
    leak = 0.1 * np.interp(t - delay, t, ref.sum(axis=1) + 0.3 * (rectified - rectified.mean()), left=0)  # a mic passes no DC
    mic = leak + 3e-4 * rng.normal(size=n)
    r, m = _Array(ref.astype(np.float32)), _Array(mic.astype(np.float32))
    tracker = Tracker(r, m, log=lambda *_: None)
    clean = []
    for end in range(480, n, 480):
        r.latest = m.latest = end
        clean.append(tracker.pull())
    clean = np.concatenate(clean)
    tail = slice(-5 * RATE, None)
    gain = 10 * np.log10(np.mean(mic[480:480 + len(clean)][tail] ** 2) / np.mean(clean[tail].astype(np.float64) ** 2))
    print(f"self-check: {gain:.1f} dB suppression in the last 5 s, delay tracked to {tracker.delay + LEAD}")
    assert gain > 20, gain
    assert abs(tracker.delay + LEAD - 1856) < 40, tracker.delay  # followed the 700-sample jump

    # With nothing playing, the user's voice must come out untouched (just one block late).
    voice = (0.1 * rng.normal(size=RATE)).astype(np.float32)
    r, m = _Array(np.zeros((RATE, 2), np.float32)), _Array(voice)
    tracker = Tracker(r, m, log=lambda *_: None)
    r.latest = m.latest = 480
    tracker.pull()
    start, out = tracker.next, []
    for end in range(960, RATE, 480):
        r.latest = m.latest = end
        out.append(tracker.pull())
    out = np.concatenate(out)
    error = np.abs(out[BLOCK:] - voice[start:start + len(out) - BLOCK]).max()
    print(f"self-check: voice passes through with max error {error:.1e}")
    assert error < 1e-5, error


if __name__ == "__main__":
    demo()
