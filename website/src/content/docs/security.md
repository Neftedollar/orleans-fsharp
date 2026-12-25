---
title: "Security"
description: "Guide to securing Orleans.FSharp deployments."
---

# Security

**Guide to securing Orleans.FSharp deployments.**

## What you'll learn

- How to configure TLS and mTLS for silo communication
- How to use call filters for authorization
- How to propagate security context with RequestCtx
- How to manage connection strings and secrets safely

---

## TLS Encryption

Orleans silo-to-silo and client-to-silo communication can be encrypted with TLS. Requires the `Microsoft.Orleans.Connections.Security` NuGet package on every silo and client.

### Silo TLS

```fsharp
open Orleans.FSharp.Runtime

// By certificate subject name (from the certificate store)
let config = siloConfig {
    addRedisClustering redisConn
    useTls "CN=orleans.example.com"
}

// By certificate instance
let cert = new X509Certificate2("silo-cert.pfx", certPassword)

let config = siloConfig {
    addRedisClustering redisConn
    useTlsWithCertificate cert
}
```

### Client TLS

```fsharp
let config = clientConfig {
    useStaticClustering [ "10.0.0.1:30000" ]
    useTls "CN=orleans.example.com"
}
```

### What the certificates need

- **A trusted chain and a private key.** Self-signed or expired certificates are refused.
- **The right store,** when looked up by subject: the current user's personal store, then the local machine's where the platform has one (Linux does not).
- **One common DNS name.** Each side only accepts a peer whose certificate carries the DNS name of its own certificate (the first DNS entry of the subject alternative name; wildcards work). Silos and clients can hold different certificates, issued for the same name.

When the names have to differ, leave the TLS keyword out and name the expected peer with the native call:

```fsharp
open Orleans.Hosting

builder.UseOrleansClient(fun client ->
    ClientConfig.applyToBuilder config client

    client.UseTls(clientCert, fun options ->
        options.OnAuthenticateAsClient <- fun _ handshake -> handshake.TargetHost <- "silo.example.com")
    |> ignore)
|> ignore
```

---

## Mutual TLS (mTLS)

With mutual TLS both sides present a certificate. Orleans asks for one on every connection by default, so `useTls` already refuses a client without a certificate; `useMutualTls` applies the same configuration and states the intent.

### Silo mTLS

```fsharp
let config = siloConfig {
    addRedisClustering redisConn
    useMutualTls "CN=orleans.example.com"
}

// Or with a certificate instance
let config = siloConfig {
    addRedisClustering redisConn
    useMutualTlsWithCertificate cert
}
```

### Client mTLS

```fsharp
let config = clientConfig {
    useStaticClustering [ "10.0.0.1:30000" ]
    useMutualTls "CN=orleans.example.com"
}
```

### Production guidelines

- Always use valid certificates from a trusted certificate authority in production.
- Never disable certificate validation in production environments.
- Rotate certificates before they expire.
- Use separate certificates for silos and clients in mTLS deployments, issued for the same DNS name.
- Store certificate passwords in a secrets manager (Azure Key Vault, AWS Secrets Manager, HashiCorp Vault).

---

## Call Filters

Call filters intercept grain calls for authorization, logging, rate limiting, and more.

### Incoming filter for authorization

```fsharp
open Orleans.FSharp

let authFilter =
    Filter.incoming (fun ctx ->
        task {
            let principal = RequestCtx.get<string> "Principal"
            match principal with
            | Some user ->
                // Check authorization
                let methodName = FilterContext.methodName ctx
                if isAuthorized user methodName then
                    do! ctx.Invoke()
                else
                    raise (UnauthorizedAccessException $"User {user} not authorized for {methodName}")
            | None ->
                raise (UnauthorizedAccessException "No principal in request context")
        })

let config = siloConfig {
    useLocalhostClustering
    addIncomingFilter authFilter
}
```

### Outgoing filter for context propagation

