# Naravel.Encryption

[![NuGet](https://img.shields.io/nuget/v/Naravel.Encryption)](https://www.nuget.org/packages/Naravel.Encryption)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)

A small `Encrypt`/`Decrypt` facade over ASP.NET Core Data Protection; it adds no cryptography.

## Install

| Package | Needs | Providers |
|---|---|---|
| `Naravel.Encryption` | .NET 10; ASP.NET Core Data Protection | Optional `Naravel.Queue.Encryption` for encrypted queue-job payloads |

## Quick start

There is no Naravel JSON configuration section. `AddNaravelEncryption` registers Data Protection if the application has not already registered it:

```csharp
using Naravel.Encryption;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddNaravelEncryption();
var app = builder.Build();
app.MapPost("/seal", (string text, IEncrypter encrypter) =>
    new { token = encrypter.Encrypt(text) });
app.MapGet("/open/{token}", (string token, IEncrypter encrypter) =>
    encrypter.TryDecrypt(token, out var text) ? Results.Ok(new { text }) : Results.BadRequest());
app.Run();
```

Posting `hello` returns URL-safe protected text; opening that token returns `hello`, while invalid text returns `400`. These calls are tested by `The_quickstart_seals_a_text_into_url_safe_text_and_opens_it_and_a_garbage_token_is_not_an_exception` in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Encryption.Tests/DocsExampleTests.cs).
The HTTP endpoint wrappers are illustrative; the test calls the same encryption and `TryDecrypt` operations directly.

## Key ring and values

- Data Protection owns key creation, rotation, persistence, and cryptographic operations; this package adds no cipher or key-management format.
- A reader must use the same key ring and application name as the writer. Configure a shared persistent key ring before deploying producer and worker applications.
- Protect persisted key material at rest. Do not delete keys while protected values may still be read.
- `Encrypt(string)` returns URL-safe text. Typed `Encrypt<T>` and `Decrypt<T>` serialize with `System.Text.Json`.
- Source-generated `JsonTypeInfo<T>` overloads avoid reflection-based JSON metadata when trimming or Native AOT analyzers are enabled.
- `ForPurpose(name)` separates values written for different purposes; use fixed purpose names, not user input.
- The default purpose is `Naravel.Encryption.v1`; purpose-specific encrypters cannot read each other's values.
- Data Protection creates keys periodically and retains old keys for decryption; deleting the key ring makes existing values unreadable.
- Data Protection's default key rotation is about every 90 days; a key ring must retain earlier keys for old values to remain readable.
- A shared key ring can be persisted through an installed Data Protection provider, such as a shared directory, database, Redis, or blob provider.
- Set the same fixed application name in every process that shares protected values.
- Some hosts persist Data Protection keys unencrypted by default; protect the shared key ring at rest.
- This package does not register an encryption middleware or a separate key store; Data Protection remains the key-management boundary.
- `TryDecrypt` is available for strings. For typed values, handle `DecryptException` when a token may be invalid.

## Encrypted queue jobs

`Naravel.Queue.Encryption` is an optional adapter. Only jobs implementing `IShouldBeEncrypted` are encrypted; unmarked jobs keep the existing payload format.
The adapter uses a distinct Data Protection purpose for queue payloads, separate from `IEncrypter.ForPurpose`.
Job types still come from the queue's explicit alias registry; decrypted payload data does not select a CLR type.
Register the adapter in every application that dispatches marked jobs and every worker that handles them.
Producer and worker must share the same Data Protection key ring and application name or decryption fails through the queue's failed-job path.

## Tasks

### How do I encrypt a typed value without reflection-based JSON?

```csharp
[JsonSerializable(typeof(CardInfo))]
public partial class AppJson : JsonSerializerContext;
var token = encrypter.Encrypt(new CardInfo("Ada", 4242), AppJson.Default.CardInfo);
var card = encrypter.Decrypt(token, AppJson.Default.CardInfo);
```

`The_reflection_form_and_the_source_generated_form_read_each_others_tokens` verifies the `JsonTypeInfo<T>` overloads.

### How do I isolate a token for one purpose?

```csharp
var token = encrypter.ForPurpose("invites").Encrypt("ada@example.com");
var email = encrypter.ForPurpose("invites").Decrypt(token);
```

Another purpose cannot open the token; `Invite_token_round_trips_and_purposes_are_isolated` verifies this.

### How do I test without persisting keys?

```csharp
var keys = new EphemeralDataProtectionProvider();
services.AddSingleton<IDataProtectionProvider>(keys);
services.AddNaravelEncryption();
```

`A_reader_that_shares_the_key_ring_agrees` uses this real in-memory Data Protection provider.

## Testing

There is no `EncryptionFake`. Use `EphemeralDataProtectionProvider` from ASP.NET Core Data Protection for deterministic in-memory keys; use a shared provider when checking that separate readers can decrypt the same token.

## Limits and errors

- Every reader must share the same Data Protection key ring and application name. Persist and protect the key ring before deploying; ephemeral or per-instance keys do not provide cross-instance persistence.
- An unreadable token throws `DecryptException`: `The value could not be decrypted. First check that every application and instance that reads it shares the same Data Protection key ring and application name; then check that it is not malformed or tampered with and was written under the same purpose.`
- `TryDecrypt` returns `false` and sets the output to `null` for an unreadable token. A token that opens but does not contain JSON for the requested type throws `DecryptException`: `The value was decrypted but is not valid for the requested type.`
- Typed overloads without `JsonTypeInfo<T>` use reflection-based JSON metadata and carry trimming and Native AOT warnings.
- `DecryptException` does not include the token or plaintext. A missing key ring or application-name mismatch should be checked before treating the token as malformed.

The fixed messages are asserted in [DocsExampleTests.cs](https://github.com/km-arc/Naravel/blob/main/tests/Naravel.Encryption.Tests/DocsExampleTests.cs); the facade and exception handling are in [Encrypter.cs](https://github.com/km-arc/Naravel/blob/main/src/Naravel.Encryption/Encrypter.cs).

## Related packages

- [Naravel.Queue.Encryption](https://github.com/km-arc/Naravel/blob/main/docs/nuget/Naravel.Queue.Encryption.md)
- [Encryption guide](https://github.com/km-arc/Naravel/blob/main/docs/en/encryption.md)
