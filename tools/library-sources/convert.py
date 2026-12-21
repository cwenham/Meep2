import json, sys, csv
S, LIB = sys.argv[1], sys.argv[2]
def clean(t): return t.replace('\t', ' ').replace('\n', ' ').strip()

# Subdivisions: ISO 3166-2 from Debian's iso-codes. Meep recognises Ukraine's and Taiwan's sovereignty (Q725).
d = json.load(open(f'{S}/dl-isocodes/iso_3166-2.json'))['3166-2']
by = {x['code']: x for x in d}
def level(x):
    n, p = 1, x.get('parent')
    while p:
        n += 1
        p = by.get(p if '-' in p else x['code'].split('-')[0] + '-' + p, {}).get('parent')
    return n
dropped = {'CN-TW'}
rows = []
for x in d:
    if x['code'] in dropped: continue
    parent = x.get('parent')
    if parent and '-' not in parent: parent = x['code'].split('-')[0] + '-' + parent
    rows.append((x['code'].split('-')[0], x['code'], clean(x['name']), x['type'], parent or '', level(x)))
rows.sort(key=lambda r: (r[0], r[5], r[1]))
with open(f'{LIB}/Subdivisions.tsv', 'w', encoding='utf-8') as o:
    o.write("# name: Subdivisions\n# text: Name\n# keys: Code, Name\n# source: ISO 3166-2, from Debian's iso-codes (LGPL 2.1), as of December 2026; see NOTICE.md. Crimea and Sevastopol are Ukraine's; ISO's CN-TW is left out, as Taiwan has its own (Q725).\n")
    o.write("Name\tCode\tCountry\tType\tWithin\tLevel:integer\n")
    for c, code, name, typ, parent, lv in rows:
        o.write(f"{name}\t{code}\t{c}\t{typ}\t{parent}\t{lv}\n")
print('subdivisions', len(rows))

# Cities: GeoNames' places of 15,000 people or more.
admin1 = {}
for line in open(f'{S}/dl-geonames/admin1CodesASCII.txt', encoding='utf-8'):
    f = line.rstrip('\n').split('\t')
    if len(f) >= 2: admin1[f[0]] = f[1]
cities = []
for line in open(f'{S}/dl-geonames/cities15000.txt', encoding='utf-8'):
    f = line.rstrip('\n').split('\t')
    gid, name, ascii_, lat, lon, cc, a1, pop, tz = f[0], f[1], f[2], f[4], f[5], f[8], f[10], f[14], f[17]
    if not pop or int(pop) <= 0: continue
    cities.append((int(pop), clean(name), clean(ascii_), cc, admin1.get(f'{cc}.{a1}', ''), float(lat), float(lon), tz, int(gid)))
cities.sort(key=lambda c: (-c[0], c[1]))
with open(f'{LIB}/Cities.tsv', 'w', encoding='utf-8') as o:
    o.write("# name: Cities\n# text: Name\n# keys: Name, AsciiName\n# order: Population descending\n# source: GeoNames (geonames.org), cities15000, CC BY 4.0, as of December 2026; see NOTICE.md.\n")
    o.write("Name\tAsciiName\tCountry\tSubdivision\tPopulation:integer\tLatitude:number\tLongitude:number\tTimeZone\tGeoNameId:integer\n")
    for pop, name, ascii_, cc, sub, lat, lon, tz, gid in cities:
        o.write(f"{name}\t{ascii_}\t{cc}\t{clean(sub)}\t{pop}\t{lat}\t{lon}\t{tz}\t{gid}\n")
print('cities', len(cities))

# Rivers: every named river of 100 km or more in Wikidata.
rivers = {}
for path in (f'{S}/dl-wikidata/details.tsv', f'{S}/dl-wikidata/details-more.tsv'):
    lines = open(path, encoding='utf-8').read().splitlines()[1:]
    for line in lines:
        f = line.split('\t') + [''] * 5
        qid = f[0].strip('<>').rsplit('/', 1)[-1]
        name = f[1]
        if not name.endswith('"@en') or not f[2]: continue
        metres = float(f[2])
        if metres < 100000: continue
        countries = sorted(set(c for c in f[3].strip('"').split('|') if c))
        mouth = f[4][1:-4] if f[4].endswith('"@en') else ''
        rivers[qid] = (round(metres / 1000, 1), clean(name[1:-4]), countries, clean(mouth), qid)
ordered = sorted(rivers.values(), key=lambda r: (-r[0], r[1]))
with open(f'{LIB}/Rivers.tsv', 'w', encoding='utf-8') as o:
    o.write("# name: Rivers\n# text: Name\n# keys: Name, Wikidata\n# order: Length descending\n# source: Wikidata (CC0): every river with an English name and a length of 100 km or more, as of December 2026. Lengths are Wikidata's, in km; where sources differ it has the longest.\n")
    o.write("Name\tLength:number\tCountries:list\tMouth\tWikidata\n")
    for km, name, countries, mouth, qid in ordered:
        o.write(f"{name}\t{km}\t{'|'.join(countries)}\t{mouth}\t{qid}\n")
print('rivers', len(ordered))
