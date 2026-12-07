# ARCHITECTURE.md — Picme Technical Architecture

> **Maintenance Rule:** Keep this file and `GEMINI.md` synchronized whenever database entities, Minimal API routes, storage directory structure, Tailwind tokens, or quota rules are modified.

## 1. Overview & Product Paradigm
**Picme** is a 100% local Google Drive-inspired Post-Outing Photo Workspace built with **.NET 10 (`net10.0`)**, **Blazor Web App (`InteractiveServer`)**, **Tailwind CSS v3.4.17**, **ASP.NET Core Identity `10.0.15`**, **EF Core + SQLite `10.0.15`**, **FaceAiSharp.Bundle `0.6.38`**, and **Microsoft.ML.OnnxRuntime `1.26.0`**.

### Google Drive Material 3 Light Palette
| Token | Hex | Tailwind Usage |
|---|---|---|
| Workspace Canvas | `#F8FAFD` | `bg-[#F8FAFD]` |
| Elevated Surface | `#FFFFFF` | `bg-white` |
| Secondary Container / Search | `#EDF2FA` | `bg-[#EDF2FA]` |
| Primary Brand Accent | `#1A73E8` (hover `#1557B0`) | `bg-[#1A73E8] hover:bg-[#1557B0] text-white` |
| Active / Selected Tint | `#E8F0FE` | `bg-[#E8F0FE] text-[#1A73E8]` |
| Primary Text | `#1F1F1F` | `text-[#1F1F1F]` |
| Secondary Metadata Text | `#5F6368` | `text-[#5F6368]` |
| Borders & Dividers | `#E0E3E7` | `border-[#E0E3E7]` |
| Status Success | `#1E8E3E` | `text-[#1E8E3E]` |
| Status Warning | `#F9AB00` | `text-[#F9AB00]` |

### Typography & Shadows
- **Font:** Self-hosted `Inter Variable` (`wwwroot/fonts/`), configured in `Styles/app.css` and `tailwind.config.js`.
- **Elevations:** Float `0 1px 3px rgba(0,0,0,0.08)` (`shadow-float`), Modal `0 8px 24px rgba(0,0,0,0.16)` (`shadow-modal`).

---

## 2. Folder & File Structure
```text
picme-repo/
├── GEMINI.md
├── ARCHITECTURE.md
├── Picme.csproj                  # net10.0, BuildTailwind MSBuild target, NO direct ImageSharp ref
├── dotnet-tools.json             # Local dotnet-ef 10.0.15 manifest
├── package.json                  # tailwindcss@3.4.17, @fontsource-variable/inter@5.3.0
├── tailwind.config.js
├── Styles/app.css                # Tailwind entry + @font-face
├── Program.cs                    # Kestrel 100MB limits, Identity, EF Factory, Workers, Minimal APIs
├── Data/
│   ├── AppDbContext.cs
│   ├── Entities.cs               # ApplicationUser, Album, AlbumMember, Photo, PhotoFace, MemberRole
│   └── Migrations/               # EF Core InitialCreate migration
├── Services/
│   ├── IStorageService.cs
│   ├── LocalStorageService.cs    # Path-traversal safe local file store under App_Data/
│   ├── ImageFallbackConverter.cs # Fallback converter transcoding unsupported images to generic JPEG
│   ├── QuotaService.cs           # Atomic SQLite ExecuteUpdateAsync quota reserve/release
│   ├── AlbumService.cs           # Slug/token/PIN generation & album queries
│   ├── AlbumAccessService.cs     # Token, membership, and DataProtection PIN-unlock authorization
│   ├── FaceRecognitionService.cs # Lazy FaceAiSharp SCRFD + ArcFace ONNX inference
│   ├── FaceIndexingQueue.cs      # Unbounded Channel<Guid>
│   ├── FaceIndexingWorker.cs     # BackgroundService indexing PhotoFaces
│   └── AlbumCleanupWorker.cs     # Hourly cleanup of expired albums + quota refund
├── Endpoints/
│   ├── AccountEndpoints.cs       # POST /account/logout, GET /join
│   ├── AlbumEndpoints.cs         # /api/albums CRUD & unlock
│   └── PhotoEndpoints.cs         # Upload, thumb/full streaming, delete, selfie match, ZIP export
├── Components/
│   ├── App.razor
│   ├── Routes.razor
│   ├── _Imports.razor
│   ├── Layout/
│   │   ├── MainLayout.razor
│   │   ├── ReconnectModal.razor  # + .razor.css, .razor.js
│   │   └── RedirectToLogin.razor
│   ├── Pages/
│   │   ├── Home.razor            # / (Static SSR)
│   │   ├── Error.razor
│   │   ├── NotFound.razor
│   │   ├── Account/
│   │   │   ├── Login.razor       # /account/login (Static SSR)
│   │   │   └── Register.razor    # /account/register (Static SSR)
│   │   ├── AlbumsDashboard.razor # /albums ([Authorize], InteractiveServer)
│   │   └── AlbumWorkspace.razor  # /album/{Slug}?t=... (InteractiveServer)
│   └── Shared/
│       ├── PicmeLogo.razor
│       ├── StorageMeter.razor
│       ├── NewAlbumModal.razor
│       ├── PinGateModal.razor
│       ├── PhotoCard.razor
│       ├── LightboxModal.razor
│       ├── SelfieMatchModal.razor
│       ├── UploadTray.razor
│       └── Toast.razor
└── wwwroot/
    ├── css/app.css               # Compiled Tailwind output (committed)
    ├── fonts/                    # Inter variable woff2 (latin + latin-ext)
    ├── img/figma/                # Downloaded Figma assets (hash-named SVGs & PNGs)
    └── js/driveInterop.js        # Drag-drop, batched fetch upload, webcam, ZIP form POST, keys
```

