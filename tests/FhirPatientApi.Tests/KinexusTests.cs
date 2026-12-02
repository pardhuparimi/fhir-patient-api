using FhirPatientApi.Services;
using FhirPatientApi.Stores;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Xunit;

// Hl7.Fhir.Model also defines a `Task` (the FHIR Task resource), which
// collides with System.Threading.Tasks.Task — disambiguate explicitly.
using Task = System.Threading.Tasks.Task;

namespace FhirPatientApi.Tests;

public sealed class KinexusTests
{
    private static FhirService NewService() =>
        new(new InMemoryFhirStore(), new FhirJsonParser(), new FhirJsonSerializer());

    private const string ValidPatientJson = """
        {
          "resourceType": "Patient",
          "name": [{ "family": "Doe", "given": ["Jane"] }],
          "gender": "female",
          "birthDate": "1985-04-12"
        }
        """;

    private static async Task<string> NewPatientIdAsync(FhirService service)
    {
        var created = await service.CreatePatientAsync(ValidPatientJson);
        Assert.Equal(201, created.StatusCode);
        return created.ResourceId!;
    }

    private static string MedicationRequestJson(string patientId) => $$"""
        {
          "resourceType": "MedicationRequest",
          "status": "active",
          "intent": "order",
          "medicationCodeableConcept": { "coding": [{ "system": "http://www.nlm.nih.gov/research/umls/rxnorm", "code": "860975" }], "text": "Erythropoietin" },
          "subject": { "reference": "Patient/{{patientId}}" }
        }
        """;

    private const string ValidSupplyRequestJson = """
        {
          "resourceType": "SupplyRequest",
          "status": "active",
          "itemCodeableConcept": { "coding": [{ "system": "http://example.org/fhir/supply-item", "code": "dialysate" }], "text": "Peritoneal dialysate solution" },
          "quantity": { "value": 30, "unit": "bags" }
        }
        """;

    private static string EncounterJson(string patientId) => $$"""
        {
          "resourceType": "Encounter",
          "status": "in-progress",
          "class": { "system": "http://terminology.hl7.org/CodeSystem/v3-ActCode", "code": "HH", "display": "home health" },
          "subject": { "reference": "Patient/{{patientId}}" }
        }
        """;

