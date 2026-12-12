"""Builds src/Resources/variants.json from the curated entries already there plus tools/variants_*.txt."""
import json, re, glob, sys
NOW = 2026
path = 'src/Resources/variants.json'
data = json.load(open(path))
makes = json.load(open('src/Resources/makes_models.json'))
problems = []
for f in sorted(glob.glob('tools/variants_*.txt')):
    make = None
    for n, line in enumerate(open(f, encoding='utf-8'), 1):
        line = line.strip()
        if not line or line.startswith('# '): continue
        if line.startswith('=='):
            make = re.sub(r'\s+(extra|more)$', '', line[2:].strip()); continue
        parts = [p.strip() for p in line.split('|')]
        if len(parts) != 3: problems.append(f'{f}:{n} bad line'); continue
        model, gens, vars_ = parts
        if make not in makes: problems.append(f'{f}:{n} unknown make {make}'); continue
        if model not in makes[make]: problems.append(f'{f}:{n} unknown model {make} {model}'); continue
        d = data.setdefault(make, {}); d.setdefault('chassis', {}); d.setdefault('variants', {})
        if gens and gens != '(none)':
            gl = []
            for g in gens.split(';'):
                m = re.match(r'^(.*\S)\s+(\d{4})-(\d{4}|now)$', g.strip())
                if not m: problems.append(f'{f}:{n} bad generation "{g}"'); continue
                a, b = int(m.group(2)), NOW if m.group(3) == 'now' else int(m.group(3))
                if a > b or a < 1950: problems.append(f'{f}:{n} bad years "{g}"')
                gl.append([m.group(1), a, b])
            if gl: d['chassis'][model] = gl
        vs = [v.strip() for v in vars_.split(',') if v.strip()]
        old = d['variants'].get(model, [])
        merged = list(dict.fromkeys(old + vs))
        if merged: d['variants'][model] = merged
total = sum(len(v) for v in makes.values())
missing = [f'{mk} {md}' for mk, mods in makes.items() for md in mods
           if md not in data.get(mk, {}).get('chassis', {}) and md not in data.get(mk, {}).get('variants', {})]
nogen = [f'{mk} {md}' for mk, mods in makes.items() for md in mods if md not in data.get(mk, {}).get('chassis', {})]
gens = sum(len(g) for mk in data if not mk.startswith('_') for g in data[mk].get('chassis', {}).values())
vars_n = sum(len(v) for mk in data if not mk.startswith('_') for v in data[mk].get('variants', {}).values())
data['_note'] = ("Chassis/generation codes per model as [code, first year, last year] (overlapping years are normal "
                 "at model changes), and common engines/variants. Edit freely; restart the app afterwards.")
data['_version'] = int(sys.argv[1]) if len(sys.argv) > 1 else 2
json.dump(data, open(path, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
print(f'models {total}, covered {total-len(missing)}, without generations {len(nogen)}, generations {gens}, variants {vars_n}')
print('missing:', missing)
print('no generations:', nogen)
print('problems:', problems)