### Runtime Data Directories (gitignored under `App_Data/`)
- `App_Data/app.db` — SQLite database (plus `-shm`, `-wal`).
- `App_Data/keys/` — ASP.NET Core DataProtection key ring (for PIN unlock proofs & cookies).
- `App_Data/storage/users/{chargedUserId}/{albumId}/{photoId}{ext}` — Full-resolution originals.
- `App_Data/thumbs/{albumId}/{photoId}.jpg` — 600px JPEG thumbnails (quality 80, auto-oriented).

### Quick Run Command
```bash
~/.dotnet/dotnet run --urls http://localhost:5080
```

---

## 3. Database Schema (EF Core + SQLite)
1. **`ApplicationUser : IdentityUser`**
   - `DisplayName` (`string`)
   - `StorageLimitBytes` (`long`, default `2_147_483_648` = 2.0 GB)
   - `StorageUsedBytes` (`long`, default `0`)
2. **`Album`**
   - `Id` (`Guid`, PK), `OwnerUserId` (`string`, FK -> `ApplicationUser`)
   - `Title` (`string`), `Slug` (`string`, unique index), `AccessToken` (`string`, Base64Url 24 random bytes)
   - `PinHash` (`string?`, `PasswordHasher<Album>`)
   - `CreatedAt` (`DateTime`), `ExpiresAt` (`DateTime`, default `CreatedAt.AddDays(30)`)
3. **`AlbumMember`**
   - `Id` (`Guid`, PK), `AlbumId` (`Guid`, FK), `UserId` (`string`, FK -> `ApplicationUser`)
   - `Role` (`MemberRole`: `Owner` | `Contributor`, stored as string)
   - `JoinedAt` (`DateTime`)
   - Unique index on `(AlbumId, UserId)`
4. **`Photo`**
   - `Id` (`Guid`, PK), `AlbumId` (`Guid`, FK)
   - `UploaderUserId` (`string?`, FK -> `ApplicationUser`), `UploaderGuestId` (`string?`), `UploaderName` (`string`)
   - `QuotaChargedUserId` (`string`, FK -> `ApplicationUser`, required)
   - `StorageKey` (`string`), `ThumbnailKey` (`string`)
   - `OriginalFileName` (`string`), `ContentType` (`string`), `FileSizeBytes` (`long`)
   - `IsProcessed` (`bool`), `FaceCount` (`int`), `UploadedAt` (`DateTime`)
5. **`PhotoFace`**
   - `Id` (`Guid`, PK), `PhotoId` (`Guid`, FK), `AlbumId` (`Guid`, indexed)
   - `EmbeddingBytes` (`byte[]`, 512 floats = 2048 bytes via `MemoryMarshal.AsBytes`)
   - `Confidence` (`float`)

