# Post-quantum readiness assessment

Status: assessment plus a record of the hardening work built and measured as of 2026-12-06. Written 2026-12-06. Internal; not published on the site. The hardening changes described here are on branches (WireGuard link and cut-over, probe and CI guard, ML-DSA signatures); none of them is deployed, merged or in effect on the boxes yet.

## Summary

- **The advisory as heard is not supported by any source we could find.** No Anthropic publication mentions RSA-OAEP. What exists is (1) four Anthropic lattice-cryptography papers released 2026-11-30, which weaken confidence in the *post-quantum* algorithms (ML-KEM, ML-DSA), not in RSA; and (2) a joint industry and US-government statement (2026-12-02) urging migration to the NIST PQC standards as soon as possible. See [section 1](#1-what-the-advisory-actually-says).
- **No classical RSA-OAEP weakness applies to ReelBolt.** Our own code uses no RSA-OAEP. The only RSA we found is a GitHub App RS256 signing key that GitHub dictates. AWS KMS key wrapping is called without an RSA algorithm, so it uses KMS's symmetric default.
- **The quantum risk is real but long-term, and our biggest exposure is already covered.** The harvest-now-decrypt-later (HNDL) risk is to key exchange. We measured that the public edge (Cloudflare), most model and API vendors we call (not Stripe or GitHub HTTPS), and our own nginx, Go, Node and .NET stacks already negotiate hybrid `X25519MLKEM768` today. This coverage excludes the plaintext control-to-media link (T8) and the untested Cloudflare-to-origin hop (T2).
- **Nothing is urgent in the sense of "stop and fix".** There are a few cheap verifications and guard-rails (section 4), one real gap (plaintext traffic between the two boxes, a classical problem first and a harvest-now-decrypt-later problem second), and a longer tail of signature migrations that wait on vendors.
- **Where the work stands (2026-12-06).** The plaintext control-to-media gap (T8) has a built fix: an inter-box WireGuard link with a pre-shared key, a firewall and a smoke check, with a cut-over runbook in two-box deployment. A probe, a nginx `tls_group` log field and a CI guard against pinning TLS groups are built. ML-DSA-65 dual signatures for the runner update manifest (S2) and device requests (S1) are built. Nothing is deployed: no cut-over has run, the probe is not scheduled on the boxes, and no ML-DSA key is provisioned in release CI. The WireGuard handshake is Curve25519, so the link is post-quantum only through the pre-shared key.

## 1. What the advisory actually says

The question we were asked: "Anthropic says to move to post-quantum encryption as soon as possible because of possible vulnerabilities in RSA OAEP."

Two things must be kept apart.

| | (a) Classical weakness in RSA-OAEP or an implementation | (b) Quantum harvest-now-decrypt-later (HNDL) against RSA/ECC |
|---|---|---|
| Needs a quantum computer | No | Yes (a cryptographically relevant one) |
| Affects | A specific library or device with a padding or timing oracle (Manger-style) | Key exchange and key transport (RSA, DH, ECDH) of traffic recorded today; signatures only once a quantum computer exists |
| Action horizon | Patch now, per CVE | Migrate on a multi-year plan; key exchange first |

### What we found

- **No Anthropic statement about RSA-OAEP exists in anything we could read.** We searched anthropic.com news, the Anthropic formal-math repository, and news coverage. If the claim came from a specific post or message, we have not located it; it would need to be shared with us. We state this plainly rather than guess.
- **What Anthropic did publish:**
  - Four theoretical papers on lattice cryptography, found with unreleased Claude models, released on 2026-11-30. One describes a quantum algorithm against the lattice problems under ML-KEM and ML-DSA that only helps at key sizes far larger than any in use. Anthropic wrote that "for real-world key sizes, the method is still dramatically slower than the methods that already exist", that it "could not" be extended into a practical threat, and that the results "lower our long-term confidence in structured lattices". Fortune, 2026-12-01: <https://fortune.com/2026/12/01/elon-musk-rsa-encryption-rumor-anthropic-claude-post-quantum-lattice-cryptography/> (fetched 2026-12-06). Papers: <https://github.com/anthropics/formal-math/tree/main/lattices> (fetched 2026-12-06, page carries no date).
  - The same coverage says the papers "weren't about RSA". A rumour that an AI lab had broken RSA-2048 circulated before the release and was not substantiated; the same article quotes UCL's Steven Murdoch: "It's currently looking like the result is not about RSA".
  - A second Anthropic post, 2026-07-28, "Discovering cryptographic weaknesses": a key-recovery improvement against HAWK (a candidate signature scheme) and a 7-round AES-128 attack. Neither touches production systems and the post gives no migration advice. <https://www.anthropic.com/news/discovering-cryptographic-weaknesses> (fetched 2026-12-06).
  - The Cryptography Incident Review Group (21 cryptographers), per the Fortune article, advised: keep migrating, use the highest security level each application supports, combine schemes built on different mathematics (hybrids), and build systems that can swap an algorithm quickly. Its reasoning is that waiting leaves you on systems that "can be broken with far fewer quantum resources than this new attack requires".
- **The "move as soon as possible" statement is real, but it is not Anthropic's alone and not about OAEP.** A joint statement by Amazon, Anthropic, Apple, Cloudflare, Google, Meta, Microsoft, OpenAI and Oracle (2026-12-02) supports US government guidance "urging organizations to move to the algorithms in the NIST PQC standards and to accelerate the migration as soon as possible". <https://openai.com/index/joint-statement-post-quantum-cryptography/> (fetched 2026-12-06). A joint ONCD/NSA/CISA statement of the same date says recent frontier-model advances do "not pose an immediate, widespread threat" while stressing speed. <https://www.cisa.gov/news-events/news/joint-statement-recent-advances-cryptographic-and-cybersecurity-capabilities> (fetched 2026-12-06; the "immediate, widespread" wording is as relayed by our research pass, we did not re-read that exact sentence).
- **Classical RSA-OAEP issues found in 2025-2026 are product-specific, not algorithm-level.** Examples (search results, not individually verified by us): CVE-2026-41515 (non-constant-time OAEP label check in an NXP CAAM driver, Manger-style, Rapid7 <https://www.rapid7.com/db/vulnerabilities/cve-2026-41515/>), CVE-2023-52323 (PyCryptodome, an older example), CVE-2026-50268 (Steeltoe .NET, an OAEP option silently using PKCS#1 v1.5). We found no advisory against OpenSSL, Go `crypto/rsa`, .NET `RSA`, or AWS KMS `RSAES_OAEP`. Absence of results from one search is not proof; none of these products is a ReelBolt dependency in a way that reaches OAEP (see section 2).
- **Why OAEP does not help against the quantum threat:** Shor's algorithm breaks the RSA problem regardless of padding. OAEP versus PKCS#1 v1.5 matters only for classical oracle attacks.

### Timelines and standards (dated)

| Source | Statement | Date | URL |
|---|---|---|---|
| NIST FIPS 203 (ML-KEM) | Final standard | 2024-08-13 | <https://csrc.nist.gov/pubs/fips/203/final> (fetched) |
| NIST IR 8547 (final) | Final transition plan published 2026-10-27; secondary reports and Fortune: RSA and ECC deprecated after 2030, disallowed after 2035 | 2026-10 | <https://csrc.nist.gov/pubs/ir/8547/final> (fetched; the dates come from secondary reporting, we did not read the PDF) |
| UK NCSC | 2028 discover and plan, 2031 priority migration, 2035 complete | 2025-03-20 | <https://www.ncsc.gov.uk/guidance/pqc-migration-timelines> (fetched) |
| Gidney, "How to factor 2048 bit RSA integers with less than a million noisy qubits" | Under a million noisy qubits, under a week; the 2019 estimate was about 20 million | 2025-05-21 | <https://arxiv.org/abs/2505.15917> (fetched) |
| EU PQC roadmap | High-risk use cases by end-2030, all by end-2035 | 2025-06 | <https://digital-strategy.ec.europa.eu/en/policies/post-quantum-cryptography> (search result only, not read) |
| NSA CNSA 2.0 | Not fetched (HTTP 403) | | unverified |

Reading for a small SaaS: there is no regulatory deadline that binds ReelBolt directly today. The practical drivers are customers' procurement questions and the HNDL window for anything we send that must stay secret for years.

## 2. Inventory

"Exposure" separates **key exchange** (HNDL applies now) from **signature** (a quantum computer must exist at the time of forgery; no recorded-today attack). "RSA-OAEP exposure" is the classical question from section 1(a).

Legend: **Us** = we control the setting, **Vendor** = the vendor controls it.

### 2.1 Transport (key exchange)

| # | Place | Algorithm today | Quantum exposure | RSA-OAEP exposure | Control | PQ option available now |
|---|---|---|---|---|---|---|
| T1 | Browser to Cloudflare edge (`reelbolt.ai`) | TLS 1.3, **X25519MLKEM768 negotiated** (measured), cert ECDSA P-256 issued by Google Trust Services | Key exchange already hybrid PQ for clients that support it (Chrome, Edge, Firefox, Safari 26+). Cert signature classical | None | Vendor (Cloudflare) | Already on. PQ certificates: none exist on the public web yet |
| T2 | Cloudflare edge to origin nginx | Cloudflare "Automatic key exchange" prefers hybrid PQ to the origin when the origin supports it; PQ signatures to origin since mid-2026 (Cloudflare docs) | Hybrid if both ends support it | None | Us (origin) and vendor | Origin side supported (see T3). Whether Cloudflare actually negotiates PQ to our origin is **not verified**: needs the dashboard setting and an origin log or capture (section 4, Q1) **Status 2026-12-06:** read-only check of the Cloudflare zone: SSL mode `full`, edge `pq_keyex` on, origin PQ encryption (`origin_pqe`) is `supported`, which advertises PQ and uses it only if the origin prefers it. A direct probe of the origin nginx negotiated `X25519MLKEM768`. The nginx access log gains a `tls_group` field (`$ssl_curve`) in the open `pq-probe` change; it is not deployed, so whether Cloudflare itself negotiates PQ to the origin is still unproven. Plan: once the field is live and shows `X25519MLKEM768` for Cloudflare requests, set `origin_pqe` to `preferred`. |
| T3 | nginx (`nginx/https-server.conf.template`) | `ssl_protocols TLSv1.2 TLSv1.3`, `ssl_ciphers HIGH:!aNULL:!MD5`, **no `ssl_ecdh_curve`**, image `nginx:1.31.10-alpine` | Hybrid PQ is on by default: the image links OpenSSL 3.5.9 and, in a run of that exact image with a minimal TLS config, the server negotiated `X25519MLKEM768` (measured 2026-12-06) | None | Us | Already on by default. Risk: adding an explicit `ssl_ecdh_curve` list that omits it would turn it off (vendor guidance: `ssl_ecdh_curve ?X25519MLKEM768/X25519:secp384r1:prime256v1;` if one is ever needed) |
| T4 | Caddy ACME client (`caddy/Caddyfile`) | Let's Encrypt, Caddy default key type, no issuer pin; default groups include X25519MLKEM768 (Caddy docs) | Cert signature classical; ACME HTTPS to Let's Encrypt itself did **not** accept a PQ-only handshake (measured) | None | Us and vendor | Wait for Let's Encrypt: it is working on Merkle Tree Certificates with ML-DSA, targeted for "early February 2027", no firm date, no ML-DSA end-entity certs planned (<https://letsencrypt.org/2026/12/03/crypto-algorithms>, fetched). Caddy is optional (`tls` profile) and is not the path in front of production when Cloudflare terminates |
| T5 | Runner gateway mTLS (`sandbox/cmd/runner-gateway/tls_internal.go:145`) | Go `tls.Config{MinVersion: TLS13}`, with `RequireAndVerifyClientCert` set only when a client CA file is configured (otherwise it logs a warning, `tls_internal.go:146-160`), no `CurvePreferences`; certs ECDSA P-256 from `infra/scripts/gateway-internal-certs.sh` | Go 1.27 default config negotiated `X25519MLKEM768` in our test (measured), so key exchange is hybrid PQ by default as long as nobody sets `CurvePreferences`. Certs are classical signatures; private CA | None | Us | Already on via Go defaults. ML-DSA certs: Go 1.27 has `crypto/mldsa` (present in the local toolchain, `go doc crypto/mldsa`); a private CA could issue them, but wait for mainstream tooling |
| T6 | Gateway clients: pool waker (`sandbox/pkg/poolwaker/gatewaytls.go:114`) and .NET control-plane link (`inference/.../LocalRunnerTlsHandler.cs:42`) | Go TLS 1.3 client with client cert; .NET `SslClientAuthenticationOptions` (no protocol pinning in non-test code, confirmed by search) | Go: as T5. .NET 10 on Linux with OpenSSL 3.5: our .NET client completed a handshake against a server restricted to `X25519MLKEM768` (measured on the dev host, .NET 10.0.11 with OpenSSL 3.5.5) | None | Us | Already on. The production image `aspnet:10.0-alpine` ships OpenSSL 3.5.9 (measured), so we expect the same; not run in that image |
| T7 | pool-edge and engine-edge (`infra/compose/pool-edge/default.conf`, `engine-edge/default.conf.template`) | `listen 8080`, **plain HTTP**, protected by private subnet isolation (`infra/scripts/pool-isolation.sh`) | No TLS, so no key exchange to protect; classical confidentiality rests on network isolation | None | Us | Not a PQ question first; see U2 |
| T8 | Control box to media box: Postgres, RabbitMQ, Qdrant, Garage | `sslmode=disable`, `amqp://`, `http://` on a private IP link (`docs/two-box-deployment.md` calls Postgres a residual risk). Only the gateway link uses mTLS | Plaintext, so a passive recorder on that link would hold everything. HNDL is moot because there is nothing to break | None | Us | Enable TLS 1.3 (hybrid by default via OpenSSL 3.5 in the images), or a PQ-capable tunnel. See U2 **Status 2026-12-06:** the design is decided and implemented on branches, not deployed. An inter-box WireGuard link (`rbwg0`, inner `10.77.0.0/24`, UDP 51820 over the Hetzner private network) with a 256-bit pre-shared key carries Postgres, RabbitMQ, inference, engine-edge and runner-gateway traffic; a firewall step then closes the plaintext ports on the Hetzner interface, and an encryption smoke check proves it. Until the cut-over runs, the link is still plaintext. See two-box deployment, Encrypted inter-box link. Qdrant (6333/6334) is bound to the private IP and has no media-box consumer; Garage is not cross-box (object storage is R2 over HTTPS). |
| T9 | Postgres 16 / RabbitMQ / Garage / Qdrant TLS when enabled | Server-side TLS library groups | Depends on each project's OpenSSL | None | Us (config) and vendor | PostgreSQL 18 has an `ssl_groups` setting; Postgres 16 would need a patched `ssl_ecdh_curve`. Nothing found for RabbitMQ or Garage. Unverified, treat as wait-on-vendor |
| T10 | Outbound calls to providers | Runtime defaults (we pin no `SslProtocols`, no `CurvePreferences` in non-test code) | Hybrid when the vendor offers it, classical fallback otherwise. See 2.4 | None | Vendor | Nothing to do; keep it that way |
| T11 | SSH to the boxes and deploys | OpenSSH defaults on both ends; deploy workflow with pinned host keys; ed25519 keys | Key exchange is hybrid when both ends are new enough (see 2.3) | None | Us | Verify box OpenSSH version **Status 2026-12-06:** checked on both boxes: Ubuntu 24.04, OpenSSH 9.6p1. The default `KexAlgorithms` puts `sntrup761x25519-sha512` first and has no `mlkem768x25519-sha256` (`mlkem768x25519-sha256` arrives in OpenSSH 9.9). The `sshd-kex.sh` script (open `wg-link` change, not deployed) sets a server-side preference for `sntrup761x25519-sha512` first (the client's first mutually supported algorithm wins, so it only helps clients that offer a PQ algorithm), keeps the classical algorithms for CI and older clients, and switches to `mlkem768x25519-sha256` first once the box OpenSSH supports it. `PermitRootLogin` and `PasswordAuthentication` are `yes` on the boxes (known, documented). |
| T12 | Git and GitHub | SSH: our client negotiated `mlkem768x25519-sha256` with github.com (measured, OpenSSH 10.2). HTTPS to github.com and api.github.com rejected a PQ-only handshake (measured) | SSH: hybrid today. HTTPS: classical until GitHub offers it | None | Vendor | Prefer SSH remotes for pushes from boxes; wait on GitHub for HTTPS |

### 2.2 Signatures and keys (no HNDL; forgery only once a quantum computer exists)

| # | Place | Algorithm | Exposure | RSA-OAEP exposure | Control | PQ option |
|---|---|---|---|---|---|---|
| S1 | Device request signing `/api/v1/device/**` (`runner/internal/deviceapi/sign.go:97`; verify `inference/.../DeviceRequestAuthenticator.cs:88`, BouncyCastle 2.7.0) | Ed25519 over method, path, timestamp (120 s), nonce, body hash | Signature only. Each request is bound to a 120 s window and a nonce, so there is nothing to harvest and replay later. A future quantum attacker could forge requests with a registered device's public key | None | Us | ML-DSA (FIPS 204) or a hybrid. Go 1.27 `crypto/mldsa`; .NET 10 `MLDsa` is marked Experimental (SYSLIB5006) and needs OpenSSL 3.5+ **Status 2026-12-06:** implemented on the `mldsa` branch, not deployed. The runner adds an ML-DSA-65 signature (headers `X-ReelBolt-Signature-MLDSA`, `X-ReelBolt-Signature-Alg: ml-dsa-65`, FIPS context `reelbolt-device-request-v1`) beside Ed25519; the server verifies it with BouncyCastle (no dependency on the .NET `MLDsa` type). ML-DSA is enforced on the .NET server in `DeviceRequestAuthenticator` (not in the Go API runner-token step): a device with an ML-DSA key on file must present a valid ML-DSA signature. Every runner device client signs ML-DSA (`deviceapi.NewFromStore`). Residual: `/api/v1/runners/token` minting stays Ed25519-only until the api module is on Go 1.27; devices paired before the change have none and stay Ed25519-only until they pair again (no upgrade endpoint, on purpose). |
| S2 | Runner auto-update manifest (`runner/internal/update/verify.go:87`, public keys compiled in `update/pubkeys.go`) | Ed25519 | The most security-sensitive signature we own: a forged manifest could push code to customers' computers, and public keys are long-lived in shipped binaries | None | Us | Dual-sign (Ed25519 plus ML-DSA) and require both once all clients ship the new verifier. Needs code and a client rollout, so start early **Status 2026-12-06:** implemented on the `mldsa` branch, not deployed. A release can publish `manifest.json.mldsa.sig` (ML-DSA-65, prefix `ml-dsa-65:`). A client built with an ML-DSA public key must verify it when present; Ed25519 always has to verify. Release CI stamps the key and signs only when `RUNNER_RELEASE_PUBLIC_KEY_MLDSA` and `RUNNER_MANIFEST_MLDSA_SIGNING_KEY` are set; neither is set today, and `ReleaseRequireMLDSA` is never set by CI. The ML-DSA signature is optional by absence: a manifest without the file is accepted until `ReleaseRequireMLDSA` is stamped, which the runner update README schedules as a dated step after three consecutive stable releases have shipped the key. The build carries a single ML-DSA public key with no next-key slot, so rotating it needs a new release. |
| S3 | CLI release signing (`cli/release-signing.pub`, `ssh-keygen -Y sign`, `.github/workflows/cli-release.yml:127`) | ssh-ed25519 signatures | Signature only | None | Us | OpenSSH adds ML-DSA hybrid signature types in recent versions (release notes, partly read); revisit when the toolchain defaults to them |
| S4 | Container image signing (`.github/workflows/image-release.yml`, keyless cosign) | Sigstore keyless, short-lived ECDSA P-256 certs | Signature only; short-lived certs limit exposure | None | Vendor (Sigstore, GitHub OIDC) | Sigstore is building crypto agility; no finished PQ path found (Trail of Bits post, 2026-01-29, search result only). Wait |
| S5 | Open-source export signing (`tools/open-source-export/export.sh:351`) | `ssh-keygen` signature (ed25519 in selftest) | Signature only | None | Us | As S3 |
| S6 | Deploy SSH keys and host keys | ed25519 | Signature (authentication) only | None | Us | As S3. No sshd hardening files in the repo; boxes run distribution defaults |
| S7 | GitHub App JWT (`inference/.../GitHubAppClient.cs:530-567`) | **RS256** with an operator-supplied RSA PEM; GitHub sets the key | Signature only. The one RSA private key we found | None (signature scheme PKCS#1 v1.5, not OAEP encryption; no encryption role) | Vendor (GitHub issues the key) | Wait for GitHub. Keep the PEM in the secret store, rotate on its normal schedule |
| S8 | TLS certificates (edge GTS ECDSA P-256; internal CA ECDSA P-256) | ECDSA | Signature only; PQ certificates not available publicly | None | Vendor / Us | Wait (T1, T4). Internal CA could move first |
| S9 | Windows Authenticode for the runner | External cert, type not determinable from the repo | Signature only | None | Vendor | Wait |

### 2.3 Symmetric and hash-based (considered fine)

| Place | Algorithm | Note |
|---|---|---|
| User, session, engine and MCP-OAuth tokens (`api/services/jwt_service.go:108`, `oauth_service.go:155`, `EngineAdminToken.cs:56`) | HS256 (HMAC-SHA-256) | Symmetric. Grover's algorithm halves effective strength, so a 256-bit key is about 128 bits against a quantum attacker: acceptable. Keep keys at least 32 random bytes. Go tests pin HS256 only (`NonHS256Is401`) |
| OAuth PKCE `S256` | SHA-256 | Hash, fine |
| Webhooks in (Stripe `StripeSignature.cs:73`, Paddle `PaddleBillingProvider.cs:713`, GitHub `GitHubWebhookVerifier.cs:75`, Brevo header token) and out (`StandardWebhookSigner.cs:27`) | HMAC-SHA-256, constant-time compare | Symmetric, fine. The Brevo handler was not read; the repo describes it as a header token |
| Public API keys, confirmation tokens, tracked-link tokens | SHA-256 and HMAC | Hash and MAC, fine (not individually read) |
| DataProtection envelope (`inference/src/ReelBolt.Shared/DataProtection/KmsXmlEncryptor.cs:80`) | AES-256-GCM data key, wrapped by AWS KMS | Symmetric. AWS states KMS AES-256-GCM is already quantum resistant (<https://docs.aws.amazon.com/kms/latest/developerguide/pqtls.html>, fetched) |
| **KMS key wrapping** (`AwsKmsKeyWrapper.cs`) | `Encrypt`/`Decrypt` with no `EncryptionAlgorithm` set, so the default `SYMMETRIC_DEFAULT` | **No RSA-OAEP in our code.** The key spec is chosen in AWS, not in the repo: confirm in the AWS console that the key is symmetric (Q2). If it were an RSA key, calls would have to name `RSAES_OAEP_*` and would fail, so it almost certainly is symmetric |
| Social OAuth sign-in (Google, GitHub) | Plain OAuth2 code flow with a userinfo call; no `id_token` verification | No JWT signature verification, so no RSA/ECDSA JWT verification code to migrate |

A repository-wide search found no `crypto/rsa`, `RSACryptoServiceProvider`, `OAEP`, `RSAES_OAEP`, `ECDH`, `X25519` application code, `node-forge`, `jose` or `jsonwebtoken`. The only `RSA` hits are the GitHub App key (S7) and an RSA-2048 test CA in a .NET unit test (`LocalRunnerTlsTests.cs:35`).

### 2.4 Outbound provider probe (key exchange offered by the server)

Measured 2026-12-06 from a developer machine with `openssl s_client -groups X25519MLKEM768` (OpenSSL 3.5.5). A successful negotiation means the endpoint supports hybrid PQ key exchange. A handshake failure under a PQ-only restriction means that endpoint did not offer it; ordinary clients that also offer classical groups still connect. One probe per hostname, from one network path; CDN edges can differ by region.

| Endpoint | Result |
|---|---|
| `reelbolt.ai` (our edge) | X25519MLKEM768 |
| `api.openai.com`, `api.anthropic.com`, `generativelanguage.googleapis.com`, `accounts.google.com` | X25519MLKEM768 |
| `queue.fal.run`, `api.fish.audio`, `api.minimax.io`, `api.deepseek.com`, `api.higgsfield.ai` | X25519MLKEM768 |
| `api.paddle.com`, `api.brevo.com` | X25519MLKEM768 |
| `kms.us-east-1.amazonaws.com`, `kms.eu-central-1.amazonaws.com`, `sts.amazonaws.com` | X25519MLKEM768 (AWS documents hybrid PQ TLS on all KMS endpoints) |
| `api.hetzner.cloud` | X25519MLKEM768 |
| `api.stripe.com` | **Not offered** (handshake failure) |
| `github.com`, `api.github.com` (HTTPS) | **Not offered** (handshake failure) |
| `acme-v02.api.letsencrypt.org` | **Not offered** (handshake failure) |

Whether our own clients use PQ toward these depends on the client runtime. Measured on the dev host: Go 1.27 (`crypto/tls` default config) negotiated `X25519MLKEM768`; Node 24.20 (OpenSSL 3.5.7) connected to a server restricted to it; .NET 10.0.11 with OpenSSL 3.5.5 connected to a server restricted to it. The production images are Alpine 3.24 with OpenSSL 3.5.9 (`node:26-alpine` bundles 3.5.9; `aspnet:10.0-alpine` and `golang:1.27-alpine` ship `libssl3-3.5.9`; measured by running the images). The production runtimes were not exercised end to end against these endpoints.

## 3. Platform and library support

| Component | Version we run | PQ key exchange | PQ signatures | Source |
|---|---|---|---|---|
| OpenSSL | 3.5.9 in the nginx, Node and .NET Alpine images (measured) | ML-KEM and hybrid groups default since 3.5.0 (2025-04-08) | ML-DSA, SLH-DSA since 3.5.0 | <https://github.com/openssl/openssl/blob/master/NEWS.md> (fetched) |
| nginx | `1.31.10-alpine` | Default through OpenSSL 3.5 (measured); syntax per <https://blog.nginx.org/blog/pqc-nginx> (fetched) | OpenSSL 3.5 capable; certificate availability is the limit | |
| Go | Dockerfiles `golang:1.27-alpine`; `go.mod` `go 1.26.0` | `crypto/mlkem` and default `X25519MLKEM768` since 1.24; 1.26 adds further hybrid defaults and `crypto/hpke` | `crypto/mldsa` in 1.27 (present in the local 1.27.0 toolchain) | <https://go.dev/doc/go1.24>, <https://go.dev/doc/go1.26>, <https://tip.golang.org/doc/go1.27> (fetched) |
| .NET | 10 (`net10.0`) | Hybrid TLS works on Linux with OpenSSL 3.5 (measured); the docs we read cover primitives only. `MLKem` available | `MLDsa`, `SlhDsa`, `CompositeMLDsa` available; some are marked Experimental (SYSLIB5006) and which ones was not confirmed; need OpenSSL 3.5+ or Windows CNG PQC | <https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-10/libraries> (fetched) |
| BouncyCastle | 2.7.0 (`BouncyCastle.Cryptography`) | | Used for Ed25519 verification; its PQ API was not checked | repo |
| Node | `node:26-alpine` | Default hybrid group since 24.5.0 (22.20.0) per Cloudflare's client table; WebCrypto ML-KEM/ML-DSA since 24.7.0, still marked active development | | <https://developers.cloudflare.com/ssl/post-quantum-cryptography/pqc-support/>, <https://nodejs.org/api/webcrypto.html> (fetched) |
| Cloudflare | Free-plan proxy in front (per `docs/tls.md`, SSL mode Full or Full (strict) per `docs/tls.md`) | Edge: hybrid, TLS 1.3 only. Origin: "Automatic key exchange" | Origin ML-DSA since mid-2026; edge signatures in development | <https://developers.cloudflare.com/ssl/post-quantum-cryptography/> and `.../pqc-to-origin/` (fetched; page modified 2026-07-03) |
| AWS KMS | symmetric default | Hybrid PQ TLS on all endpoints | ML-DSA key specs; ML-KEM key specs | <https://docs.aws.amazon.com/kms/latest/developerguide/pqtls.html> and `.../symm-asymm-choose-key-spec.html` (fetched) |
| OpenSSH | 10.2 on the dev machine; box version unknown | `mlkem768x25519-sha256` default since 10.0 (2025-04-09); `sntrup761x25519-sha512` default since 9.0 (<https://www.openssh.com/txt/release-9.0>, fetched) | Hybrid ML-DSA types in recent releases (partly read) | <https://www.openssh.org/releasenotes.html> |
| JOSE/COSE | HS256 only here | | RFC 9964 (ML-DSA for JOSE and COSE), 2026-05-19, search result only | <https://datatracker.ietf.org/doc/rfc9964/history/> |

## 4. Prioritized plan

Effort is working time for one engineer, excluding review and deploy windows. "Urgent" means do it before the next release; "prudent" means schedule it in the next quarter or two. There is no item that should interrupt other work.

### Urgent (verify, hours)

| ID | Item | Effort | Why |
|---|---|---|---|
| Q1 | Confirm in the Cloudflare dashboard that "Automatic key exchange" for origin connections is on for `reelbolt.ai`, and (optional) capture or log one origin handshake to confirm `X25519MLKEM768`. Do **not** turn on the "Post-quantum hybrid" requirement: it returns a 525 if the origin lacks support, and the benefit over automatic does not justify an outage risk | 30 min | The edge side is measured PQ; the origin hop is the only edge-to-box segment we cannot test from outside **Status 2026-12-06: done as a check, the change is pending.** Findings are under T2. `origin_pqe` is `supported`; the plan is to set `preferred` after the `tls_group` log field is deployed and shows hybrid on Cloudflare requests. The "Post-quantum hybrid" requirement stays off. |
| Q2 | Confirm in AWS that the DataProtection KMS key is `SYMMETRIC_DEFAULT` (symmetric, AES-256-GCM, quantum resistant) and record the key spec in `docs/secrets.md` | 15 min | Closes the only place an "RSA-OAEP" question could have touched us **Status 2026-12-06: closed as moot.** AWS KMS is not used in production: the boxes set only `DATA_PROTECTION_KMS_LOCAL_KEY` (a local 32-byte symmetric wrapper); `KMS_KEY_ID` and AWS credentials are unset. There is no key spec to record. Re-open if KMS is enabled. |
| Q3 | Confirm the OpenSSH version on both boxes and on the deploy runner (`ssh -V`; if the boxes run an Ubuntu LTS with OpenSSH 9.x, it already prefers `sntrup761x25519-sha512`; 10.x prefers ML-KEM) | 20 min | We did not ssh to the boxes; inferred only **Status 2026-12-06: done.** Both boxes run OpenSSH 9.6p1 (sntrup761x25519 present, mlkem768x25519 absent). The deploy runner was not checked. |

### Quick config and guard-rails (no code change in the product)

| ID | Item | Effort | Notes |
|---|---|---|---|
| G1 | Add a scheduled external probe that fails if `reelbolt.ai` stops negotiating `X25519MLKEM768`, plus a CI check that the nginx image still negotiates it with the shipped template (the two commands in section 6) | 2 to 4 h | Protects against a future `ssl_ecdh_curve` or base-image change silently dropping PQ **Status 2026-12-06: implemented in the open `pq-probe` change, not merged or deployed.** `pq-probe.sh edge` runs daily from `.github/workflows/pq-probe.yml`; CI runs `nginx/tests/pq-kex.sh` against the shipped image and template; `pq-probe.sh interbox` and a systemd timer check the tunnel handshake, fail with `PQ_WG_NO_PSK` when the link has no preshared key, and look for plaintext TCP on the inter-box ports (enable it only after the cut-over). |
| G2 | State a rule in the operations docs: never set `ssl_ecdh_curve`, `CurvePreferences`, or an explicit TLS group list without keeping a hybrid group; for .NET never pin `SslProtocols` below TLS 1.3 for internal links | 1 h | No pinning exists today; the rule keeps it so **Status 2026-12-06: implemented in the open `pq-probe` change** as rules in `docs/tls.md`, enforced by `infra/scripts/check-pq-groups.sh` in CI. |
| G3 | Pin a policy of **hybrid only, never PQ-only**, with the classical component retained | 0.5 h | Matches the Cryptography Incident Review Group's advice and the structured-lattice caveat in section 1 **Status 2026-12-06: implemented in the open `pq-probe` change** (same `docs/tls.md` section as G2). |

### Needs a design decision, then work

| ID | Item | Effort | Priority |
|---|---|---|---|
| U2 | Encrypt the control-to-media link: TLS on Postgres (`sslmode=verify-full`), RabbitMQ (`amqps`), Qdrant and Garage, or put the whole link in a tunnel. With OpenSSL 3.5 in our images the TLS will be hybrid PQ by default. A WireGuard tunnel is a valid classical option but is not PQ unless paired with a post-quantum pre-shared-key scheme | 2 to 5 days, including certificate issuance and rotation, plus a deploy with a restart window | **Prudent, first.** It is a classical confidentiality gap before it is a PQ one, and it is the only place customer data and credentials cross a network unencrypted. Does not need to wait for anything **Status 2026-12-06: decided and built, not deployed.** Per-service TLS was rejected (Postgres 16 and RabbitMQ cannot do PQ groups, and it needs client changes in .NET and Go); a single WireGuard link with a pre-shared key covers every port. Rollout is expand-only: tunnel up, flip `CONTROL_PRIVATE_IP` and `ENGINE_PRIVATE_IP` to the inner addresses, then close the plaintext ports. The flip is gated by `INTERBOX_CUTOVER`, and a contract step removes the Hetzner-address `pg_hba` lines last. The WireGuard handshake is Curve25519, so PQ protection comes from the PSK and its rotation, not from the handshake. Steps and rollback (documented, including reverting `INTERBOX_CUTOVER`): two-box deployment, Encrypted inter-box link and the Cut-over to the tunnel section in the same page. |
| U3 | Same for `pool-edge` and `engine-edge` listeners on port 8080 | 1 to 2 days | Prudent, after U2 or together with it **Status 2026-12-06:** engine-edge and runner-gateway traffic from control to media rides the same tunnel and firewall (see U2). pool-edge (8091) is reached by pool nodes that are not on the tunnel and keeps the Hetzner bind through `POOL_EDGE_BIND_IP`; it stays plaintext on subnet isolation. |

### Needs code (signature migration; no HNDL, so not urgent)

| ID | Item | Effort | Priority |
|---|---|---|---|
| C1 | Runner auto-update manifest (S2): dual-sign Ed25519 plus ML-DSA, ship a verifier that checks both, then require both. Go 1.27 `crypto/mldsa` in the runner and signing tool | 3 to 5 days, plus a staged client rollout over several releases | **Prudent, first of the code items.** Long-lived compiled-in keys and code-execution consequence make it the highest-value signature to harden; the rollout latency is the reason to start early **Status 2026-12-06: implemented on the `mldsa` branch, not deployed.** Dual-signed manifest with `VerifyManifestDual`; the require-both step is not taken (see S2). The signing key and public stamp are not provisioned. |
| C2 | Device request signing (S1): add an ML-DSA algorithm identifier to the signed-request format with Ed25519 kept; .NET `MLDsa` may still be Experimental (unconfirmed), so either wait for it to stabilize or use BouncyCastle | 3 to 5 days | Prudent, after C1. Per-request signatures expire in 120 s, so the exposure is future forgery of a registered device **Status 2026-12-06: implemented on the `mldsa` branch, not deployed.** Uses BouncyCastle on the server. Existing devices stay Ed25519 until re-paired (see S1). |
| C3 | Crypto agility: put algorithm identifiers in the signed formats above so a swap is a config change | Included in C1 and C2 | The lattice results argue for being able to swap fast **Status 2026-12-06: partly done.** Both new formats carry an algorithm identifier (`ml-dsa-65`) and unknown identifiers are refused; a one-line config swap is not built. |

### Waits on vendors

| ID | Item | Waiting for |
|---|---|---|
| V1 | PQ certificates at the edge and via Let's Encrypt | Let's Encrypt Merkle Tree Certificates (targeted early February 2027) and browser support; Cloudflare edge signatures |
| V2 | Cosign keyless signing (S4) | Sigstore PQ support |
| V3 | GitHub App key (S7), GitHub and Stripe HTTPS PQ key exchange (T12, 2.4) | GitHub, Stripe |
| V4 | CLI and deploy signatures and SSH keys (S3, S5, S6) | OpenSSH hybrid ML-DSA types becoming default, GitHub deploy support |
| V5 | Postgres 16, RabbitMQ and Garage PQ TLS groups | Upstream projects; fine as long as they link OpenSSL 3.5 and we do not pin groups |
| V6 | Windows Authenticode PQ (S9) | Microsoft and the signing vendor |

### Safe as is

HS256 tokens and HMAC webhooks (symmetric), PKCE S256, AES-256-GCM envelope encryption, KMS symmetric wrapping, the device-request replay window, the browser-to-edge key exchange, and every probed model vendor.

## 5. Open questions and what we did not verify

### Verified as of 2026-12-06 (read-only checks)

- Cloudflare zone `reelbolt.ai`: SSL mode `full`, edge `pq_keyex` on, `origin_pqe` `supported`, minimum TLS 1.0, TLS 1.3 zero-RTT on.
- Origin nginx on the control box (1.31.9): a direct probe with OpenSSL 3.5.5 negotiates TLS 1.3 `X25519MLKEM768`, by default as well.
- Both boxes: Ubuntu 24.04, OpenSSH 9.6p1, host OpenSSL 3.0.13. OpenSSH has `sntrup761x25519-sha512` first and no `mlkem768x25519-sha256`.
- AWS KMS is not used in production; only the local key wrapper is set.
- Plaintext cross-box flows: media to control on Postgres 5432, RabbitMQ 5672 and inference 8080; control to media on engine-edge 8080 and runner-gateway 8090 (8443 is already mTLS). Pool nodes to pool-edge 8091 is not inter-box.

### Not verified, or not true yet

- Whether Cloudflare negotiates PQ to the origin. Needs the `tls_group` log field deployed; then set `origin_pqe` to `preferred`.
- Nothing described as built is deployed. The WireGuard link, firewall, smoke check, probe timer, sshd pin and ML-DSA verifiers have not run on the boxes or in production.
- The WireGuard handshake is Curve25519 and not post-quantum. Protection against recorded traffic holds only while the pre-shared key stays secret and is rotated.
- OpenSSH 9.6 on both boxes has no `mlkem768x25519-sha256` (added in OpenSSH 9.9); SSH key exchange with PQ-offering clients is `sntrup761x25519-sha512`, not ML-KEM, until the boxes move to OpenSSH 9.9 or later.
- Devices paired before the ML-DSA change, and runner builds without the ML-DSA public key, verify Ed25519 only. Requiring ML-DSA is not enabled.
- pool-edge (8091) remains plaintext, and Postgres 16 and RabbitMQ have no PQ TLS groups; the tunnel is the mitigation, not a TLS fix.

### Original open questions


- We never saw an Anthropic message about "RSA OAEP". If one exists, send it and this document should be revised against it.
- Resolved by the read-only checks of 2026-12-06 (see "Verified as of 2026-12-06" above): the origin hop configuration (T2; whether Cloudflare negotiates PQ is still open), box OpenSSH versions (T11, Q3) and the AWS key (Q2, moot: KMS is not used in production). Still not checked: the Windows Authenticode key type.
- NSA CNSA 2.0 and the NIST IR 8547 PDF were not read (HTTP 403 or search result only). The post-quantum 2026 resource-estimate papers beyond Gidney 2025 were not read; secondary coverage cites lower qubit counts, which we treat as unverified.
- .NET production-image hybrid negotiation, Go 1.26 (the `go.mod` minimum) behaviour and the Brevo webhook handler were not exercised.
- Client-side CA and the Cloudflare-to-origin certificate type (Cloudflare Origin CA or Let's Encrypt) were not determined from the repo.

## 6. Reproducing the measurements

```bash
# edge and any provider: succeeds only if the server offers the hybrid group
openssl s_client -connect reelbolt.ai:443 -servername reelbolt.ai -groups X25519MLKEM768 </dev/null 2>&1 | grep "Negotiated TLS1.3 group"

# the shipped nginx image with a minimal TLS config and no ssl_ecdh_curve
docker run --rm -p 127.0.0.1:19443:8443 -v "$PWD/dir:/c:ro" nginx:1.31.10-alpine nginx -c /c/nginx.conf -g 'daemon off;'
openssl s_client -connect 127.0.0.1:19443 -groups X25519MLKEM768 </dev/null 2>&1 | grep "Negotiated TLS1.3 group"
```

Client checks were run against a local `openssl s_server -groups X25519MLKEM768` with a Go, Node and .NET client; all three connected.

## 7. Sources

Fetched on 2026-12-06 unless marked otherwise. The CISA statement's exact wording was relayed by a research pass and not re-read.

- Fortune, 2026-12-01: <https://fortune.com/2026/12/01/elon-musk-rsa-encryption-rumor-anthropic-claude-post-quantum-lattice-cryptography/>
- Anthropic lattice papers: <https://github.com/anthropics/formal-math/tree/main/lattices>
- Anthropic, 2026-07-28: <https://www.anthropic.com/news/discovering-cryptographic-weaknesses>
- Joint industry statement, 2026-12-02: <https://openai.com/index/joint-statement-post-quantum-cryptography/>
- ONCD/NSA/CISA joint statement, 2026-12-02: <https://www.cisa.gov/news-events/news/joint-statement-recent-advances-cryptographic-and-cybersecurity-capabilities>
- Nextgov, 2026-12: <https://www.nextgov.com/cybersecurity/2026/12/anthropic-research-raises-questions-about-security-post-quantum-encryption/417476/>
- NIST FIPS 203 (2024-08-13): <https://csrc.nist.gov/pubs/fips/203/final>; NIST IR 8547: <https://csrc.nist.gov/pubs/ir/8547/final>
- UK NCSC, 2025-03-20: <https://www.ncsc.gov.uk/guidance/pqc-migration-timelines>
- Gidney, 2025-05-21: <https://arxiv.org/abs/2505.15917>
- Cloudflare PQ: <https://developers.cloudflare.com/ssl/post-quantum-cryptography/>, `.../pqc-to-origin/`, `.../pqc-support/`
- OpenSSL NEWS: <https://github.com/openssl/openssl/blob/master/NEWS.md>; nginx PQC: <https://blog.nginx.org/blog/pqc-nginx>
- Go release notes: <https://go.dev/doc/go1.24>, <https://go.dev/doc/go1.26>, <https://tip.golang.org/doc/go1.27>
- .NET 10 libraries: <https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-10/libraries>
- Node: <https://nodejs.org/api/webcrypto.html>; Caddy: <https://caddyserver.com/docs/caddyfile/directives/tls>
- Let's Encrypt, 2026-12-03: <https://letsencrypt.org/2026/12/03/crypto-algorithms>
- AWS KMS: <https://docs.aws.amazon.com/kms/latest/developerguide/pqtls.html>, <https://docs.aws.amazon.com/kms/latest/developerguide/symm-asymm-choose-key-spec.html>
- OpenSSH: <https://www.openssh.org/releasenotes.html>, <https://www.openssh.com/txt/release-9.0>
- Search results only, not opened by us: Rapid7 CVE-2026-41515 <https://www.rapid7.com/db/vulnerabilities/cve-2026-41515/>; GitHub SSH changelog <https://github.blog/changelog/2026-09-22-security-improvements-for-ssh>; Trail of Bits on Sigstore <https://blog.trailofbits.com/2026/01/29/building-cryptographic-agility-into-sigstore/>; RFC 9964 <https://datatracker.ietf.org/doc/rfc9964/history/>; EU roadmap <https://digital-strategy.ec.europa.eu/en/policies/post-quantum-cryptography>; Manger's attack <https://research.kudelskisecurity.com/2018/04/05/breaking-rsa-oaep-with-mangers-attack/>; Marvin <https://people.redhat.com/~hkario/marvin/>.
