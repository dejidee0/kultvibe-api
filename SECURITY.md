# Security — KultVibe API

## Reporting a vulnerability

Email **hello@kultvibe.com** (the same contact as `https://api.kultvibe.com/.well-known/security.txt`
and `https://www.kultvibe.com/.well-known/security.txt`). Please include the endpoint, the steps to
reproduce it, and what an attacker gains. Do not test against other people's accounts or data, do not
run automated scanners against production, and give us a reasonable time to fix the issue before you
disclose it. We reply within 3 working days.

The frontend has its own policy in `Kultvibe-web/SECURITY.md`; the controls that protect data live here.

## Threat model (summary)

| Asset | Main threats | Main controls |
| --- | --- | --- |
| Accounts and sessions | credential stuffing, brute force, token theft, CSRF on the refresh cookie | ASP.NET Core Identity password hashes (PBKDF2-HMAC-SHA512, rehashed on sign-in when the format is upgraded), constant-time dummy check for unknown emails, per-account and per-IP lockout with backoff (B2), Turnstile (B1, flag), 15-minute access tokens, rotating refresh tokens with reuse detection, `__Host-` SameSite=Strict cookie, Origin check + `X-KV-Client` header (C3) |
| Admin and referee powers | takeover of a privileged account, privilege escalation | TOTP MFA required, re-checked every 12 hours, 10 hashed recovery codes (A4); privileged sessions last at most 24 hours (A5); sign out everywhere; password change revokes every session; alerts on new admin sign-ins and role changes (F2) |
| Personal data (emails, phones, OAuth ids) | database leak, logs, error reports | phones and OAuth ids encrypted with ASP.NET Data Protection plus a blind index for lookups (E1); log scrubber (E3); Sentry scrubbing, no PII (F1); least-privilege DB user (E2) |
| Other users' records | IDOR, mass assignment | policy on every endpoint, enforced by `AuthCoverageTests` (A1); ownership tests (A2); request DTOs only, never entities (A3) |
| SMS and email budget | OTP pumping, toll fraud | per-number, per-user and per-IP OTP caps; Nigerian mobile numbers only, premium ranges blocked; global daily SMS cap set in Admin → Security, with an alert (B3) |
| Availability | floods, scraping | per-user write and per-IP request limits with `Retry-After` (B4); optional Cloudflare-only origin lock (B5, flag); 1 MB request bodies |
| Uploads and rich text | stored XSS, malicious files, location leaks | rich-text sanitiser, allow-listed evidence links, magic-byte checks, Cloudinary re-encoding strips EXIF and GPS (C4) |
| Supply chain and secrets | leaked keys, vulnerable packages | gitleaks pre-commit and CI over the full history (D1); CI with Semgrep, vulnerable-package and auth-coverage gates (D2); Dependabot (D3); lockfiles and SHA-pinned actions (D4) |

Out of scope today: money movement. Read the "Before real money" checklist below before turning on any wallet feature.

## Controls in this repository

- **Errors.** No stack traces leave the API. Every error is ProblemDetails inside the usual
  `{ success, data, message, errors }` envelope, with a `correlationId` that matches the server log (C5).
- **Headers.** HSTS, `nosniff`, `X-Frame-Options: DENY`, Referrer-Policy and a deny-all CSP for JSON
  responses. `Server` and `X-Powered-By` are removed in code and in `web.config` (C1).
- **Health.** `/api/health` is public and returns only status and time. `/api/health/ready` is admin-only;
  it checks the database and pending migrations and never returns connection details (F3).
- **Scanning.** The `zap` workflow runs an active ZAP scan against an API that CI starts itself and a
  passive baseline against production. It fails on High findings (G1).

## Where the secrets live and how to rotate each one

All secrets live on the host: SmarterASP's ignored `appsettings.Production.json`, or environment
variables. For local work use `dotnet user-secrets`. None of them is ever committed.

To change production config, follow the method from Prompt 3:

1. Download the current file.
2. Back it up, dated, outside the repository.
3. Change only the keys named.
4. Upload it.
5. Run the health, count and CORS checks.

