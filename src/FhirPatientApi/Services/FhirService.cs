using FhirPatientApi.Stores;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;

// Hl7.Fhir.Model also defines a `Task` (the FHIR Task resource), which
// collides with System.Threading.Tasks.Task — disambiguate explicitly.
using Task = System.Threading.Tasks.Task;

namespace FhirPatientApi.Services;

/// <summary>
/// Core FHIR logic, kept free of any HTTP types so it can be unit-tested
/// directly. The HTTP functions are thin wrappers over this service.
/// All validation failures return an OperationOutcome — never a stack trace.
/// </summary>
public sealed class FhirService
{
    private readonly IFhirStore _store;
    private readonly FhirJsonParser _parser;
    private readonly FhirJsonSerializer _serializer;

    public FhirService(IFhirStore store, FhirJsonParser parser, FhirJsonSerializer serializer)
    {
        _store = store;
        _parser = parser;
        _serializer = serializer;
    }

    // ---- Patient ------------------------------------------------------

    public async Task<FhirResult> CreatePatientAsync(string body)
    {
        Patient patient;
        try
        {
            patient = _parser.Parse<Patient>(body);
        }
        catch (Exception ex)
        {
            return BadRequest($"Request body is not a valid FHIR Patient resource: {ex.Message}");
        }

        var hasName = patient.Name?.Any(n =>
            !string.IsNullOrWhiteSpace(n.Family) ||
            (n.Given?.Any(g => !string.IsNullOrWhiteSpace(g)) ?? false)) ?? false;
        var hasIdentifier = patient.Identifier?.Any(i =>
            !string.IsNullOrWhiteSpace(i.Value)) ?? false;

        if (!hasName && !hasIdentifier)
        {
            return BadRequest("Patient must have at least one name or identifier.");
        }

        patient.Id = Guid.NewGuid().ToString("N");
        patient.Meta = new Meta { LastUpdated = DateTimeOffset.UtcNow };

        var json = _serializer.SerializeToString(patient);
        await _store.SaveAsync(nameof(Patient), patient.Id, json);
        return new FhirResult(StatusCodes.Created, json, patient.Id);
    }

    public async Task<FhirResult> GetPatientAsync(string id)
    {
        var json = await _store.GetAsync(nameof(Patient), id);
        if (json is null)
        {
            return NotFound($"Patient/{id} was not found.");
        }

        return new FhirResult(StatusCodes.Ok, json, id);
    }

    public async Task<FhirResult> SearchPatientsAsync(string? name, string? birthDate)
    {
        var matches = await _store.SearchPatientsAsync(name, birthDate);
        var bundle = BuildSearchBundle(matches, ResourceType.Patient);
        return new FhirResult(StatusCodes.Ok, _serializer.SerializeToString(bundle));
    }

    // ---- Observation --------------------------------------------------

    public async Task<FhirResult> CreateObservationAsync(string body)
    {
        Observation observation;
        try
        {
            observation = _parser.Parse<Observation>(body);
        }
        catch (Exception ex)
        {
            return BadRequest($"Request body is not a valid FHIR Observation resource: {ex.Message}");
        }

        if (observation.Status is null)
        {
            return BadRequest("Observation.status is required.");
        }

        var hasCode = observation.Code is not null &&
            ((observation.Code.Coding?.Any(c => !string.IsNullOrWhiteSpace(c.Code)) ?? false) ||
             !string.IsNullOrWhiteSpace(observation.Code.Text));
        if (!hasCode)
        {
            return BadRequest("Observation.code is required (a coding or text).");
        }

        var subjectRef = observation.Subject?.Reference;
        if (string.IsNullOrWhiteSpace(subjectRef))
        {
            return BadRequest("Observation.subject is required and must reference a Patient.");
        }

        var patientId = subjectRef.Split('/').Last();
        if (!subjectRef.StartsWith("Patient/", StringComparison.Ordinal) ||
            await _store.GetAsync(nameof(Patient), patientId) is null)
        {
            return new FhirResult(
                StatusCodes.UnprocessableEntity,
                OperationOutcomeFactory.ToJson(OperationOutcomeFactory.Create(
                    OperationOutcome.IssueSeverity.Error,
                    OperationOutcome.IssueType.NotFound,
                    $"Observation.subject references a Patient that does not exist: {subjectRef}.")));
        }

        observation.Id = Guid.NewGuid().ToString("N");
        observation.Meta = new Meta { LastUpdated = DateTimeOffset.UtcNow };

        var json = _serializer.SerializeToString(observation);
        await _store.SaveAsync(nameof(Observation), observation.Id, json);
        return new FhirResult(StatusCodes.Created, json, observation.Id);
    }

