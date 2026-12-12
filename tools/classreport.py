import json,os,sys,re
j=json.load(open([f for f in os.listdir('.') if f.endswith('.jmap')][0],encoding='utf-8'))
o=j['objects']
def short(n): return n.split('.')[-1] if n else n
def ptype(p):
    t=p['type']
    for k in ('struct','property_class','enum','inner','meta_class','interface_class'):
        if k in p:
            v=p[k]; t+='<'+(ptype(v) if isinstance(v,dict) else str(short(v)))+'>'
    return t
def report(cls, out, depth=0):
    c=o.get(cls)
    if not c: out.append(f'!! missing {cls}'); return
    out.append(f'\n=== {short(cls)}  (super: {short(c.get("super_struct"))})  props_size={c.get("properties_size")}')
    for p in c.get('properties',[]):
        out.append(f'  P {p["offset"]:>5} {p["name"]:40} {ptype(p)}')
    for ch in c.get('children',[]):
        f=o.get(ch)
        if not f or f.get('type')!='Function': continue
        params=[f'{q["name"]}:{ptype(q)}' for q in f.get('properties',[]) if 'CPF_Parm' in q.get('flags','')]
        out.append(f'  F {short(ch).split(":")[-1]}({", ".join(params)})  [{f.get("function_flags","")[:60]}]')
out=[]
for cls in sys.argv[1:]:
    chain=cls
    while chain and ('/Game/' in chain or '/Script/Haymaker' in chain):
        report(chain,out); chain=o.get(chain,{}).get('super_struct')
    out.append(f'  -> native base: {chain}')
print('\n'.join(out))