| Key | What it protects | How to rotate | Side effects |
| --- | --- | --- | --- |
| `Jwt:Secret` (≥ 32 chars) | access tokens; also the root of the OTP code HMAC | generate 64 random bytes and write them straight into the config, never displayed | live access tokens (15 min) stop validating and the web app silently refreshes (refresh tokens are random values stored hashed in the DB, not JWTs); outstanding email/SMS codes stop working, so users request a new one |
| `ConnectionStrings:DefaultConnection` | the app's DB login (`kultvibe_app`, least privilege; see `docs/DATABASE-ACCESS.md`) | change the password in the SmarterASP control panel, then in config | brief errors until both match |
| `ConnectionStrings:MigrationConnection` | owner login used only for `Migrate()` at startup | same as above; can be removed between releases when `Database:MigrateOnStartup` is false | none |
| `DataProtection:MasterKey` (32 bytes, base64) | encrypts the key ring in `App_Data/keys` | **do not simply replace.** The keys protected by the old master key can no longer be read, so the stored phones and OAuth ids become unreadable. Rotate by adding a new key ring: export, re-encrypt, test on a copy first | high risk; plan it |
| `Encryption:IndexKey` (≥ 32 bytes) | blind indexes for phone and OAuth lookups | needs a re-index job (not built yet); do not change casually | lookups fail until re-indexed |
| `Admin:Username` / `Admin:Password` | Basic auth for the one-time bootstrap only | change both; after the first admin exists, Basic is no longer accepted for admin screens | none |
| `Brevo:ApiKey` | transactional email | create a new key in Brevo, update config, delete the old key | none |
| `Termii:ApiKey`, `Termii:WebhookSecret` | SMS, delivery webhooks | new key and webhook secret in Termii, then update config | a webhook signed with the old secret raises an alert |
| `Cloudinary:ApiKey`, `Cloudinary:ApiSecret` | signed uploads | new key pair in Cloudinary, update config, revoke old | uploads in flight fail once |
| `OAuth:Google:ClientSecret`, `OAuth:Discord:ClientSecret` | social sign-in | new secret in each console, update config | none |
| `Turnstile:SecretKey` (+ `Turnstile:SiteKey`) | bot checks | rotate in the Cloudflare dashboard; the site key also goes to Vercel as `NEXT_PUBLIC_TURNSTILE_SITE_KEY` | none |
| `Sentry:Dsn` | error reporting | regenerate the client key in Sentry | none |

**Key ring backups.** `App_Data/keys` sits outside the web root, is never deployed over (the deploy
skips `App_Data`), and is useless without `DataProtection:MasterKey`. Back up the folder and the
master key separately, the key in a password manager. If you lose either one, the encrypted phones and
OAuth ids are lost for good: users would have to verify their phone and relink social sign-in again.

## Feature flags (all security-relevant ones default to off)

| Flag | Effect when on | Before turning it on |
| --- | --- | --- |
| `Features:Turnstile` | API requires a Turnstile token on signup, sign-in, code and waitlist requests | set `Turnstile:SiteKey`/`SecretKey` on the API and `NEXT_PUBLIC_TURNSTILE_SITE_KEY` on Vercel, redeploy the frontend first |
| `Features:CloudflareOnly` | API answers only Cloudflare IP ranges (refreshed weekly) | put `api.kultvibe.com` behind Cloudflare (orange cloud) and confirm `cf-ray` appears; otherwise the API locks everyone out |
| `Sentry:Dsn` (presence) | errors go to Sentry, scrubbed | create the project; optional `Sentry:Release`, `Sentry:TracesSampleRate` |

## Incident response

1. **Contain.**
   - A privileged account is affected: in Admin → Users, remove the role, or have the owner use
     *Sign out everywhere*.
   - A secret leaked: rotate it now, using the table above.
   - Under attack: tighten the limits in Admin → Security. Turn on `Features:Turnstile`, or
     `Features:CloudflareOnly` if the API is behind Cloudflare.
2. **Preserve.** Export the audit log, the SmarterASP request logs and the Sentry issues before you change
   anything else. Note the correlation ids.
3. **Assess.** Work out which data and users were affected and from when. The audit log records every
   admin action and security alert.
4. **Recover.** Fix and deploy via `dev` → `main` with CI green. Restore data from backup if needed.
5. **Notify.** Under the NDPA (Nigeria Data Protection Act 2023), tell the NDPC within 72 hours of
   becoming aware of a breach that is likely to put people at risk. Tell affected users without undue
   delay. Get legal advice.
6. **Learn.** Write it up in `docs/DECISIONS.md` and add a test that would have caught it.

## Before real money (checklist)

None of the items below are done yet. All of them are required before any wallet, payout or
paid-entry feature goes live:

- [ ] Independent penetration test of the API and frontend, with High and Medium findings fixed and retested.
- [ ] Hosting move (decision D7): off shared hosting to an environment with isolated compute, managed
      secrets and private database networking.
- [ ] Automated, encrypted database backups plus a **restore drill**: restore to a fresh database and
      record how long it took and how much data was lost.
- [ ] Key ring and master key backups tested by restoring them on a staging copy.
- [ ] Lawyer review: terms, privacy policy, NDPA compliance, payment-provider and gaming/betting rules.
- [ ] `Features:CloudflareOnly` on, with the API behind Cloudflare and a WAF.
- [ ] Turnstile on.
- [ ] Sentry on, with alert rules.
- [ ] Branch protection: CI and ZAP required on `dev` and `main`, with reviews.
- [ ] Ledger invariants tested: only the Wallet module writes entries, and the double-entry balance is checked.
