"""Print objects/functions referenced by a Blueprint function's bytecode (jmap dump). Usage: bcrefs.py <jmap> <func path>..."""
import json,struct,base64,sys
j=json.load(open(sys.argv[1],encoding='utf-8'))
o=j['objects']
addr={int(v['address'],16):k for k,v in o.items() if v.get('address')}
for k in sys.argv[2:]:
    s=base64.b64decode(o[k]['script'])
    print('==',k,len(s))
    last=None
    for i in range(len(s)-7):
        v=struct.unpack_from('<Q',s,i)[0]
        if v in addr:
            r=addr[v].split('/')[-1]
            if r!=last: print(f'{i:6} {r[:120]}'); last=r
