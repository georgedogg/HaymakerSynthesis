import ctypes, ctypes.wintypes as W, sys, subprocess
dbg=ctypes.WinDLL('dbghelp.dll')
proc=ctypes.windll.kernel32.GetCurrentProcess()
dbg.SymSetOptions(0x2|0x4|0x10|0x80000000)
dbg.SymInitializeW.argtypes=[W.HANDLE,W.LPCWSTR,W.BOOL]
dbg.SymInitializeW(proc, sys.argv[1], False)
dbg.SymLoadModuleExW.restype=ctypes.c_uint64
dbg.SymLoadModuleExW.argtypes=[W.HANDLE,W.HANDLE,W.LPCWSTR,W.LPCWSTR,ctypes.c_uint64,W.DWORD,ctypes.c_void_p,W.DWORD]
base=0x180000000
b=dbg.SymLoadModuleExW(proc,None,sys.argv[2],None,base,0x01000000,None,0); print("loaded",hex(b),ctypes.GetLastError(),file=sys.stderr)
class SYM(ctypes.Structure):
    _fields_=[('SizeOfStruct',W.ULONG),('TypeIndex',W.ULONG),('Reserved',ctypes.c_uint64*2),('Index',W.ULONG),('Size',W.ULONG),('ModBase',ctypes.c_uint64),('Flags',W.ULONG),('Value',ctypes.c_uint64),('Address',ctypes.c_uint64),('Register',W.ULONG),('Scope',W.ULONG),('Tag',W.ULONG),('NameLen',W.ULONG),('MaxNameLen',W.ULONG),('Name',ctypes.c_wchar*1024)]
dbg.SymFromAddrW.argtypes=[W.HANDLE,ctypes.c_uint64,ctypes.POINTER(ctypes.c_uint64),ctypes.c_void_p]
for line in sys.stdin:
    line=line.strip()
    if 'UE4SS.dll+' not in line: continue
    off=int(line.split('+')[1],16); s=SYM(); s.SizeOfStruct=88; s.MaxNameLen=1024; disp=ctypes.c_uint64()
    ok=dbg.SymFromAddrW(proc,base+off,ctypes.byref(disp),ctypes.byref(s))
    print(line, '->', s.Name[:160] if ok else '?', hex(disp.value) if ok else '')
