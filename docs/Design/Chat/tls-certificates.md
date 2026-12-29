# TLS certificates: loading fewer, and faster

Written 16 December 2026, on the branch `tls-test-failures`. Questions are numbered from Q681, after [secrets-follow-up.md](secrets-follow-up.md)'s. Built first, to the recommendations; each question says what was built, so an answer that differs is a change to make.

## What went wrong

Three TLS tests failed in most full runs on the iMac and passed when run alone: `Listen_takes_https_with_a_certificate`, `Listen_asks_for_client_certificates_and_Verify_checks_the_one_tls_proved` and `Under_tls_a_websockets_answer_covers_the_servers_certificate`. Verify tests that build certificate chains sometimes failed with them.

On macOS, .NET can only use a certificate's key for TLS, or sign with it, once the key is in a keychain. So joining a key to a certificate (`CopyWithPrivateKey`, `CreateFromPem` with a key, `CreateSelfSigned`) or loading PKCS#12 makes a temporary keychain, through `securityd`. `securityd` takes these one at a time for the whole machine. On the iMac, timed alone:

| Step | Time |
|---|---|
| Join a key to a certificate | 0.73–1.8 s |
| `CreateFromPem` with a key | 0.75 s |
| Export to PKCS#12 | 0.24 s |
| Load PKCS#12 | 0.88 s |
| Sign with a key in a keychain | 0.43 s |
| Sign with a key in memory | 1 ms |

Sixteen at once took 7.5 s each, and the total grew in line with the count.

In a full run, about ten meep:// Listens in `MeepTransportTests` start within the same five seconds, and each made its own copy of the built-in certificate. Each copy took about 16.7 s. A TLS test that started then had its Listen load its certificate 15–18 s later, while the test waited 10 s for the port. The test saw "Connection refused" or "The condition never came true". When the test failed while the load was still running, the pipeline couldn't stop until it finished, so the test's clean-up timed out too, and that error replaced the test's own.

Each temporary keychain is a file in `$TMPDIR`, deleted when its certificate is disposed. The iMac had 1,241 left there by test runs since 9 December, from certificates not disposed before the process ended.

## Q681. Listens share what they load

Every meep:// Listen with a port of its own made its own copy of the process's certificate (Q451), because the HTTP server disposed the certificate it was given. Two Listens given the same files loaded them twice.

Now `Certificates.Load` hands out a `SharedCertificate`: a share of what was loaded, kept by the hash of the files' contents. A Listen that loads files another Listen holds gets the same certificate at once. The HTTP server lets go of its share when it stops, and the last share disposes the certificate. A file changed since it was loaded hashes differently, so it's loaded afresh. The meep:// certificate is made once and kept for the life of the process, as nothing else holds it.

The daemon's own API (`ServerCertificates.Load`) loads its certificate for itself, as before, since it keeps it for the life of the daemon and shares it with nothing.

**Q681. Share loaded certificates by their files' contents, and keep one meep:// certificate per process.** As described. The alternative, keeping every certificate ever loaded, would never let a replaced certificate go. *Built as described. Recommendation: as built.*

**Answer:** A `CertificatePool`, as its own class, in place of `Certificates.Load` and `SharedCertificate`. Certificates are pooled by their files' contents, as built. `Rent(certificate, key)` returns a lease, and disposing the lease gives the certificate back. A certificate nothing has rented is kept for 60 s before it's disposed, so a pipeline reloaded, a source restarted or a Listen moved to a new port doesn't load it again. The meep:// certificate is an entry pinned for the life of the process. It's a pool, not a factory, because callers get the shared certificate itself and must not dispose it: the name says it's shared and has to be given back, as `ArrayPool<T>` and `ObjectPool<T>` do. `Certificates` keeps only `WhyNot`. *Built 16 December 2026: `CertificatePool.cs`, with `CertificatePool.Shared` for Listens; loading the files stays in `CertificateFiles`.*

## Q682. No PKCS#12 round trip except on Windows

A PEM certificate and key were loaded, exported to PKCS#12 and loaded again, because a key loaded from PEM lives only in memory. That's only a problem on Windows, where SChannel can't use such a key. macOS has already put it in a temporary keychain by then, and OpenSSL on Linux uses it as it is. On macOS the round trip cost two more keychain operations, about 1.1 s alone, each time.

Now `CertificateFiles.ForTls` makes the round trip only on Windows. The same goes for the meep:// certificate, which is made in memory.

**Q682. Go through PKCS#12 only on Windows.** As described. *Built as described. Recommendation: as built.* Tested on macOS, and on strawberry.local (Linux arm64): https:// with the key in the certificate's file and apart, wss://, and two meep:// Listens presenting the same certificate.

**Answer:** As built and described.

## Q683. A Listen stopped while loading stops at once

A Listen loaded its certificate before binding its port, on its own thread, and couldn't stop until the load finished. With the keychain busy, that was long enough for a pipeline asked to stop to look hung.

Now Listens rent with `CertificatePool.RentAsync`, which loads on the thread pool and stops waiting when the Listen is stopped. A certificate that arrives after that goes back to the pool.

**Q683. Load certificates on the thread pool, and stop waiting when stopped.** As described. *Built as described. Recommendation: as built.*

**Answer:** As built.

## In the tests

- `TestPki` and `TestCa` keep their keys in memory and sign with them there (`SignedInMemory`), so issuing a certificate or a CRL takes a millisecond rather than half a second. Their certificates no longer carry the private key, which no test used.
- `TestPki.IssueToFile` writes a certificate and its key straight to a PEM file, for a server or client that loads it from there, without joining them first. The daemon, Raft, meep:// and connection-proof tests use it, and four copies of a `WritePem` helper are gone.
- The self-signed certificates tests make come from `SignedInMemory` too (28 December 2026). `CreateSelfSigned` joins the key to the certificate, so tests written after this was fixed had brought the queue back.
- The tests that can't avoid the keychain, those with a TLS server or that load a PKCS#12 file, run one at a time, marked `[NotInParallel(MacKeychain.InUse)]`. They queue in `securityd` whatever happens; this way each one's time limit starts only when its turn comes.
- `TestRun.Begin` and `BeginLive` stop their pipeline through `Stopping.StopAsync`. A pipeline that hasn't stopped within `Wait.Limit` fails the test after it finishes, from an `AfterEvery(Test)` hook, instead of throwing as it's disposed. A test that failed keeps its own error, with the pipeline that didn't stop noted in its output.
