import array
import ctypes as c
import ctypes.wintypes as w
import math
import statistics
import sys
import time

winmm = c.WinDLL("winmm")
UINT_PTR = c.c_size_t
MMRESULT = w.UINT
HANDLE = w.HANDLE
RATE = 48000
TONES = (733, 1279)


class Format(c.Structure):
    _pack_ = 1
    _fields_ = [
        ("tag", w.WORD), ("channels", w.WORD), ("rate", w.DWORD),
        ("bytes_per_second", w.DWORD), ("align", w.WORD), ("bits", w.WORD),
        ("extra", w.WORD),
    ]


class Header(c.Structure):
    _fields_ = [
        ("data", c.c_void_p), ("length", w.DWORD), ("recorded", w.DWORD),
        ("user", UINT_PTR), ("flags", w.DWORD), ("loops", w.DWORD),
        ("next", c.c_void_p), ("reserved", UINT_PTR),
    ]


def checked(function, *args):
    result = function(*args)
    if result:
        raise RuntimeError(f"{function.__name__}: {result}")


def enumerate_endpoints(direction):
    prefix = "wave" + direction
    count = getattr(winmm, prefix + "GetNumDevs")()
    message = getattr(winmm, prefix + "Message")
    message.argtypes = [HANDLE, w.UINT, UINT_PTR, UINT_PTR]
    endpoints = {}
    for index in range(count):
        size = w.ULONG()
        checked(message, index, 0x812, c.addressof(size), 0)
        buffer = c.create_unicode_buffer(size.value // c.sizeof(c.c_wchar))
        checked(message, index, 0x811, c.addressof(buffer), size.value)
        endpoints[buffer.value.upper()] = index
    return endpoints


class Stream:
    def __init__(self, direction, endpoint, channels, buffer):
        self.handle = HANDLE()
        self.buffer = buffer
        self.header = Header(c.addressof(buffer), len(buffer))
        self.prefix = "wave" + direction
        self.direction = direction
        align = channels * 2
        format = Format(1, channels, RATE, RATE * align, align, 16, 0)
        checked(getattr(winmm, self.prefix + "Open"), c.byref(self.handle),
                endpoint, c.byref(format), UINT_PTR(0), UINT_PTR(0), 0)
        try:
            self.header_call("PrepareHeader")
        except Exception:
            self.call("Close")
            raise

    def header_call(self, name):
        checked(getattr(winmm, self.prefix + name), self.handle,
                c.byref(self.header), c.sizeof(self.header))

    def call(self, name):
        checked(getattr(winmm, self.prefix + name), self.handle)

    def close(self):
        try:
            self.call("Reset")
            self.header_call("UnprepareHeader")
        finally:
            self.call("Close")


def signal():
    signal = array.array("h")
    silence = [0] * int(0.38 * RATE * 2)
    signal.extend(silence)
    for hz in TONES:
        for index in range(int(0.55 * RATE)):
            fade = min(1.0, index / 480, (int(0.55 * RATE) - 1 - index) / 480)
            sample = int(32767 * 0.125 * fade * math.sin(2 * math.pi * hz * index / RATE))
            signal.extend((sample, sample))
        signal.extend(silence)
    return signal.tobytes()


def test(render_id, capture_ids, seconds=2.55):
    outputs = enumerate_endpoints("Out")
    inputs = enumerate_endpoints("In")
    waveform = signal()
    captures = []
    render = Stream("Out", outputs[render_id.upper()], 2, c.create_string_buffer(waveform, len(waveform)))
    try:
        for name, endpoint in capture_ids:
            stream = Stream("In", inputs[endpoint.upper()], 1, c.create_string_buffer(math.ceil(seconds + 1) * RATE * 2))
            captures.append((name, stream))
            stream.header_call("AddBuffer")
            stream.call("Start")
        time.sleep(0.15)
        render.header_call("Write")
        time.sleep(seconds)
        for name, stream in captures:
            stream.call("Stop")
            samples = array.array("h", stream.buffer.raw[:stream.header.recorded])
            print(name, f"captured_seconds={len(samples)/RATE:.2f}")
            analyze(samples)
            if seconds > 3:
                report_levels(samples)
    finally:
        for _, stream in captures:
            stream.close()
        render.close()


def analyze(samples):
    chunk = RATE // 20
    for hz in TONES:
        angle = 2 * math.pi * hz / RATE
        basis = [(math.cos(angle * i), math.sin(angle * i)) for i in range(chunk)]
        magnitudes = []
        for start in range(0, len(samples) - chunk + 1, chunk):
            window = samples[start:start + chunk]
            real = sum(sample * weight[0] for sample, weight in zip(window, basis))
            imag = sum(sample * weight[1] for sample, weight in zip(window, basis))
            peak = 2 * math.hypot(real, imag) / chunk / 32768
            magnitudes.append(20 * math.log10(max(peak, 1e-8)))
        strongest = sorted(range(len(magnitudes)), key=magnitudes.__getitem__, reverse=True)[:5]
        print(f"  {hz} Hz: peak {max(magnitudes):.1f} dBFS, median "
              f"{statistics.median(magnitudes):.1f} dBFS, "
              f"strongest windows {sorted(round(i / 20, 2) for i in strongest)}")


def report_levels(samples):
    for start in range(0, len(samples) - RATE + 1, RATE):
        window = samples[start:start + RATE]
        rms = math.sqrt(sum(sample * sample for sample in window) / len(window)) / 32768
        print(f"  {start // RATE}s audio level: {20 * math.log10(max(rms, 1e-8)):.1f} dBFS RMS")


if __name__ == "__main__":
    if len(sys.argv) == 1:
        for direction in ("In", "Out"):
            print(direction, enumerate_endpoints(direction))
    elif sys.argv[1] == "--check-voice":
        test(sys.argv[2], [arg.split("=", 1) for arg in sys.argv[3:]], seconds=18)
    else:
        test(sys.argv[1], [arg.split("=", 1) for arg in sys.argv[2:]])
