# Library notices

The books in this folder are read by the Enumerate verb. Most came from the original Meep's `BaseTextLibrary`.

## Common Passwords

`CommonPasswords.txt` is the top 1,000 entries of the 10-million-password list from SecLists, by Daniel Miessler:
<https://github.com/danielmiessler/SecLists/blob/master/Passwords/Common-Credentials/10-million-password-list-top-1000.txt>

SecLists is published under the MIT License:

```
MIT License

Copyright (c) 2018 Daniel Miessler

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
```

## Tarot and the I Ching

`Tarot.tsv` lists the 78 cards of the Rider–Waite–Smith deck (1909) by name, and `IChing.tsv` the 64 hexagrams of the I Ching in King Wen's order, with their traditional names, the English names and symbols from the Unicode Standard's Yijing Hexagram Symbols block (U+4DC0–U+4DFF), and their lines and trigrams. The names and orders are public domain; no artwork or commentary is included.

## Sequences and the machine's own books

Fibonacci, Primes and Moon Phases are worked out as they're wanted, not stored. Moon Phases follows the methods in Jean Meeus, *Astronomical Algorithms* (2nd edition, 1998), chapters 25, 47 and 49, and ΔT from Espenak and Meeus's polynomials. Root Certificates and Encodings are read from the machine Meep runs on.

## Subdivisions

`Subdivisions.tsv` is made from `iso_3166-2.json` in Debian's iso-codes (<https://salsa.debian.org/iso-codes-team/iso-codes>), which is published under the GNU Lesser General Public License, version 2.1 or later. The list is ISO 3166-2's, except that the code CN-TW is left out, as Meep counts Taiwan as a country with subdivisions of its own (library-expansion.md, Q725).

## Cities

`Cities.tsv` is made from GeoNames' `cities15000` and `admin1CodesASCII` (<https://www.geonames.org>), licensed under the Creative Commons Attribution 4.0 License (<https://creativecommons.org/licenses/by/4.0/>). Only some fields were kept, and the places were put in order of population.

## Rivers

`Rivers.tsv` is made from Wikidata (<https://www.wikidata.org>), whose data is in the public domain under CC0: every item that is a river, or a kind of river, with an English name and a length of 100 km or more.
