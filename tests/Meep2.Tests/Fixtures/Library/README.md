# Samples of fetched lists

Taken on 20 December 2026, for `FetchedBookTests` (library-expansion.md, Q749–Q751):

- `onecrl-sample.json`: five entries of Mozilla's OneCRL, from `firefox.settings.services.mozilla.com`, published by Mozilla.
- `disallowedcertstl.cab`: Microsoft's disallowed certificate list, whole and as signed, from `ctldl.windowsupdate.com`.
- `ccadb-sample.csv`: three rows of CCADB's `PublicAllIntermediateCertsWithPEMCSV`, from `ccadb.my.salesforce-sites.com`.

They're public lists of public certificates, kept here so the tests never touch the network.