```fsharp
let propagateContextFilter =
    Filter.outgoing (fun ctx ->
        task {
            // Ensure the principal is propagated to downstream grain calls
            let principal = RequestCtx.get<string> "Principal"
            match principal with
            | Some _ -> do! ctx.Invoke()
            | None ->
                // Set a default principal for internal calls
                RequestCtx.set "Principal" (box "system")
                do! ctx.Invoke()
        })
```

### Before/after pattern

Use `Filter.incomingWithAround` for timing, metrics, or audit logging:

```fsharp
let auditFilter =
    Filter.incomingWithAround
        (fun ctx ->
            task {
                let method = FilterContext.methodName ctx
                let interfaceType = FilterContext.interfaceType ctx
                Log.logInfo logger "Grain call started: {Interface}.{Method}"
                    [| box interfaceType.Name; box method |]
            })
        (fun ctx ->
            task {
                let method = FilterContext.methodName ctx
                Log.logInfo logger "Grain call completed: {Method}" [| box method |]
            })
```

### FilterContext helpers

| Function | Returns | Description |
|---|---|---|
| `FilterContext.methodName ctx` | `string` | The method name being called |
| `FilterContext.interfaceType ctx` | `Type` | The grain interface type |
| `FilterContext.grainInstance ctx` | `obj option` | The grain instance if available |

A filter sees a [functional grain](/orleans-fsharp/functional-grains/) call as an ordinary Orleans call, but
`FilterContext.methodName` reports the transport's own method rather than your operation. To
authorize per operation there, match argument 0 against `IFunctionalRequestMetadata` — see
[Functional Grain Runtime](/orleans-fsharp/functional-grains/), "Call filters over a functional grain".

---

## Request Context

`RequestCtx` propagates key-value pairs across grain calls automatically. Values set on the caller side are available on the callee side.

### Set and get values

```fsharp
open Orleans.FSharp

// On the caller side
RequestCtx.set "UserId" (box "user-123")
RequestCtx.set "TenantId" (box "tenant-abc")

// On the callee side (inside a grain handler)
let userId = RequestCtx.get<string> "UserId"       // Some "user-123"
let tenantId = RequestCtx.get<string> "TenantId"   // Some "tenant-abc"
let missing = RequestCtx.get<string> "NotSet"       // None
```

### Get with default

```fsharp
let role = RequestCtx.getOrDefault<string> "Role" "anonymous"
```

### Remove values

```fsharp
RequestCtx.remove "UserId"
```

### Scoped values

Set a value for the duration of an async operation, then clean up automatically:

```fsharp
let! result =
    RequestCtx.withValue "CorrelationId" (box correlationId) (fun () ->
        task {
            // CorrelationId is available here and in all downstream grain calls
            return! doWork()
        })
// CorrelationId is automatically removed after the function completes
```

---

## Connection String Security

Never hardcode connection strings or secrets in source code.

### Use environment variables

```fsharp
let redisConn = Environment.GetEnvironmentVariable("REDIS_CONNECTION")
let azureConn = Environment.GetEnvironmentVariable("AZURE_STORAGE_CONNECTION")

let config = siloConfig {
    addRedisClustering redisConn
    addRedisStorage "Default" redisConn
}
```

### Use IConfiguration

```fsharp
let config = siloConfig {
    configureServices (fun services ->
        let sp = services.BuildServiceProvider()
        let configuration = sp.GetRequiredService<IConfiguration>()
        let connStr = configuration.GetConnectionString("Redis")
        // Use connStr for storage setup
        ())
}
```

### What to avoid

```fsharp
// DO NOT do this -- secrets will leak into version control
addRedisStorage "Default" "redis://user:password@host:6379"
addAzureBlobStorage "Default" "DefaultEndpointsProtocol=https;AccountName=..."
```

---

## Secure Principal Propagation Pattern

A common security pattern is to set the user principal at the entry point and validate it in grain call filters:

