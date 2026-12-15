# Accounts (Phase 2 Identity module)

Built 2026-12-02. Off in production until the owner switches it on.

## Endpoints

| Method | Path | Notes |
| --- | --- | --- |
| POST | `/api/auth/register` | email, password (min 8), optional handle, userType, companyName (Brand), interests. 202, same reply whether or not the email exists. Emails a 6-digit code. |
| POST | `/api/auth/verify-otp` | email + code. Signs in: access token in the body, refresh token in the `__Host-kv_refresh` cookie. |
| POST | `/api/auth/resend-otp` | one code per minute and five per hour per email; same reply for unknown emails. |
| POST | `/api/auth/login` | wrong email and wrong password give the same 401. Unverified: 403 with `EmailNotVerified` and a new code. |
| POST | `/api/auth/refresh` | needs header `X-KV-Client`. Rotates the cookie; reuse of a rotated token revokes the whole family. |
| POST | `/api/auth/logout` | needs header `X-KV-Client`. Revokes the family, clears the cookie. |
| POST | `/api/auth/forgot-password` | same reply whether or not the email exists. |
| POST | `/api/auth/reset-password` | email + code + newPassword. Revokes every session. |
| GET | `/api/auth/me` | Bearer token. |
| PATCH | `/api/users/me` | Bearer token. handle, userType, companyName, games, city, interests, completeOnboarding. |
| GET | `/api/auth/oauth/providers` | which of google/discord are switched on. |
| GET | `/api/auth/oauth/{provider}/start` and `/callback` | state + PKCE; callback redirects to `/login?oauth_code=...` (one minute, single use). |
| POST | `/api/auth/oauth/exchange` | swaps the one-time code for a session. |
| POST | `/api/admin/bootstrap` | Basic auth, one time: grants Admin to a verified account. |

Every `/api/auth/*` and `/api/users/*` endpoint answers 404 while `Features:AccountsOpen` is false.

## Security summary

- OTP: 6 digits, stored as an HMAC (key derived from `Jwt:Secret`), 10 minute expiry, 5 attempts, a new code replaces the old one.
- Access token: HS256 JWT, 15 minutes. Refresh token: 256-bit random, stored as SHA-256, 7 days, rotated on every use, rowversion guards concurrent rotation.
- Cookie: `__Host-kv_refresh`, HttpOnly, Secure, SameSite=Strict, Path=/ (www.kultvibe.com and api.kultvibe.com are the same site). The old `kv_refresh` cookie (Path=/api/auth) is still read once and then cleared, so nobody was signed out by the switch.
- CSRF: every cookie-authenticated endpoint needs the `X-KV-Client` header, and a browser Origin must be in `CORS:AllowedOrigins`.
- Passwords: ASP.NET Core password hasher; unknown emails still run a hash so timing does not reveal accounts.
- Per-IP limits on every auth route plus per-email throttles in the service.

## Config keys (names only; set on the host, never in git)

| Key | Needed when |
| --- | --- |
| `Jwt:Secret` | before `Features:AccountsOpen` is true (at least 32 characters; startup fails without it once accounts are open) |
| `Features:AccountsOpen` | `true` to open accounts |
| `Features:OAuthGoogle`, `OAuth:Google:ClientId`, `OAuth:Google:ClientSecret` | Google sign-in |
| `Features:OAuthDiscord`, `OAuth:Discord:ClientId`, `OAuth:Discord:ClientSecret` | Discord sign-in |
| `OAuth:ApiBaseUrl`, `OAuth:FrontendBaseUrl` | already default to the production URLs |
| `Auth:RefreshCookie:SameSite` | only if the frontend moves to another site (default Strict) |
| `Brevo:ApiKey` | already set; also sends the OTP emails, match results and tournament reminders |
| `Features:PhoneVerification` | `false` until the Termii sender ID is approved. While off, "verified" means email verified and the phone step is hidden |
| `Termii:ApiKey`, `Termii:WebhookSecret`, `Termii:BaseUrl`, `Termii:SenderId` | phone codes (DND channel). `SenderId` stays empty until CAC registration. Startup refuses `PhoneVerification=true` without key, base URL and sender ID |
| `Cloudinary:CloudName`, `Cloudinary:ApiKey`, `Cloudinary:ApiSecret` (optional `Cloudinary:MaxAvatarBytes`, default 2 MB) | avatar uploads; without them the avatar endpoints answer 422 "not set up yet" |
| `Jobs:TournamentReminders` | defaults to true (reminder emails 24 hours before a tournament) |

