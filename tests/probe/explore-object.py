"""Diagnostic: dumps an object's memory and follows the pointers it holds (to measure undocumented runtime structures).
usage: python explore-object.py <pid> <hex address> <depth> [bytes per node]"""
import ctypes, sys, struct
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
from ctypes import wintypes
pid, root, depth = int(sys.argv[1]), int(sys.argv[2], 16), int(sys.argv[3])
size = int(sys.argv[4]) if len(sys.argv) > 4 else 0x60
k = ctypes.WinDLL('kernel32', use_last_error=True)
k.OpenProcess.restype = wintypes.HANDLE
h = k.OpenProcess(0x0010 | 0x0400, False, pid)
def read(addr, n):
    buf = ctypes.create_string_buffer(n); got = ctypes.c_size_t()
    ok = k.ReadProcessMemory(h, ctypes.c_void_p(addr), buf, n, ctypes.byref(got))
    return buf.raw[:got.value]
seen = set()
def plausible(p): return 0x10000 <= p < 0x7FFE0000 and p % 4 == 0
def text_at(a):
    b = read(a - 4, 4)
    if len(b) < 4: return None
    n = struct.unpack('<I', b)[0]
    if 0 < n < 400 and n % 2 == 0:
        t = read(a, n)
        if len(t) == n:
            try:
                s = t.decode('utf-16le')
                if s.isprintable(): return s
            except Exception: pass
    return None
def walk(addr, d, tag):
    if addr in seen or len(seen) > 80: return
    seen.add(addr)
    data = read(addr, size)
    if not data: print('%s 0x%X: unreadable' % (tag, addr)); return
    print('%s 0x%X:' % (tag, addr))
    dw = struct.unpack('<%dI' % (len(data) // 4), data[:len(data) // 4 * 4])
    for i in range(0, len(dw), 4): print('   +%02X  %s' % (i * 4, ' '.join('%08X' % x for x in dw[i:i+4])))
    for i, x in enumerate(dw):
        if plausible(x):
            t = text_at(x)
            if t is not None: print('   +%02X -> BSTR "%s"' % (i * 4, t))
            elif d > 0: walk(x, d - 1, '   +%02X ->' % (i * 4))
walk(root, depth, 'obj')
