# Partner Integration Platform

A config-driven partner onboarding platform: partner auth, rate limits, and
contract (field) mappings live as data in a control-plane API. Azure API
Management enforces those rules at the gateway, provisioned automatically
from that data — instead of writing custom integration code per partner.

## Why

Partner integrations tend to accumulate one-off adapter code per partner —
a bespoke auth check here, a hardcoded rate limit there, a hand-rolled
field-mapping function for each backend's quirks. This project is an
exploration of pushing all of that into configuration instead: a partner
is a row of data, not a class.

## Architecture

Two independent halves that meet at one integration point.

```
                     ┌──────────────────────────────┐
   You configure     │      Control plane           │
   a partner ─────►  │  (.NET Minimal API +         │
                     │   Dapper + SQL Server)       │
                     │                              │
                     │  Partners, ContractMappings  │
                     │  FieldMappings tables        │
                     └────────────┬─────────────────┘
                                  │  on activation
                                  ▼
                     ┌─────────────────────────────┐
                     │   Azure Resource Manager    │
                     │   SDK provisions:           │
                     │   - APIM Product            │
                     │   - Rate-limit policy XML   │
                     │     (generated from the     │
                     │      partner's stored       │
                     │      RateLimit values)      │
                     └────────────┬────────────────┘
                                  │
                                  ▼
                     ┌───────────────────────────┐
   Partner's real    │   Azure API Management    │
   HTTP requests ───►│   (the enforcement plane) │◄── enforces rate limits,
                     │                           │    will enforce auth,
                     │                           │    will reshape requests
                     └───────────────────────────┘
```

**Control plane** — the source of truth. A Minimal API backed by SQL Server
(via Dapper, not an ORM) that stores what a partner needs: how they
authenticate, how fast they can call, and how their data shape differs
from the canonical contract.

**Enforcement plane** — Azure API Management. Nothing about a specific
partner is hardcoded here; Products, Subscriptions, and policy XML are
generated from control-plane data via the `Azure.ResourceManager.ApiManagement`
SDK, the same way a human would configure it by hand in the portal — just
driven by code instead.

## Domain model

```
PartnerConfig
├── AuthConfig        (1:1 — auth type, header/issuer, Key Vault secret NAME only)
├── RateLimit          (1:1 — calls per window, renewal period in seconds)
└── ContractMapping[]  (1:many — one entry per canonical API operation)
      └── FieldMapping[]  (1:many, split into Request/Response — source field,
                            target field, transform kind + args)
```

Design choices worth noting:

- **Auth secrets are never stored directly.** `AuthConfig.KeyVaultSecretName`
  holds a *pointer* to a secret in Azure Key Vault, never the secret value
  itself — so a logged or leaked `PartnerConfig` never leaks a credential.
- **1:1 relationships flatten into columns; 1:many relationships get their
  own table.** `AuthConfig` and `RateLimit` are separate C# classes but
  live as columns on the `Partners` table, since every partner has
  exactly one of each. `ContractMappings` and `FieldMappings` are genuine
  child tables with a `PartnerId`/`ContractMappingId` foreign key, since
  those counts vary per partner.
- **Enums are stored as their string name in SQL** (`"Hmac"`, not `0`), so a
  later reordering of the enum in code can't silently corrupt existing rows.

## What's implemented

| Endpoint | What it does |
|---|---|
| `POST /partners` | Create a partner (flat fields — name, code, backend URL, auth, rate limit) |
| `GET /partners/{code}` | Fetch a partner's flat config (multi-mapped from one row) |
| `POST /partners/{code}/contract-mappings` | Insert contract + field mappings, transactionally |
| `GET /partners/{code}/full` | Fetch a partner including all contract/field mappings, reassembled |

Plus a working, code-driven Azure integration: given a `PartnerConfig`,
the platform authenticates to Azure (`DefaultAzureCredential`), creates or
updates an APIM Product keyed on the partner's code, and pushes a
rate-limit policy generated from that partner's actual `RateLimit` values —
verified end-to-end with real HTTP requests returning `429` once the
limit is hit.

## What's not implemented yet

Being upfront about the gaps, since a demo is more credible with a named
"not yet" than a silent one:

- **Auth enforcement.** `AuthConfig` records *which* auth type a partner
  uses and *where* their secret lives, but nothing in APIM actually
  verifies a signature or validates a token yet. Real HMAC verification
  needs the policy to fetch the secret from Key Vault and recompute the
  signature inline — meaningfully harder than the rate-limit policy, and
  intentionally scoped as a follow-up.
- **Contract mapping execution.** `FieldMapping` rows describe *how* a
  canonical request should be reshaped for a partner, but nothing yet
  generates the APIM `set-body` transform (Liquid template) from those
  rows. Right now the rules are stored but not executed.
- **Governance/activation gate.** The intended flow is that a partner
  can't be provisioned into APIM until their config passes a completeness
  check (`IsReadyToActivate()`-style validation). Not yet wired in —
  provisioning currently runs directly.
- **Update/deactivate endpoints**, and a second test partner to prove the
  system generalizes beyond the one it was built against.

## Stack

- .NET 8, ASP.NET Core Minimal APIs
- Dapper + SQL Server (raw SQL, no EF Core — deliberate, for the SQL practice)
- Azure API Management (Developer tier)
- `Azure.ResourceManager.ApiManagement` + `Azure.Identity` for provisioning
- Azure Key Vault (planned — secret *names* are modeled today, actual
  Key Vault integration is part of the auth-enforcement work above)

## Running locally

1. Create the database and run the schema (see `/sql`).
2. Set `ConnectionStrings:DefaultConnection` in `appsettings.json`.
3. `az login` (the provisioning code uses your own CLI session via
   `DefaultAzureCredential` — no secrets checked into config).
4. Update the subscription ID / resource group / APIM service name in
   the provisioning code to point at your own APIM instance.
5. `dotnet run` from `PartnerPlatform.Api`.

## A note on how this was built

Built as a hands-on learning project, deliberately slowly — working
through each design decision (why a field is typed the way it is, why a
relationship becomes a foreign key vs. a flattened column, why a
connection factory should be transient not singleton) before writing the
code for it, rather than generating it wholesale. The APIM side in
particular was learned by doing: creating a Developer-tier instance,
hand-writing policy XML in the portal, and only automating it once the
manual version worked and was understood.
