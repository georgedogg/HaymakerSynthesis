import struct,glob,sys
f=sys.argv[1]; d=open(f,'rb').read()
n,rva=struct.unpack('<II',d[8:16]); st={}
for i in range(n):
    t,sz,off=struct.unpack('<III',d[rva+12*i:rva+12*i+12]); st[t]=(sz,off)
off=st[4][1]; cnt,=struct.unpack('<I',d[off:off+4]); mods=[]
for i in range(cnt):
    b,sz2,_,_,nrva=struct.unpack('<QIIII',d[off+4+108*i:off+4+108*i+24])
    ln,=struct.unpack('<I',d[nrva:nrva+4]); mods.append((b,sz2,d[nrva+4:nrva+4+ln].decode('utf-16le').split('\\')[-1]))
def where(a):
    for b,s,nm in mods:
        if b<=a<b+s: return f'{nm}+{a-b:#x}'
eo=st[6][1]; tid,=struct.unpack('<I',d[eo:eo+4])
code,flags,rec,addr,np_=struct.unpack('<IIQQI',d[eo+8:eo+36]); params=struct.unpack('<15Q',d[eo+40:eo+160])
ctxsz,ctxrva=struct.unpack('<II',d[eo+160:eo+168])
rsp,=struct.unpack('<Q',d[ctxrva+0x98:ctxrva+0xa0]); rip,=struct.unpack('<Q',d[ctxrva+0xf8:ctxrva+0x100])
print('code',hex(code),'at',where(addr),'params',[hex(p) for p in params[:np_]],'rip',where(rip))
mo=st[5][1]; nr,=struct.unpack('<I',d[mo:mo+4]); stack=b''
for i in range(nr):
    s,sz,r=struct.unpack('<QII',d[mo+4+16*i:mo+4+16*i+16])
    if s<=rsp<s+sz: stack=d[r+(rsp-s):r+sz]
out=[]
for i in range(0,min(len(stack),0x5000),8):
    v,=struct.unpack('<Q',stack[i:i+8]); w=where(v)
    if w and not w.startswith(('ntdll','VCRUNTIME','ucrt','MSVCP')): out.append(w)
print('\n'.join(out[:40]))