Owner-editable settings live in the database, not config: the Founding Member limit (`AppSettings` row `FoundingMembers:Limit`, default 1,000) is changed from the admin screen or `PUT /api/admin/settings/founding-members`.

Provider redirect URIs to register: `https://api.kultvibe.com/api/auth/oauth/google/callback` and `https://api.kultvibe.com/api/auth/oauth/discord/callback`.

Frontend: `NEXT_PUBLIC_ACCOUNTS_OPEN=true` in Vercel (build-time) when accounts open.

## Phase 2 modules (Prompt 3)

Public (no account, work while accounts are closed): `GET /api/tournaments`, `GET /api/tournaments/{id}`, `GET /api/leaderboards` (scope global|region|city, period weekly|monthly|all, game), `/api/leaderboards/cities` (this week's city ELO gains), `/api/leaderboards/recruiters`, `/api/leaderboards/tiers`, `GET /api/players/{handle}`, `GET /api/search?q=&type=`.

Signed in (404 while accounts are closed): `/api/users/me/{ranks,streak,matches,tournaments,achievements,referrals,teams,team-invites,export}`, avatar (`POST avatar/signature`, `PUT avatar`, `DELETE avatar`), phone (`POST phone`, `POST phone/verify`), `DELETE /api/users/me` (soft delete, personal fields erased), `/api/notifications` (list, unread-count, read, read-all, delete, clear), `/api/teams` and `/api/team-invites/{id}/accept|decline`, `POST|DELETE /api/tournaments/{id}/registration`.

Admin role: `/api/admin/tournaments`, `/api/admin/matches` (record; `/{id}/reverse` for corrections), `/api/admin/users` and roles, `/api/admin/signups/sources`, `/api/admin/settings/founding-members`, `/api/admin/audit`, `/api/admin/ai/budgets`. Every admin action writes an `AuditLogs` row.

Webhook: `POST /api/webhooks/termii`, header `X-Termii-Signature` = HMAC-SHA512 of the raw body with `Termii:WebhookSecret` (hex or base64). 401 when missing or wrong; repeats are stored once. Register this URL in the Termii dashboard.

Realtime: SignalR hub `/hubs/kultvibe` (token as `?access_token=`). Each connection joins only `user:{id}`; the server pushes `NotificationReceived` and `MatchConfirmed`.

Rules: ELO starts at 1000, K = 32 below 2100 and 16 from 2100. Tiers come from the `RankThresholds` table (D2). Founding Members: every waitlist email that registers, plus the first N accounts to verify (N from settings); numbers are sequential and unique. Referral codes convert when the referred account becomes verified. Rewards stay "Pending" (no credits in Phase 2).

## Turning on phone verification (after Termii approves the sender ID)

1. In Termii, confirm the sender ID is approved and the DND route is active on the account.
2. On the server config set `Termii:SenderId` to the approved ID (the other Termii keys are already there), then `Features:PhoneVerification` to `true`.
3. In the Termii dashboard set the delivery webhook to `https://api.kultvibe.com/api/webhooks/termii`.
4. Recycle the app. From then on new accounts count as verified (Founding number, referral conversion) only after both email and phone are verified.

## Creating the first admin

1. Open accounts, register your own account and verify the email.
2. Call `POST /api/admin/bootstrap` with the Phase 1 Basic credentials (`Admin:Username` / `Admin:Password`) and body `{ "email": "<your email>" }`.
3. Sign in again; your token now carries the Admin role. From then on Basic auth is refused on admin endpoints and bootstrap cannot run again.

## Local development

`appsettings.Development.example.json` turns accounts on and writes OTP codes to the API log (`Email:DevelopmentLogSender`, Development only). Put `Jwt:Secret` in user-secrets.
