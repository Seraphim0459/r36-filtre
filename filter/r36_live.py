import argparse
from contextlib import ExitStack
from pathlib import Path
import signal as system_signal
import sys
import time

import numpy as np

from r36_aec import Tracker
from r36_wasapi import CTX, CoreAudio, P, Stream, clock_frame, guid, invoke, ole, release

RATE = 48000
POLL = 0.004


class Timeline:
    def __init__(self, channels):
        self.size = RATE * 7
        self.data = np.zeros((self.size, channels), dtype=np.float32)
        self.tags = np.full(self.size, -sys.maxsize, dtype=np.int64)
        self.offset = None
        self.latest = None
        self.first = None
        self.clock_span = []

    def add(self, packet, origin):
        stamp, position, flags, values = packet
        if flags & 4:
            return None
        estimate = clock_frame(stamp, origin, RATE) - position
        if self.offset is None or flags & 1 and abs(self.offset - estimate) > 100:
            self.offset = estimate
        first = position + self.offset
        if self.first is None:
            self.first = first
        if len(self.clock_span) < 3:
            self.clock_span.append((stamp, position, flags, len(values)))
        frames = np.arange(first, first + len(values))
        slots = frames % self.size
        self.data[slots] = values
        self.tags[slots] = frames
        self.latest = first + len(values)
        return first

    def extract(self, first, count):
        frames = np.arange(first, first + count)
        slots = frames % self.size
        values = self.data[slots].copy()
        values[self.tags[slots] != frames] = 0
        return values


def rename(endpoint, name):
    """Change the name Windows shows for an audio endpoint (the part before the brackets)."""
    import ctypes as c

    class Key(c.Structure):
        _fields_ = [("fmtid", c.c_ubyte * 16), ("pid", c.c_uint32)]

    class Variant(c.Structure):
        _fields_ = [("vt", c.c_ushort), ("pad", c.c_ushort * 3), ("text", c.c_wchar_p), ("spare", c.c_void_p)]

    ole.CoInitializeEx(None, 0)
    policy = P()
    ole.CoCreateInstance(c.byref(guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")), None, CTX,
                         c.byref(guid("f8679f50-850a-41cf-9c72-430f290290c8")), c.byref(policy))
    key = Key(guid("a45c254e-df1c-4efd-8020-67d146a850e0"), 2)  # PKEY_Device_DeviceDesc
    value = Variant(31, (c.c_ushort * 3)(), name, None)
    invoke(policy, 12, [c.c_wchar_p, c.c_int, c.POINTER(Key), c.POINTER(Variant)], endpoint, 0, c.byref(key), c.byref(value))
    release(policy)


def open_microphone(core, endpoint):
    try:
        return Stream(core, endpoint, "capture", 1, raw=True)  # raw: no Windows voice processing
    except OSError:
        return Stream(core, endpoint, "capture", 1)


def run(usb_out, usb_mic, cable_in, ready_file, stop_file):
    ref = Timeline(2)
    mic = Timeline(1)
    tracker = Tracker(ref, mic, log=lambda text: print(time.strftime("%H:%M:%S"), text, flush=True))
    origin = None
    to_send = np.empty(0, dtype=np.float32)
    with CoreAudio() as core, ExitStack() as stack:
        reference = stack.enter_context(Stream(core, usb_out, "loopback", 2))
        microphone = stack.enter_context(open_microphone(core, usb_mic))
        # A silent render stream keeps loopback packets flowing while nothing else is playing.
        silence = stack.enter_context(Stream(core, usb_out, "render", 2))
        output = stack.enter_context(Stream(core, cable_in, "render", 2))
        for stream in (reference, microphone, silence, output):
            stream.start()
        print("FILTER ACTIVE", flush=True)
        if ready_file is not None:
            ready_file.write_text("ready\n", encoding="ascii")
        while stop_file is None or not stop_file.exists():
            quiet = max(0, silence.remaining - (silence.capacity - RATE // 30))
            if quiet:
                silence.write(np.zeros((quiet, 2), dtype=np.float32))
            for packet in microphone.read():
                if origin is None:
                    if packet[2] & 4:
                        continue
                    origin = packet[0]
                mic.add(packet, origin)
            for packet in reference.read():
                if origin is not None:
                    ref.add(packet, origin)
            to_send = np.concatenate((to_send, tracker.pull()))
            count = min(len(to_send), max(0, output.remaining - (output.capacity - RATE // 20)))
            if count:
                output.write(np.repeat(to_send[:count, None], 2, axis=1))
                to_send = to_send[count:]
            if len(to_send) > RATE // 5:
                to_send = to_send[-RATE // 20:]
            time.sleep(POLL)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--rename", nargs=2, metavar=("ENDPOINT", "NAME"), help="rename an audio endpoint and exit")
    parser.add_argument("--usb-out", help="endpoint id of the R36 USB playback device")
    parser.add_argument("--usb-mic", help="endpoint id of the R36 USB microphone")
    parser.add_argument("--cable-in", help="endpoint id of the virtual cable to play the cleaned mic into")
    parser.add_argument("--ready-file", type=Path)
    parser.add_argument("--stop-file", type=Path)
    options = parser.parse_args()
    if options.rename:
        rename(*options.rename)
        sys.exit(0)
    if not (options.usb_out and options.usb_mic and options.cable_in):
        parser.error("--usb-out, --usb-mic and --cable-in are required")
    system_signal.signal(system_signal.SIGINT, system_signal.default_int_handler)
    try:
        run(options.usb_out, options.usb_mic, options.cable_in, options.ready_file, options.stop_file)
    except KeyboardInterrupt:
        pass
