# Remaking the library's downloaded books

`Subdivisions.tsv`, `Cities.tsv` and `Rivers.tsv` in `src/Meep2.Modules/Library/` were made on 19 December 2026 from downloads, by these scripts (library-expansion.md, Q724–Q727). To bring them up to date, put each download in a folder of its own under one working folder, then run the scripts with Python's `-I` so nothing in those folders is imported:

| Folder | What goes in it | From |
|---|---|---|
| `dl-geonames/` | `cities15000.txt` (unzipped from `cities15000.zip`) and `admin1CodesASCII.txt` | <https://download.geonames.org/export/dump/> |
| `dl-isocodes/` | `iso_3166-2.json` | <https://salsa.debian.org/iso-codes-team/iso-codes/-/raw/main/data/iso_3166-2.json> |
| `dl-wikidata/` | `lengths.tsv`, from `rivers-candidates.rq` at <https://query.wikidata.org/sparql> (as TSV); then `details.tsv`, made by `details.py` | Wikidata |

Wikidata types some rivers as a kind of river (the Mersey is a "main stem"), so a second run of the candidates query with `?river wdt:P31 ?type . ?type wdt:P279 wd:Q4022` (leaving out "former river", Q27067659) gives `lengths-more.tsv`, and `details.py` on it `details-more.tsv`. The full query in one go times out on Wikidata's server, which is why it's done in two steps and in batches.

```bash
python3 -I details.py <folder>/dl-wikidata/lengths.tsv <folder>/dl-wikidata/details.tsv
python3 -I convert.py <folder> src/Meep2.Modules/Library
```

`convert.py` leaves `CN-TW` out of the subdivisions (Q725); check that ISO and GeoNames still put Crimea under Ukraine before replacing the files.
