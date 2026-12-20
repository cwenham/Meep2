import sys, urllib.request, urllib.parse, time, csv, io
src, out = sys.argv[1], sys.argv[2]
ids = [l.split('\t')[0].strip('<>').rsplit('/',1)[1] for l in open(src).read().splitlines()[1:] if l.strip()]
ids = sorted(set(ids))
Q = """SELECT ?river (SAMPLE(?label) AS ?name) (MAX(?metres) AS ?length) (GROUP_CONCAT(DISTINCT ?iso; separator="|") AS ?countries) (SAMPLE(?mouthName) AS ?mouth) WHERE {
  VALUES ?river { %s }
  ?river p:P2043 ?st . ?st wikibase:rank ?rank . FILTER(?rank != wikibase:DeprecatedRank)
  ?st psv:P2043/wikibase:quantityNormalized/wikibase:quantityAmount ?metres .
  OPTIONAL { ?river rdfs:label ?label . FILTER(LANG(?label) = "en") }
  OPTIONAL { ?river wdt:P17 ?country . ?country wdt:P297 ?iso . }
  OPTIONAL { ?river wdt:P403 ?mo . ?mo rdfs:label ?mouthName . FILTER(LANG(?mouthName) = "en") }
} GROUP BY ?river"""
with open(out, 'w') as o:
    header = False
    for i in range(0, len(ids), 500):
        batch = ids[i:i+500]
        q = Q % ' '.join('wd:' + x for x in batch)
        for attempt in range(4):
            try:
                req = urllib.request.Request('https://query.wikidata.org/sparql', data=urllib.parse.urlencode({'query': q}).encode(),
                    headers={'Accept': 'text/tab-separated-values', 'User-Agent': 'Meep2-library-builder/1.0', 'Content-Type': 'application/x-www-form-urlencoded'})
                text = urllib.request.urlopen(req, timeout=120).read().decode('utf-8')
                if 'Exception' in text[:2000]: raise Exception('server: ' + text[:200])
                break
            except Exception as e:
                print('retry', i, e, file=sys.stderr); time.sleep(10)
        else:
            sys.exit('failed batch %d' % i)
        lines = text.splitlines()
        if not header: o.write(lines[0] + '\n'); header = True
        for l in lines[1:]: o.write(l + '\n')
        time.sleep(1)
print('done', len(ids))