    public async Task<FhirResult> GetObservationAsync(string id)
    {
        var json = await _store.GetAsync(nameof(Observation), id);
        if (json is null)
        {
            return NotFound($"Observation/{id} was not found.");
        }

        return new FhirResult(StatusCodes.Ok, json, id);
    }

    public async Task<FhirResult> SearchObservationsAsync(string? patientId, string? code)
    {
        var matches = await _store.SearchObservationsAsync(patientId, code);
        var bundle = BuildSearchBundle(matches, ResourceType.Observation);
        return new FhirResult(StatusCodes.Ok, _serializer.SerializeToString(bundle));
    }

    // ---- MedicationRequest (kinexus: remote prescription) -------------

    public async Task<FhirResult> CreateMedicationRequestAsync(string body)
    {
        MedicationRequest request;
        try
        {
            request = _parser.Parse<MedicationRequest>(body);
        }
        catch (Exception ex)
        {
            return BadRequest($"Request body is not a valid FHIR MedicationRequest resource: {ex.Message}");
        }

        if (request.Status is null)
        {
            return BadRequest("MedicationRequest.status is required.");
        }

        if (request.Intent is null)
        {
            return BadRequest("MedicationRequest.intent is required (e.g. order).");
        }

        var hasMedication = request.Medication switch
        {
            CodeableConcept concept => (concept.Coding?.Any(c => !string.IsNullOrWhiteSpace(c.Code)) ?? false) ||
                !string.IsNullOrWhiteSpace(concept.Text),
            ResourceReference reference => !string.IsNullOrWhiteSpace(reference.Reference),
            null => false,
            _ => true,
        };
        if (!hasMedication)
        {
            return BadRequest("MedicationRequest.medication is required (a CodeableConcept or Medication reference).");
        }

        var subjectError = await ValidatePatientReferenceAsync(request.Subject?.Reference);
        if (subjectError is not null)
        {
            return subjectError;
        }

        request.Id = Guid.NewGuid().ToString("N");
        request.Meta = new Meta { LastUpdated = DateTimeOffset.UtcNow };
        var json = _serializer.SerializeToString(request);
        await _store.SaveAsync(nameof(MedicationRequest), request.Id, json);
        return new FhirResult(StatusCodes.Created, json, request.Id);
    }

    public async Task<FhirResult> GetMedicationRequestAsync(string id)
    {
        var json = await _store.GetAsync(nameof(MedicationRequest), id);
        return json is null
            ? NotFound($"MedicationRequest/{id} was not found.")
            : new FhirResult(StatusCodes.Ok, json, id);
    }

    public async Task<FhirResult> SearchMedicationRequestsAsync(string? patientId, string? status)
    {
        var matches = await _store.SearchMedicationRequestsAsync(patientId, status);
        var bundle = BuildSearchBundle(matches, ResourceType.MedicationRequest);
        return new FhirResult(StatusCodes.Ok, _serializer.SerializeToString(bundle));
    }

    // ---- SupplyRequest (kinexus: supply ordering) ---------------------
    // NOTE: FHIR R4 SupplyRequest has no subject field, so it is not
    // patient-linked in the model itself. In kinexus it is ordered for a
    // program / patient context held by the caller; search is by status
    // and item code. Do not invent a subject reference here.

