# FHIR Patient API — Azure Functions (.NET 8)

A starter FHIR R4 server built on Azure Functions (isolated worker model,
.NET 8). It stores **Patient, Observation, MedicationRequest, SupplyRequest,
and Encounter** resources, validates them with the
[Hl7.Fhir.R4](https://www.nuget.org/packages/Hl7.Fhir.R4) library, and
exposes the FHIR REST interactions `create`, `read`, and `search` — plus a
`CapabilityStatement` at `/api/metadata` and a transaction `Bundle` at
`POST /api/Bundle`, like a real FHIR server.

The resource set mirrors the Fresenius kinexus home-dialysis model:
Patient + Observation (treatment data) + MedicationRequest (remote
prescription) + SupplyRequest (supply ordering) + Encounter (home-health
visit). Huma integration is *not* built in — see "What to build next".

> **Synthetic data only.** All sample data is fictional (Synthea-style test
> patients such as "Jane Doe"). Never send real patient data / PHI to this
> API. There is no authentication yet — see "What to build next".

## Stack

| Piece | Choice |
|---|---|
| Runtime | .NET 8, Azure Functions v4, isolated worker |
| FHIR | Hl7.Fhir.R4 5.11.2 (FHIR R4, 4.0.1) |
| Storage | In-memory `IFhirStore` by default; Cosmos DB when `Cosmos:ConnectionString` is set (REST client in `Stores/CosmosRestClient.cs` — no Cosmos SDK package) |
| Tests | xUnit — 39 tests: 20 over FhirService (8 core + 12 kinexus/Bundle) + 19 for the Cosmos store (signing, query builders, document prep, HTTP layer) |

## API list

Base: `http://localhost:7071/api` (local) — all bodies are
`application/fhir+json`, all errors are an FHIR `OperationOutcome`.

| Method | Route | Description |
|---|---|---|
| POST | `/Patient` | Create Patient — `201` + `Location` |
| GET | `/Patient/{id}` | Read Patient — `404` if missing |
| GET | `/Patient?name=&birthdate=` | Search Patients |
| POST | `/Observation` | Create Observation — subject must be an existing Patient (`422` if not) |
| GET | `/Observation/{id}` | Read Observation |
| GET | `/Observation?patient=&code=` | Search Observations (LOINC code) |
| POST | `/MedicationRequest` | Create MedicationRequest — status + intent + medication + existing Patient subject required |
| GET | `/MedicationRequest/{id}` | Read MedicationRequest |
| GET | `/MedicationRequest?patient=&status=` | Search MedicationRequests |
| POST | `/SupplyRequest` | Create SupplyRequest — status + item required. NOTE: FHIR R4 SupplyRequest has no subject field, so it is not patient-linked in the model |
| GET | `/SupplyRequest/{id}` | Read SupplyRequest |
| GET | `/SupplyRequest?status=&item=` | Search SupplyRequests |
| POST | `/Encounter` | Create Encounter — status + class + existing Patient subject required |
| GET | `/Encounter/{id}` | Read Encounter |
| GET | `/Encounter?patient=&status=` | Search Encounters |
| POST | `/Bundle` | Transaction Bundle — all entries must be POSTs; atomic (a failing entry rolls back earlier entries in the bundle). Intra-bundle references use `fullUrl: urn:uuid:…` |
| GET | `/metadata` | CapabilityStatement listing all five resources |

## Project layout

```
FhirPatientApi.sln
src/FhirPatientApi/
  Program.cs                 # Functions host + DI (store, FHIR parser/serializer)
  host.json
  Functions/
    PatientFunctions.cs      # POST /api/Patient, GET /api/Patient/{id}, GET /api/Patient?name&birthdate
    ObservationFunctions.cs  # POST /api/Observation, GET /api/Observation/{id}, GET /api/Observation?patient&code
    MedicationRequestFunctions.cs
    SupplyRequestFunctions.cs
    EncounterFunctions.cs
    BundleFunctions.cs       # POST /api/Bundle (transaction)
    MetadataFunction.cs      # GET /api/metadata
    QueryHelper.cs           # query-string parsing (no System.Web dependency)
  Services/
    FhirService.cs           # validation + business logic (unit-testable, no HTTP types)
    OperationOutcomeFactory.cs
    FhirResult.cs
  Stores/
    IFhirStore.cs            # persistence abstraction (incl. DeleteAsync for Bundle rollback)
    InMemoryFhirStore.cs     # thread-safe in-memory store
tests/FhirPatientApi.Tests/  # FhirServiceTests.cs (8) + KinexusTests.cs (12)
samples/
  patient-example.json
  observation-example.json
  medicationrequest-example.json
  supplyrequest-example.json
  encounter-example.json
  bundle-example.json        # Patient + Encounter transaction, fullUrl-linked
```

## Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- [Azure Functions Core Tools v4](https://learn.microsoft.com/azure/azure-functions/functions-run-local)
  (optional — only needed for `func start`; `dotnet run` also works for a
  smoke check of the host, and `dotnet test` needs neither)

## Run locally

```bash
cd src/FhirPatientApi
cp local.settings.json.example local.settings.json   # never commit the real one
func start
# API base: http://localhost:7071/api
```

Build and test (no Functions host needed):

```bash
dotnet build
dotnet test
```

> Note: `dotnet test` uses a vstest testhost process that talks to the
> runner over loopback TCP. In this sandbox that connection never
> completes — `dotnet test` timed out repeatedly (90s, 240s connection
> timeouts) without running a single test. That is a sandbox limitation,
> not a test failure: the same 39 tests were run in-process with a
> reflection runner over the built test assembly and passed 39/39. On a
> normal machine `dotnet test` works as-is.
> Verified here Dec 1, 2026: `dotnet build` 0 errors (the only warnings
> are NU1900 vulnerability-data fetch warnings — NuGet is unreachable
> from this sandbox); in-process test run 39/39 passing; `infra/main.bicep`
> compiles clean with Bicep CLI 0.49.2 (account + database + container).

## API examples

Create a Patient (returns `201` + `Location: /api/Patient/{id}`):

```bash
curl -X POST http://localhost:7071/api/Patient \
  -H "Content-Type: application/fhir+json" \
  --data @samples/patient-example.json
```

Get a Patient:

```bash
curl http://localhost:7071/api/Patient/<id>
```

Search Patients by name substring and/or exact birthdate:

```bash
curl "http://localhost:7071/api/Patient?name=Doe"
curl "http://localhost:7071/api/Patient?name=Doe&birthdate=1985-04-12"
```

Create an Observation — the `subject` must reference an existing Patient,
otherwise you get `422` with an OperationOutcome:

```bash
# first replace REPLACE_WITH_PATIENT_ID in samples/observation-example.json
curl -X POST http://localhost:7071/api/Observation \
  -H "Content-Type: application/fhir+json" \
  --data @samples/observation-example.json
```

Search Observations by patient and/or LOINC code:

```bash
curl "http://localhost:7071/api/Observation?patient=<patient-id>&code=8480-6"
```

Create a MedicationRequest (remote prescription):

```bash
# first replace REPLACE_WITH_PATIENT_ID in samples/medicationrequest-example.json
curl -X POST http://localhost:7071/api/MedicationRequest \
  -H "Content-Type: application/fhir+json" \
  --data @samples/medicationrequest-example.json
curl "http://localhost:7071/api/MedicationRequest?patient=<patient-id>&status=active"
```

Create a SupplyRequest (supply ordering):

```bash
curl -X POST http://localhost:7071/api/SupplyRequest \
  -H "Content-Type: application/fhir+json" \
  --data @samples/supplyrequest-example.json
```

Create an Encounter:

```bash
# first replace REPLACE_WITH_PATIENT_ID in samples/encounter-example.json
curl -X POST http://localhost:7071/api/Encounter \
  -H "Content-Type: application/fhir+json" \
  --data @samples/encounter-example.json
```

Transaction Bundle — Patient + Encounter in one atomic call
(the Encounter references the Patient by its bundle `fullUrl`):

```bash
curl -X POST http://localhost:7071/api/Bundle \
  -H "Content-Type: application/fhir+json" \
  --data @samples/bundle-example.json
# returns 200 + a transaction-response Bundle with "201 Created" per entry
```

CapabilityStatement:

```bash
curl http://localhost:7071/api/metadata
```

### Validation rules

- **Patient** — must have at least one `name` or `identifier`; anything else
  unparseable as FHIR R4 returns `400`.
- **Observation** — `status` and `code` are required; `subject` must be a
  `Patient/{id}` reference to a Patient that already exists (`422` if not).
- **MedicationRequest** — `status`, `intent`, and `medication` are required;
  `subject` must be an existing Patient (`422` if not).
- **SupplyRequest** — `status` and `item` are required. No subject check:
  FHIR R4 SupplyRequest has no subject field.
- **Encounter** — `status` and `class` (Coding with a code, e.g. `HH`) are
  required; `subject` must be an existing Patient (`422` if not).
- **Bundle** — `type` must be `transaction`, every entry must be a POST of
  a supported resource type. A failing entry rolls back the whole bundle.
- All errors return an FHIR `OperationOutcome` — never a stack trace.

## Swapping the store for Cosmos DB

Done — the swap is implemented, not just planned. Set
`Cosmos:ConnectionString` and the app uses Cosmos DB; leave it empty
and the in-memory store runs (local dev, no Azure account needed).

1. **Provision** (serverless account, `fhir` database, `fhir`
   container partitioned by `/resourceType`):
   ```bash
   az deployment group create --resource-group <rg> --template-file infra/main.bicep \
     --parameters cosmosAccountName=<unique-name>
   ```
2. **Configure** — locally in `local.settings.json`, on Azure in the
   Function App's application settings:
   ```json
   "Cosmos:ConnectionString": "AccountEndpoint=https://<account>.documents.azure.com:443/;AccountKey=<key>",
   "Cosmos:DatabaseName": "fhir",
   "Cosmos:ContainerName": "fhir"
   ```
   Get the key with `az cosmosdb keys list --name <account>
   --resource-group <rg> --query primaryMasterKey -o tsv`.
3. **Run** — nothing else changes. `Program.cs` picks the Cosmos store
   when the connection string is set; the service and the HTTP
   functions only depend on `IFhirStore`.

**How it works:** `Stores/CosmosFhirStore.cs` implements `IFhirStore`
over `Stores/CosmosRestClient.cs`, a minimal Cosmos DB REST client
(HttpClient + HMAC-SHA256 signing, BCL only — no SDK package, because
the sandbox this was written in cannot restore NuGet packages). Search
filters are pushed into Cosmos SQL (name/birthdate, patient/code,
hyphen-insensitive status), mirroring the in-memory semantics.

**Honest caveats:**
- Bundle "atomicity" on Cosmos is best-effort compensation, not a
  transaction: Cosmos transactions only span one partition key and a
  Bundle can mix resource types, so a failing entry deletes the
  documents saved earlier in the bundle — if a compensating delete
  itself fails, the earlier entries stay.
- The Cosmos path is verified by `dotnet build` (0 errors) and 19
  unit tests (signing, query SQL, document prep, HTTP layer via a fake
  handler) — **not** against a live Cosmos account from this sandbox.
  Run it once against your account (or the local emulator) before
  trusting it with real traffic; the local emulator's self-signed cert
  needs a cert-trusting handler, which is not wired in yet.

## What to build next

- Cosmos DB store swap — **done** (see above); the Function App +
  API Management Bicep is still open (Cosmos infra is in
  `infra/main.bicep`).
- Entra ID auth / SMART on FHIR scopes (the triggers are currently `Anonymous` for local dev)
- Pagination (`_count`, `_offset`) and `_include` on search Bundles
- `Hl7.Fhir.Validation` schema/profile validation against the official R4 profiles
- Huma sync adapter (deliberately *not* built yet, at the user's direction):
  a Function mapping a Huma Integration API payload to a FHIR Observation —
  needs a Huma Workspace account, which is gated, so it is a demo-only
  adapter, not a live integration.