---

## 4. Storage Quota & Access Control Rules
### Quota Enforcement
- **Authenticated User Upload:** Charges `HttpContext.User` (`UploaderUserId = QuotaChargedUserId = userId`). Also auto-adds `AlbumMember(Contributor)` if not already a member.
- **Guest Upload:** Charges `album.OwnerUserId` (`UploaderUserId = null`, `UploaderGuestId = guestId`, `QuotaChargedUserId = album.OwnerUserId`).
- **Atomic Reservation:**
  ```csharp
  db.Users
    .Where(u => u.Id == userId && u.StorageUsedBytes + bytes <= u.StorageLimitBytes)
    .ExecuteUpdateAsync(s => s.SetProperty(u => u.StorageUsedBytes, u => u.StorageUsedBytes + bytes));
  ```
  Returns HTTP `413 Payload Too Large` (`{ error: "quota_exceeded", message }`) if 0 rows updated.
- **Upload Limits:** Kestrel `MaxRequestBodySize = 104_857_600` (100 MB) and `FormOptions.MultipartBodyLengthLimit = 104_857_600`. Native formats (validated via `Image.DetectFormatAsync`): JPEG, PNG, WebP. Unsupported image formats fall back to generic JPEG conversion (server-side via `ImageFallbackConverter.TryConvertToJpegAsync` for ImageSharp-decodable formats like BMP, GIF, TIFF, TGA, PBM, QOI, plus Sony `.arw` RAW files via embedded JPEG preview extraction; client-side canvas fallback via `convertFileToJpegFallback` on HTTP `415` for browser-decodable formats like AVIF, SVG, ICO, HEIC). Non-image or undecodable files return `415 Unsupported Media Type`.

### Album Authorization (`AlbumAccessService`)
1. Check `album.ExpiresAt > DateTime.UtcNow` (otherwise `410 Gone`).
2. Access granted if:
   - Request carries valid token (`X-Album-Token` header or `?t=` query) verified with `CryptographicOperations.FixedTimeEquals`, **OR**
   - Authenticated user is an `AlbumMember` of the album.
3. If `album.PinHash` is set and requester is not an `AlbumMember`, also require valid unlock proof (`X-Album-Unlock` header or `?u=` query) unprotected via `IDataProtector("Picme.AlbumUnlock")`. Unlock proofs are cached per browser session in `sessionStorage` (`picme_unlock_{albumId}`) and appended as `?u=` on thumbnail/full-resolution media URLs.

---

## 5. Minimal API Endpoints
- `POST /account/logout` — Signs out Identity cookie and redirects to `/` (antiforgery protected).
- `GET /join?invite={url}` — Parses `/album/{slug}?t={token}` from pasted URL and redirects.
- `GET /api/albums` (Auth) — Lists owned and shared albums.
- `POST /api/albums` (Auth) — Creates album + `AlbumMember(Owner)` (`title`, optional 4-digit `pin`).
- `DELETE /api/albums/{id}` (Auth, Owner) — Deletes files, DB rows, and refunds quotas.
- `POST /api/albums/{id}/unlock` — Verifies 4-digit PIN and returns `{ unlock }`.
- `POST /api/albums/{albumId}/photos` — Batched multipart upload (3 concurrent fetches from JS, 1 file per request), quota reservation, 600px thumbnail creation, and background face-indexing enqueue.
- `GET /api/photos/{photoId}/thumb` — Streams 600px JPEG thumbnail (`Results.File` with range support).
- `GET /api/photos/{photoId}/full` — Streams full-resolution original (`?download=1` sets `Content-Disposition: attachment`).
- `DELETE /api/photos/{photoId}` — Deletes photo (owner or authenticated uploader) and refunds quota.
- `POST /api/albums/{albumId}/match-selfie` — Stateless RAM-only selfie embedding + `TensorPrimitives.CosineSimilarity` (>= 0.36 returned, >= 0.43 pre-selected in UI).
- `POST /api/albums/{albumId}/export-zip` — Zero-RAM streaming `ZipArchive` (`CompressionLevel.NoCompression`) directly to `Response.Body`.