    [Fact]
    public async Task CreateMedicationRequest_Valid_Returns201AndSearchFindsIt()
    {
        var service = NewService();
        var patientId = await NewPatientIdAsync(service);

        var result = await service.CreateMedicationRequestAsync(MedicationRequestJson(patientId));

        Assert.Equal(201, result.StatusCode);
        var created = new FhirJsonParser().Parse<MedicationRequest>(result.Json);
        Assert.Equal(MedicationRequest.MedicationrequestStatus.Active, created.Status);

        var search = await service.SearchMedicationRequestsAsync(patientId, "active");
        var bundle = new FhirJsonParser().Parse<Bundle>(search.Json);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task CreateMedicationRequest_UnknownPatient_Returns422()
    {
        var service = NewService();

        var result = await service.CreateMedicationRequestAsync(MedicationRequestJson("no-such-patient"));

        Assert.Equal(422, result.StatusCode);
    }

    [Fact]
    public async Task CreateMedicationRequest_NoStatus_Returns400()
    {
        var service = NewService();
        var patientId = await NewPatientIdAsync(service);

        var result = await service.CreateMedicationRequestAsync($$"""
            {
              "resourceType": "MedicationRequest",
              "intent": "order",
              "medicationCodeableConcept": { "text": "Erythropoietin" },
              "subject": { "reference": "Patient/{{patientId}}" }
            }
            """);

        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task CreateSupplyRequest_Valid_Returns201AndGetFindsIt()
    {
        var service = NewService();

        var result = await service.CreateSupplyRequestAsync(ValidSupplyRequestJson);

        Assert.Equal(201, result.StatusCode);
        var found = await service.GetSupplyRequestAsync(result.ResourceId!);
        Assert.Equal(200, found.StatusCode);
        var request = new FhirJsonParser().Parse<SupplyRequest>(found.Json);
        Assert.Equal(SupplyRequest.SupplyRequestStatus.Active, request.Status);
    }

    [Fact]
    public async Task CreateSupplyRequest_NoItem_Returns400()
    {
        var service = NewService();

        var result = await service.CreateSupplyRequestAsync(
            """{ "resourceType": "SupplyRequest", "status": "active" }""");

        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task SearchSupplyRequests_ByStatus_FindsMatch()
    {
        var service = NewService();
        await service.CreateSupplyRequestAsync(ValidSupplyRequestJson);

        var search = await service.SearchSupplyRequestsAsync("active", "dialysate");
        var bundle = new FhirJsonParser().Parse<Bundle>(search.Json);
        Assert.Equal(1, bundle.Total);
    }

    [Fact]
    public async Task CreateEncounter_Valid_Returns201AndSearchFindsIt()
    {
        var service = NewService();
        var patientId = await NewPatientIdAsync(service);

        var result = await service.CreateEncounterAsync(EncounterJson(patientId));

        Assert.Equal(201, result.StatusCode);
        var search = await service.SearchEncountersAsync(patientId, "in-progress");
        var bundle = new FhirJsonParser().Parse<Bundle>(search.Json);
        Assert.Equal(1, bundle.Total);
        Assert.Equal(Encounter.EncounterStatus.InProgress, ((Encounter)bundle.Entry[0].Resource).Status);
    }

    [Fact]
    public async Task CreateEncounter_NoClass_Returns400()
    {
        var service = NewService();
        var patientId = await NewPatientIdAsync(service);

        var result = await service.CreateEncounterAsync($$"""
            {
              "resourceType": "Encounter",
              "status": "in-progress",
              "subject": { "reference": "Patient/{{patientId}}" }
            }
            """);

        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public async Task CreateBundle_PatientPlusEncounter_SucceedsAndResolvesFullUrl()
    {
        var service = NewService();

        var result = await service.CreateBundleAsync("""
            {
              "resourceType": "Bundle",
              "type": "transaction",
              "entry": [
                {
                  "fullUrl": "urn:uuid:patient-1",
                  "resource": { "resourceType": "Patient", "name": [{ "family": "Doe", "given": ["Jane"] }] },
                  "request": { "method": "POST", "url": "Patient" }
                },
                {
                  "resource": {
                    "resourceType": "Encounter",
                    "status": "in-progress",
                    "class": { "system": "http://terminology.hl7.org/CodeSystem/v3-ActCode", "code": "HH" },
                    "subject": { "reference": "urn:uuid:patient-1" }
                  },
                  "request": { "method": "POST", "url": "Encounter" }
                }
              ]
            }
            """);

        Assert.Equal(200, result.StatusCode);
        var bundle = new FhirJsonParser().Parse<Bundle>(result.Json);
        Assert.Equal(Bundle.BundleType.TransactionResponse, bundle.Type);
        Assert.Equal(2, bundle.Entry.Count);
        Assert.Equal("201 Created", bundle.Entry[0].Response.Status);
    }

    [Fact]
    public async Task CreateBundle_FailingEntry_RollsBackEarlierEntries()
    {
        var service = NewService();

        var result = await service.CreateBundleAsync("""
            {
              "resourceType": "Bundle",
              "type": "transaction",
              "entry": [
                {
                  "fullUrl": "urn:uuid:patient-1",
                  "resource": { "resourceType": "Patient", "name": [{ "family": "Doe", "given": ["Jane"] }] },
                  "request": { "method": "POST", "url": "Patient" }
                },
                {
                  "resource": {
                    "resourceType": "Encounter",
                    "status": "in-progress",
                    "class": { "system": "http://terminology.hl7.org/CodeSystem/v3-ActCode", "code": "HH" },
                    "subject": { "reference": "Patient/no-such-patient" }
                  },
                  "request": { "method": "POST", "url": "Encounter" }
                }
              ]
            }
            """);

        Assert.Equal(422, result.StatusCode);
        var search = await service.SearchPatientsAsync("Doe", null);
        var bundle = new FhirJsonParser().Parse<Bundle>(search.Json);
        Assert.Equal(0, bundle.Total);
    }

    [Fact]
    public async Task CreateBundle_NonTransaction_Returns400()
    {
        var service = NewService();

        var result = await service.CreateBundleAsync(
            """{ "resourceType": "Bundle", "type": "collection", "entry": [] }""");

        Assert.Equal(400, result.StatusCode);
    }

    [Fact]
    public void GetMetadata_ListsAllFiveResources()
    {
        var service = NewService();

        var result = service.GetMetadata();

        var statement = new FhirJsonParser().Parse<CapabilityStatement>(result.Json);
        var types = statement.Rest[0].Resource.Select(r => r.Type).ToList();
        Assert.Contains("Patient", types);
        Assert.Contains("Observation", types);
        Assert.Contains("MedicationRequest", types);
        Assert.Contains("SupplyRequest", types);
        Assert.Contains("Encounter", types);
    }
}