```fsharp
open System.Security.Claims
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open Orleans.FSharp

// At the API boundary (ASP.NET controller, etc.)
let handleRequest (httpContext: HttpContext) (doWork: unit -> Task<'T>) =
    task {
        let userId = httpContext.User.Identity.Name
        let roles =
            httpContext.User.Claims
            |> Seq.filter (fun claim -> claim.Type = ClaimTypes.Role)
            |> Seq.map (fun claim -> claim.Value)
            |> Seq.toArray

        RequestCtx.set "Principal" (box userId)
        RequestCtx.set "Roles" (box roles)

        // All grain calls from here will carry the principal
        let! result = doWork ()
        return result
    }

// In a grain call filter
let authFilter =
    Filter.incoming (fun ctx ->
        task {
            match RequestCtx.get<string> "Principal" with
            | Some principal ->
                let methodName = FilterContext.methodName ctx
                // Validate authorization...
                do! ctx.Invoke()
            | None ->
                invalidOp "Unauthenticated grain call"
        })
```

---

## Logging Security

Use structured logging (the `Log` module) with correlation IDs. Never log sensitive data like passwords, tokens, or personal information:

```fsharp
open Orleans.FSharp

// Good: structured templates with safe fields
Log.logInfo logger "User {UserId} accessed grain {GrainId}" [| box userId; box grainId |]

// Bad: logging sensitive data
// Log.logInfo logger "Auth token: {Token}" [| box authToken |]  // DO NOT DO THIS
```

Use `Log.withCorrelation` to scope a correlation ID across multiple log entries:

```fsharp
do! Log.withCorrelation requestId (fun () ->
    task {
        Log.logInfo logger "Processing request" [||]
        // ... all logs within this scope share the correlation ID
    })
```

---

## Orleans Dashboard Security

> **⚠️ Warning**: The Orleans Dashboard exposes grain state, silo metrics, and cluster
> topology **without authentication** by default. Anyone on the network who can reach
> the dashboard port can read all grain state.

### Production guidelines

1. **Do not enable the dashboard** in production unless you need it, OR
2. **Place it behind a reverse proxy** with authentication (nginx + basic auth, Cloudflare Access, etc.), OR
3. **Restrict network access** to the dashboard port using firewall rules or security groups

```fsharp
// Dashboard is opt-in — only add it when you need it
let config = siloConfig {
    addDashboard   // requires Microsoft.Orleans.Dashboard package
    // NOT recommended for production without additional access controls
}
```

---

## FSharpBinaryCodec Trust Model

`FSharpBinaryCodec` serializes F# types (DUs, records, options, lists, maps) without
requiring `[<GenerateSerializer>]` or `[<Id>]` attributes. It embeds the type's full
name in the serialized bytes so the deserializer can recover the type at runtime.

### Trust boundary

The codec assumes that **all serialized bytes come from trusted Orleans silos within
the same cluster**. It is NOT designed to deserialize untrusted input from:

- External HTTP APIs
- User-uploaded files
- Third-party message queues outside your cluster
- Any source that an attacker could control

### What the codec already refuses

When an embedded type prefix needs fallback resolution (there is no declared type or resolved
header type), the codec applies these checks **before** calling `Type.GetType`:

- **An assembly allow-list**, matched on whole dotted segments. Only `Orleans.FSharp`, `System`,
  `Microsoft.FSharp`, `FSharp.Core`, `mscorlib`, `netstandard` and `TypeShape` (and namespaces
  beneath them) pass — so `Orleans.FSharpHostile` is refused despite the shared prefix. The check
  covers a generic's arguments as well as its own qualifier, because `Type.GetType` loads every
  one of them.
- **A cap on distinct fallback-resolved type names** (512 per process), with atomic admission
  under concurrent misses. This bounds this fallback cache; a rejected name is never cached.
- **A length cap on the type name itself**, which also bounds the qualifier scan's nesting depth.

