import struct, capstone
P=r"C:\Program Files (x86)\Steam\steamapps\common\Haymaker\Haymaker\Binaries\Win64\Haymaker-Win64-Shipping.exe"
d=open(P,'rb').read()
pe=struct.unpack('<I',d[0x3c:0x40])[0]
nsec=struct.unpack('<H',d[pe+6:pe+8])[0]; opt=struct.unpack('<H',d[pe+20:pe+22])[0]
so=pe+24+opt; secs=[]
for i in range(nsec):
    b=d[so+40*i:so+40*i+40]; vs,va,rs,ro=struct.unpack('<IIII',b[8:24]); secs.append((b[:8].strip(b'\0'),va,vs,ro,rs))
# exception directory (pdata) for function bounds
ddir=pe+24+112
pd_rva,pd_sz=struct.unpack('<II',d[ddir+3*8:ddir+3*8+8])
def r2o(r):
    for nm,va,vs,ro,rs in secs:
        if va<=r<va+max(vs,rs): return ro+r-va
def o2r(o):
    for nm,va,vs,ro,rs in secs:
        if ro<=o<ro+rs: return va+o-ro
po=r2o(pd_rva); funcs=[struct.unpack('<III',d[po+12*i:po+12*i+12]) for i in range(pd_sz//12)]
import bisect
starts=[f[0] for f in funcs]
def func_of(r):
    i=bisect.bisect_right(starts,r)-1; return funcs[i] if i>=0 and funcs[i][0]<=r<funcs[i][1] else None
md=capstone.Cs(capstone.CS_ARCH_X86,capstone.CS_MODE_64); md.detail=False
def dis(start,end,maxn=400):
    o=r2o(start); out=[]
    for ins in md.disasm(d[o:o+(end-start)],start):
        out.append(ins)
        if len(out)>=maxn: break
    return out
def wstr_at(r,n=120):
    o=r2o(r); 
    if o is None: return None
    b=d[o:o+n*2]; s=b.decode('utf-16le',errors='replace').split('\0')[0]; return s
def astr_at(r,n=200):
    o=r2o(r)
    if o is None: return None
    return d[o:o+n].split(b'\0')[0].decode('latin1')
