"""Reads bytes from another process (diagnostic helper for the probe tests).
usage: python read-memory.py <pid> <hex address> <length> <out file>"""
import ctypes, sys
from ctypes import wintypes
pid, addr, n, out = int(sys.argv[1]), int(sys.argv[2], 16), int(sys.argv[3]), sys.argv[4]
k = ctypes.WinDLL('kernel32', use_last_error=True)
k.OpenProcess.restype = wintypes.HANDLE
h = k.OpenProcess(0x0010 | 0x0400, False, pid)   # VM_READ | QUERY_INFORMATION
if not h: raise SystemExit('OpenProcess failed %d' % ctypes.get_last_error())
buf = ctypes.create_string_buffer(n); got = ctypes.c_size_t()
ok = k.ReadProcessMemory(h, ctypes.c_void_p(addr), buf, n, ctypes.byref(got))
open(out, 'wb').write(buf.raw[:got.value])
print('read', got.value, 'of', n, 'ok' if ok else 'partial')