New writes also carry the runtime type in the standard Orleans field header. Orleans resolves
that header **before** invoking this codec, using its own type manifest and filtering machinery;
it does not pass through the embedded-prefix allow-list or the 512-entry fallback cache. Declared
types bypass fallback resolution too. This library registers an Orleans `ITypeFilter`, not an
`ITypeNameFilter`; these guards do not establish a pre-load allow-list for every Orleans header
or a bound on every serializer cache. Configure the host's Orleans type policy for its trust
boundary; the codec is not an untrusted-input sandbox.

Independently of fallback type resolution, the binary reader applies:

- **Outer wire-tag validation**: non-reference fields must be `LengthPrefixed`, before any
  payload bytes or reference-table entries are consumed.
- **Bounds checks on every wire-supplied length, element count, union case tag, and record or
  POCO arity**, against the bytes actually remaining and the real shape of the target type.
- **A per-operation graph-depth bound** on write and read (128 nested codec calls), plus
  reference-cycle detection on write. Both fail with a codec diagnostic before recursive values
  can exhaust the process stack; the cycle regression also runs in a timed child process.

Inner-format rejection is an `InvalidOperationException` naming the offending assembly or field,
not an `IndexOutOfRangeException` or an oversized allocation. An invalid outer tag produces
Orleans' `UnsupportedWireTypeException`.

### What it still does not defend against

The allow-list and structural bounds do not make attacker-chosen application values trustworthy.
Crafted bytes that clear every check above can still set your own grain state to values the
application never intended. Internal shared-reference identity is also not preserved inside one
opaque payload: repeated acyclic children decode as independent values. Treat the codec as
in-cluster infrastructure, not as an input parser.

### Mitigation

**At the network layer** (the one that matters): Orleans encrypts silo-to-silo communication when
TLS is configured. Ensure TLS is enabled in production:

```fsharp
let config = siloConfig {
    useTls "CN=orleans.example.com"   // encrypts all silo communication
}
```

**Do not point the codec at external input.** The F# binary format has no public
decode-with-a-known-type entry point — `FSharpBinaryFormat` is `internal` — precisely because
there is no supported way to use it as a parser for bytes from outside the cluster. Parse
untrusted input with a format designed for it (`System.Text.Json` and the `Serialization` module's
F# converters, for example), and let the codec see only what Orleans itself produced.

---

## RequestCtx Trust Model

`RequestCtx` propagates key-value pairs across grain calls using Orleans' built-in
`RequestContext` mechanism. Values flow automatically from caller to callee.

### Trust boundary

`RequestCtx` values are **only trustworthy if all grains in the cluster run trusted
code**. Any grain can read, modify, or forge `RequestCtx` values for downstream calls.

### What this means

- ✅ Safe for: correlation IDs, tracing, feature flags, non-security context
- ⚠️ Use with caution: user identity, tenant ID, role claims
- ❌ Never use for: authorization decisions without server-side validation

### Authorization pattern

If you use `RequestCtx` for security context (e.g., user principal), validate it
in an incoming grain call filter — don't trust the value in the handler alone:

```fsharp
let authFilter = Filter.incoming (fun ctx ->
    task {
        match RequestCtx.get<string> "Principal" with
        | Some principal ->
            // Validate: is this principal authorized for this method?
            let methodName = FilterContext.methodName ctx
            if not (isAuthorized principal methodName) then
                raise (UnauthorizedAccessException "Access denied")
            do! ctx.Invoke()
        | None ->
            invalidOp "Unauthenticated grain call — no principal in request context"
    })

let config = siloConfig {
    addIncomingFilter authFilter
}
```

## Next steps

- [Silo Configuration](/orleans-fsharp/silo-configuration/) -- TLS and filter configuration
- [Advanced](/orleans-fsharp/advanced/) -- transactions and more security patterns
- [API Reference](/orleans-fsharp/api-reference/) -- all public security-related APIs