    public async Task<FhirResult> CreateSupplyRequestAsync(string body)
    {
        SupplyRequest request;
        try
        {
            request = _parser.Parse<SupplyRequest>(body);
        }
        catch (Exception ex)
        {
            return BadRequest($"Request body is not a valid FHIR SupplyRequest resource: {ex.Message}");
        }

        if (request.Status is null)
        {
            return BadRequest("SupplyRequest.status is required.");
        }

        var hasItem = request.Item switch
        {
            CodeableConcept concept => (concept.Coding?.Any(c => !string.IsNullOrWhiteSpace(c.Code)) ?? false) ||
                !string.IsNullOrWhiteSpace(concept.Text),
            ResourceReference reference => !string.IsNullOrWhiteSpace(reference.Reference),
            null => false,
            _ => true,
        };
        if (!hasItem)
        {
            return BadRequest("SupplyRequest.item is required (a CodeableConcept or reference).");
        }

        request.Id = Guid.NewGuid().ToString("N");
        request.Meta = new Meta { LastUpdated = DateTimeOffset.UtcNow };
        var json = _serializer.SerializeToString(request);
        await _store.SaveAsync(nameof(SupplyRequest), request.Id, json);
        return new FhirResult(StatusCodes.Created, json, request.Id);
    }

    public async Task<FhirResult> GetSupplyRequestAsync(string id)
    {
        var json = await _store.GetAsync(nameof(SupplyRequest), id);
        return json is null
            ? NotFound($"SupplyRequest/{id} was not found.")
            : new FhirResult(StatusCodes.Ok, json, id);
    }

    public async Task<FhirResult> SearchSupplyRequestsAsync(string? status, string? itemCode)
    {
        var matches = await _store.SearchSupplyRequestsAsync(status, itemCode);
        var bundle = BuildSearchBundle(matches, ResourceType.SupplyRequest);
        return new FhirResult(StatusCodes.Ok, _serializer.SerializeToString(bundle));
    }

    // ---- Encounter ----------------------------------------------------

    public async Task<FhirResult> CreateEncounterAsync(string body)
    {
        Encounter encounter;
        try
        {
            encounter = _parser.Parse<Encounter>(body);
        }
        catch (Exception ex)
        {
            return BadRequest($"Request body is not a valid FHIR Encounter resource: {ex.Message}");
        }

        if (encounter.Status is null)
        {
            return BadRequest("Encounter.status is required.");
        }

        if (encounter.Class is null || string.IsNullOrWhiteSpace(encounter.Class.Code))
        {
            return BadRequest("Encounter.class is required (a Coding with a code, e.g. HH for home health).");
        }

        var subjectError = await ValidatePatientReferenceAsync(encounter.Subject?.Reference);
        if (subjectError is not null)
        {
            return subjectError;
        }

        encounter.Id = Guid.NewGuid().ToString("N");
        encounter.Meta = new Meta { LastUpdated = DateTimeOffset.UtcNow };
        var json = _serializer.SerializeToString(encounter);
        await _store.SaveAsync(nameof(Encounter), encounter.Id, json);
        return new FhirResult(StatusCodes.Created, json, encounter.Id);
    }

    public async Task<FhirResult> GetEncounterAsync(string id)
    {
        var json = await _store.GetAsync(nameof(Encounter), id);
        return json is null
            ? NotFound($"Encounter/{id} was not found.")
            : new FhirResult(StatusCodes.Ok, json, id);
    }

    public async Task<FhirResult> SearchEncountersAsync(string? patientId, string? status)
    {
        var matches = await _store.SearchEncountersAsync(patientId, status);
        var bundle = BuildSearchBundle(matches, ResourceType.Encounter);
        return new FhirResult(StatusCodes.Ok, _serializer.SerializeToString(bundle));
    }

    // ---- Bundle transaction -------------------------------------------
    // POST /Bundle with type=transaction. Each entry must be a POST of a
    // supported resource. The bundle is atomic for this store: if any
    // entry fails, every entry already saved in this bundle is deleted
    // and the error is returned, with nothing left behind.

