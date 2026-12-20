# Naravel.Filesystem

[![NuGet](https://img.shields.io/nuget/v/Naravel.Filesystem.svg?label=nuget)](https://www.nuget.org/packages/Naravel.Filesystem)
[![Downloads](https://img.shields.io/nuget/dt/Naravel.Filesystem.svg)](https://www.nuget.org/packages/Naravel.Filesystem)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](https://github.com/km-arc/Naravel/blob/main/LICENSE)

Named asynchronous storage disks for local files and Amazon S3 or S3-compatible storage.

| Package | Needs | Providers |
|---|---|---|
| `dotnet add package Naravel.Filesystem` | `Naravel.Foundation`; S3 support uses the included `AWSSDK.S3` dependency | `local`, `s3` |

## Quick start

`appsettings.json`:

```json
{
  "Filesystem": {
    "Default": "local",
    "Stores": {
      "local": { "Driver": "local", "Root": "wwwroot/uploads", "BaseUrl": "/storage" }
    }
  }
}
```

`Program.cs`:

```csharp
using Naravel.Filesystem;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelFilesystem(builder.Configuration);
var app = builder.Build();

app.MapPost("/uploads", async (HttpRequest request, IStorageDriver storage, CancellationToken ct) =>
{
    var key = $"reports/{Guid.NewGuid():N}.bin";
    await storage.PutAsync(key, request.Body, ct);
    return Results.Ok(new { key, url = await storage.GetUrlAsync(key, cancellationToken: ct) });
});
app.Run();
```

The endpoint stores the uploaded body under the local root and returns its key and `/storage/...` URL. The docs test reads this JSON block, substitutes a unique temporary root, and verifies upload, download, URL and delete.

## Tasks

### How do I use another named disk?

Resolve a configured disk by name and copy the stream to it:

Illustrative: `storageManager`, `local`, `key`, `ct` and the named disks are application-owned; the docs test uses temporary local directories in place of S3.

```csharp
var archive = storageManager.Disk("archive");
await using var contents = await local.GetStreamAsync(key, ct);
await archive.PutAsync(key, contents, ct);
await local.DeleteAsync(key, ct);
```

The archive docs test uses a second local directory instead of contacting S3.

### How do I test a storage service?

Inject `StorageFake` from `Naravel.Filesystem.Testing` where the service expects `IStorageDriver`:

Illustrative: `AvatarService` and `png` are application-owned; the docs test runs the same service shape with `StorageFake`.

```csharp
var fake = new StorageFake();
await new AvatarService(fake).SaveAsync(7, png, ct);
fake.AssertExists("avatars/7.png");
```

The docs test verifies the fake records the bytes and supports its assertions.

### How are generated URLs escaped?

The local driver escapes each path segment while keeping `/` as the separator:

```csharp
var url = await storage.GetUrlAsync("folder/file name.txt", cancellationToken: ct);
```

The docs test expects `/files/folder/file%20name.txt`.

## Configuration

| Key | Default | Valid values |
|---|---|---|
| `Filesystem:Default` | `local` | A configured store name |
| `Filesystem:Stores:<name>:Driver` | `local` | `local`, `s3`, or a registered custom driver |
| `Filesystem:Stores:<name>:Root` | `wwwroot/uploads` for local | A local directory path |
| `Filesystem:Stores:<name>:BaseUrl` | `/storage` for local | A URL prefix |
| `Filesystem:Stores:<name>:Key`, `Secret`, `Bucket` | None | Required for `s3`; keep credentials outside committed files |
| `Filesystem:Stores:<name>:Region`, `Endpoint` | Not set; AWS uses its standard endpoint | Optional region and S3-compatible endpoint |

## Testing

`StorageFake` is an in-memory `IStorageDriver`; it does not touch disk or S3. The docs tests also exercise the local driver in temporary directories. S3-compatible requests are covered separately by service-gated tests.

## Limits and errors

- Local paths cannot leave `Root`; existing symbolic links, junctions and other reparse points below the root are rejected. The root is trusted configuration, and validation and file access are separate OS operations, so protect it from concurrent untrusted mutation.
- A traversal such as `../outside.txt` throws `UnauthorizedAccessException`: `Path '../outside.txt' resolves outside the disk's root directory and was rejected.` A reparse point throws `Path 'linked-file.txt' traverses a symbolic link or reparse point and was rejected.`
- A missing local stream throws `FileNotFoundException`: `File not found: missing.txt`. Other missing-file exception text differs by operation and driver.
- Local URLs are unsigned and do not expire; `expiration` applies to S3 presigned URLs. A local URL does not create an HTTP route or access policy.
- An S3 store needs `Key`, `Secret` and `Bucket`; a missing value throws `ArgumentNullException` when that disk is first created. Without an expiry, an S3 URL is unsigned and may not open for a private object.
- Configured disks are created on first use, so a bad driver name or missing S3 setting fails when that disk is requested, not when the host starts. With no custom S3 endpoint, the driver uses AWS's standard endpoint.
- For a custom S3-compatible endpoint, `Endpoint` selects the service URL and `Region` supplies its signing region.

## Related packages

- [`Naravel.Foundation`](https://www.nuget.org/packages/Naravel.Foundation) provides the named-driver manager.

See the [Filesystem guide](https://github.com/km-arc/Naravel/blob/main/docs/en/filesystem.md) and [package source](https://github.com/km-arc/Naravel/tree/main/src/Naravel.Filesystem).

Part of [Naravel](https://github.com/km-arc/Naravel). All Naravel packages share one version.
