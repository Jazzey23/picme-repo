# GEMINI.md — Picme AI Assistant Context

> **Maintenance Rule:** Update `GEMINI.md` and `ARCHITECTURE.md` whenever the EF Core schema, Minimal API endpoints, storage layout, or quota rules change.

## Project Purpose
**Picme** is a **100% local, privacy-first Google Drive-inspired Post-Outing Photo Workspace with Selfie-Matched Export and Per-User Storage Quotas**.
- Registered users create shared outing albums and manage owned/invited albums from `/albums`.
- Friends join via shared invite links (`/album/{slug}?t={accessToken}`) in Guest Mode (zero registration) or signed in.
- Anyone in an album can scan a selfie (processed statelessly in RAM, never persisted) to filter photos they appear in and download a full-resolution ZIP archive.

## Tech Stack & Environment
- **Framework:** .NET 10 (`net10.0`), Blazor Web App (`InteractiveServer`) + ASP.NET Core Minimal APIs.
- **SDK Path:** `~/.dotnet/dotnet` (ensure `DOTNET_ROOT=$HOME/.dotnet` and `$HOME/.dotnet` is on `PATH`). Local `dotnet-ef` `10.0.15` tool is configured via `dotnet-tools.json`.
- **Styling:** Tailwind CSS v3.4.17 (`Styles/app.css` -> `wwwroot/css/app.css`) with self-hosted `@fontsource-variable/inter` (`wwwroot/fonts/`). Compiled via `npm run build:css` and MSBuild `BuildTailwind` target before `Build`.
- **Auth:** ASP.NET Core Identity `10.0.15` + SQLite (`App_Data/app.db`) cookie auth (`Login.razor` and `Register.razor` are **static SSR** — never add `@rendermode` to them).
- **Face AI:** `FaceAiSharp.Bundle` `0.6.38` + `Microsoft.ML.OnnxRuntime` `1.26.0` + `System.Numerics.Tensors.TensorPrimitives.CosineSimilarity`.
- **Database:** EF Core Sqlite/Design `10.0.15` (`App_Data/app.db`, migrations in `Data/Migrations/`).
- **PIN Unlock:** Optional 4-digit album PIN proofs (`IDataProtector("Picme.AlbumUnlock")`) are stored per browser session in `sessionStorage` (`picme_unlock_{albumId}`) and passed on media/API requests via `?u=` or `X-Album-Unlock` for non-members.

## Critical Rules (DO NOT VIOLATE)
1. **NEVER directly reference `SixLabors.ImageSharp` in `Picme.csproj`!** Use `SixLabors.ImageSharp` strictly transitively via `FaceAiSharp.Bundle` to avoid ImageSharp 3.2+ build-time license prompts/errors.
2. **NEVER transfer binary files or images over Blazor Server SignalR!** All uploads, media reads, selfie matching, and ZIP exports go through browser `fetch` / hidden `<form>` POSTs to ASP.NET Core Minimal APIs (`wwwroot/js/driveInterop.js`).
3. **Zero-RAM Streaming ZIP Exports:** `POST /api/albums/{albumId}/export-zip` streams full-res files directly from `LocalStorageService` into `ZipArchive` bound to `HttpContext.Response.Body` using `CompressionLevel.NoCompression` (disables response buffering and enables `AllowSynchronousIO` per-request).
4. **Stateless Selfie Matching:** `POST /api/albums/{albumId}/match-selfie` processes the uploaded/webcam selfie in a `MemoryStream` (zeroed in `finally`) and immediately discards it without writing to disk, database, or logs.
5. **Interactive Components & `DbContext`:** Never inject scoped `AppDbContext` across a long-lived Blazor Server SignalR circuit. Always inject `IDbContextFactory<AppDbContext>` in interactive components and create short-lived contexts per operation.
6. **Antiforgery:** Keep antiforgery enabled globally (`UseAntiforgery()`). Only disable antiforgery (`.DisableAntiforgery()`) on the JS `fetch`/form Minimal APIs (`/api/albums/{id}/photos`, `/api/albums/{id}/match-selfie`, `/api/albums/{id}/export-zip`).
7. **Tailwind Class Safety:** Never concatenate Tailwind class fragments dynamically; always emit complete utility strings in `.razor`/`.cs`/`.js` files so Tailwind JIT detects them.
8. **Git Hygiene:** `.gitignore` must exclude `bin/`, `obj/`, `node_modules/`, `App_Data/`, `*.db`, `*.db-shm`, `*.db-wal`. Commit `wwwroot/css/app.css`.

## Per-User Storage Quota Rule
- Every registered `ApplicationUser` has `StorageLimitBytes = 2_147_483_648` (2.0 GB).
- **Authenticated uploader:** `QuotaChargedUserId = currentUserId` (consumes the uploader's own 2 GB quota, whether uploading to their own album or someone else's).
- **Guest uploader (unauthenticated):** `QuotaChargedUserId = album.OwnerUserId` (consumes the album creator's quota).
- Reservations are atomic via `ExecuteUpdateAsync` (`StorageUsedBytes + bytes <= StorageLimitBytes`). Deletes and expired-album cleanup refund `FileSizeBytes` to `QuotaChargedUserId`.

## Quick Commands
- Build CSS: `npm run build:css`
- Build App: `~/.dotnet/dotnet build`
- Run App: `~/.dotnet/dotnet run --urls http://localhost:5080`
- EF Migrations: `~/.dotnet/dotnet dotnet-ef migrations add <Name> -o Data/Migrations`

See `ARCHITECTURE.md` for full schema, folder layout, endpoints, and UI design tokens.