    public async Task<FhirResult> CreateBundleAsync(string body)
    {
        Bundle bundle;
        try
        {
            bundle = _parser.Parse<Bundle>(body);
        }
        catch (Exception ex)
        {
            return BadRequest($"Request body is not a valid FHIR Bundle resource: {ex.Message}");
        }

        if (bundle.Type != Bundle.BundleType.Transaction)
        {
            return BadRequest("Bundle.type must be 'transaction' for POST /Bundle.");
        }

        if (bundle.Entry is null || bundle.Entry.Count == 0)
        {
            return BadRequest("Bundle.entry must contain at least one entry.");
        }

        var saved = new List<(string Type, string Id)>();
        var responses = new List<Bundle.EntryComponent>();
        // fullUrl (e.g. urn:uuid:patient-1) -> created Patient/{id}, so a
        // later entry in the same bundle can reference an earlier one.
        var fullUrlToPatient = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var entry in bundle.Entry)
            {
                if (entry.Resource is null)
                {
                    return await RollbackAndFailAsync(saved, BadRequest("Each Bundle entry must contain a resource."));
                }

                if (entry.Request?.Method != Bundle.HTTPVerb.POST)
                {
                    return await RollbackAndFailAsync(saved, BadRequest("Each Bundle entry request.method must be 'POST' for a transaction bundle."));
                }

                // Rewrite an intra-bundle subject reference to the real id.
                var subjectRef = entry.Resource switch
                {
                    Observation o => o.Subject?.Reference,
                    MedicationRequest m => m.Subject?.Reference,
                    Encounter e => e.Subject?.Reference,
                    _ => null,
                };
                if (subjectRef is not null && fullUrlToPatient.TryGetValue(subjectRef, out var realPatientRef))
                {
                    switch (entry.Resource)
                    {
                        case Observation o: o.Subject.Reference = realPatientRef; break;
                        case MedicationRequest m: m.Subject.Reference = realPatientRef; break;
                        case Encounter e: e.Subject.Reference = realPatientRef; break;
                    }
                }

                var entryJson = _serializer.SerializeToString(entry.Resource);
                var result = entry.Resource switch
                {
                    Patient => await CreatePatientAsync(entryJson),
                    Observation => await CreateObservationAsync(entryJson),
                    MedicationRequest => await CreateMedicationRequestAsync(entryJson),
                    SupplyRequest => await CreateSupplyRequestAsync(entryJson),
                    Encounter => await CreateEncounterAsync(entryJson),
                    _ => BadRequest($"Bundle entry resource type '{entry.Resource.TypeName}' is not supported in a transaction bundle."),
                };

                if (result.StatusCode != StatusCodes.Created || result.ResourceId is null)
                {
                    return await RollbackAndFailAsync(saved, result);
                }

                saved.Add((entry.Resource.TypeName, result.ResourceId));
                if (entry.Resource is Patient && !string.IsNullOrWhiteSpace(entry.FullUrl))
                {
                    fullUrlToPatient[entry.FullUrl] = $"Patient/{result.ResourceId}";
                }

                responses.Add(new Bundle.EntryComponent
                {
                    Response = new Bundle.ResponseComponent
                    {
                        Status = "201 Created",
                        Location = $"{entry.Resource.TypeName}/{result.ResourceId}",
                    },
                });
            }
        }
        catch (Exception ex)
        {
            return await RollbackAndFailAsync(saved, BadRequest($"Bundle transaction failed: {ex.Message}"));
        }

        var responseBundle = new Bundle
        {
            Type = Bundle.BundleType.TransactionResponse,
            Entry = responses,
        };
        return new FhirResult(StatusCodes.Ok, _serializer.SerializeToString(responseBundle));
    }

    private async Task<FhirResult> RollbackAndFailAsync(List<(string Type, string Id)> saved, FhirResult failure)
    {
        foreach (var (type, id) in saved)
        {
            await _store.DeleteAsync(type, id);
        }

        return failure;
    }

    private async Task<FhirResult?> ValidatePatientReferenceAsync(string? reference)
    {
        if (string.IsNullOrWhiteSpace(reference))
        {
            return BadRequest("subject is required and must reference a Patient.");
        }

        var patientId = reference.Split('/').Last();
        if (!reference.StartsWith("Patient/", StringComparison.Ordinal) ||
            await _store.GetAsync(nameof(Patient), patientId) is null)
        {
            return new FhirResult(
                StatusCodes.UnprocessableEntity,
                OperationOutcomeFactory.ToJson(OperationOutcomeFactory.Create(
                    OperationOutcome.IssueSeverity.Error,
                    OperationOutcome.IssueType.NotFound,
                    $"subject references a Patient that does not exist: {reference}.")));
        }

        return null;
    }

    // ---- CapabilityStatement ------------------------------------------

    public FhirResult GetMetadata()
    {
        var statement = new CapabilityStatement
        {
            Name = "FhirPatientApi",
            Title = "FHIR Patient API (R4)",
            Status = PublicationStatus.Active,
            Date = DateTime.Now.ToString("yyyy-MM-dd"),
            Publisher = "FhirPatientApi",
            FhirVersion = FHIRVersion.N4_0_1,
            Format = new List<string> { "json" },
            Rest = new List<CapabilityStatement.RestComponent>
            {
                new()
                {
                    Mode = CapabilityStatement.RestfulCapabilityMode.Server,
                    Resource = new List<CapabilityStatement.ResourceComponent>
                    {
                        BuildResource("Patient", "name", "birthdate"),
                        BuildResource("Observation", "patient", "code"),
                        BuildResource("MedicationRequest", "patient", "status"),
                        BuildResource("SupplyRequest", "status"),
                        BuildResource("Encounter", "patient", "status"),
                    },
                },
            },
        };

        return new FhirResult(StatusCodes.Ok, _serializer.SerializeToString(statement));
    }

    // ---- Helpers ------------------------------------------------------

    // NOTE: CapabilityStatement.ResourceComponent.Type is a plain string
    // in Hl7.Fhir.R4 (the FHIR resource-type code), not the ResourceType enum.
    private static CapabilityStatement.ResourceComponent BuildResource(
        string type, params string[] searchParams)
    {
        return new CapabilityStatement.ResourceComponent
        {
            Type = type,
            Interaction = new List<CapabilityStatement.ResourceInteractionComponent>
            {
                new() { Code = CapabilityStatement.TypeRestfulInteraction.Create },
                new() { Code = CapabilityStatement.TypeRestfulInteraction.Read },
                new() { Code = CapabilityStatement.TypeRestfulInteraction.SearchType },
            },
            SearchParam = searchParams.Select(name => new CapabilityStatement.SearchParamComponent
            {
                Name = name,
                Type = name is "birthdate" ? SearchParamType.Date : SearchParamType.String,
            }).ToList(),
        };
    }

    private Bundle BuildSearchBundle(IReadOnlyList<string> matches, ResourceType type)
    {
        var bundle = new Bundle
        {
            Type = Bundle.BundleType.Searchset,
            Total = matches.Count,
            Entry = matches.Select(json => new Bundle.EntryComponent
            {
                Resource = _parser.Parse<Resource>(json),
                Search = new Bundle.SearchComponent { Mode = Bundle.SearchEntryMode.Match },
            }).ToList(),
        };
        return bundle;
    }

    private static FhirResult BadRequest(string diagnostics) => new(
        StatusCodes.BadRequest,
        OperationOutcomeFactory.ToJson(OperationOutcomeFactory.Create(
            OperationOutcome.IssueSeverity.Error,
            OperationOutcome.IssueType.Invalid,
            diagnostics)));

    private static FhirResult NotFound(string diagnostics) => new(
        StatusCodes.NotFound,
        OperationOutcomeFactory.ToJson(OperationOutcomeFactory.Create(
            OperationOutcome.IssueSeverity.Error,
            OperationOutcome.IssueType.NotFound,
            diagnostics)));
}

/// <summary>HTTP status codes used by the service, without an ASP.NET dependency.</summary>
public static class StatusCodes
{
    public const int Ok = 200;
    public const int Created = 201;
    public const int BadRequest = 400;
    public const int NotFound = 404;
    public const int UnprocessableEntity = 422;
}
