import ctypes as c
import struct
import uuid

import numpy as np

from audio_probe import Format

P = c.c_void_p
U32 = c.c_uint32
U64 = c.c_uint64
HRESULT = c.c_long
CTX = 23
LOOPBACK = 0x00020000
AUTOCONVERT = 0x88000000
ole = c.OleDLL("ole32")
ole.CoTaskMemFree.argtypes = [P]


def guid(value):
    return (c.c_ubyte * 16).from_buffer_copy(uuid.UUID(value).bytes_le)


def invoke(obj, slot, kinds, *args):
    methods = c.cast(obj, c.POINTER(c.POINTER(P))).contents
    result = c.WINFUNCTYPE(HRESULT, P, *kinds)(methods[slot])(obj, *args)
    if result < 0:
        raise OSError(f"Core Audio method {slot}: HRESULT 0x{result & 0xffffffff:08X}")
    return result


def release(obj):
    if obj and obj.value:
        methods = c.cast(obj, c.POINTER(c.POINTER(P))).contents
        c.WINFUNCTYPE(U32, P)(methods[2])(obj)
        obj.value = None


class CoreAudio:
    def __enter__(self):
        ole.CoInitializeEx(None, 0)
        self.devices = P()
        try:
            ole.CoCreateInstance(
                c.byref(guid("bcde0395-e52f-467c-8e3d-c4579291692e")), None, CTX,
                c.byref(guid("a95664d2-9614-4f35-a746-de8db63617e6")), c.byref(self.devices),
            )
            return self
        except Exception:
            ole.CoUninitialize()
            raise

    def __exit__(self, *_):
        release(self.devices)
        ole.CoUninitialize()

    def client(self, endpoint_id, raw=False):
        endpoint = P()
        invoke(self.devices, 5, [c.c_wchar_p, c.POINTER(P)], endpoint_id, c.byref(endpoint))
        try:
            client = P()
            iid = guid("726778cd-f60a-4eda-82de-e47610cd78aa" if raw
                       else "1cb9ad4c-dbfa-4c32-b178-c2f568a703b2")
            invoke(endpoint, 3, [P, U32, P, c.POINTER(P)],
                   c.byref(iid), CTX, None, c.byref(client))
            return client
        finally:
            release(endpoint)


class Stream:
    def __init__(self, host, endpoint_id, mode, channels=2, rate=48000, raw=False):
        self.client = host.client(endpoint_id, raw)
        self.service = P()
        self.active = False
        self.rate = rate
        self.channels = channels
        self.mode = mode
        format = Format(3, channels, rate, rate * channels * 4, channels * 4, 32, 0)
        flags = AUTOCONVERT | (LOOPBACK if mode == "loopback" else 0)
        try:
            if raw:
                properties = (U32 * 4)(16, 0, 0, 1)
                invoke(self.client, 16, [P], c.byref(properties))
            invoke(self.client, 3, [U32, U32, c.c_int64, c.c_int64, P, P],
                   0, flags, 1_000_000, 0, c.byref(format), None)
            iid = guid("f294acfc-3146-4483-a7bf-addca7c260e2" if mode == "render"
                       else "c8adbd64-e71e-48a0-a4de-185c395cd317")
            invoke(self.client, 14, [P, c.POINTER(P)], c.byref(iid), c.byref(self.service))
            self.capacity = self.uint_value(4)
        except Exception:
            self.close()
            raise

    def uint_value(self, slot):
        result = U32()
        invoke(self.client, slot, [c.POINTER(U32)], c.byref(result))
        return result.value

    def start(self):
        invoke(self.client, 10, [])
        self.active = True

    def close(self):
        try:
            if self.active:
                self.active = False
                invoke(self.client, 11, [])
        finally:
            release(self.service)
            release(self.client)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()

    def read(self):
        available = U32()
        while True:
            invoke(self.service, 5, [c.POINTER(U32)], c.byref(available))
            if not available.value:
                return
            data, count, flags, position, clock = P(), U32(), U32(), U64(), U64()
            invoke(self.service, 3, [c.POINTER(P), c.POINTER(U32), c.POINTER(U32),
                                    c.POINTER(U64), c.POINTER(U64)],
                   c.byref(data), c.byref(count), c.byref(flags), c.byref(position), c.byref(clock))
            try:
                if flags.value & 2:
                    samples = np.zeros((count.value, self.channels), dtype=np.float32)
                else:
                    payload = c.string_at(data, count.value * self.channels * 4)
                    samples = np.frombuffer(payload, dtype="<f4").reshape(-1, self.channels)
            finally:
                invoke(self.service, 4, [U32], count)
            yield clock.value, position.value, flags.value, samples

    @property
    def remaining(self):
        return self.capacity - self.uint_value(6)

    def write(self, values):
        if not len(values):
            return
        values = np.ascontiguousarray(values, dtype="<f4")
        if values.ndim != 2 or values.shape[1] != self.channels:
            raise ValueError("Audio buffer does not match configured channel count")
        dest = P()
        invoke(self.service, 3, [U32, c.POINTER(P)], len(values), c.byref(dest))
        c.memmove(dest, values.ctypes.data, values.nbytes)
        invoke(self.service, 4, [U32, U32], len(values), 0)


def clock_frame(stamp, origin, rate):
    return round((stamp - origin) * rate / 10_000_000)
