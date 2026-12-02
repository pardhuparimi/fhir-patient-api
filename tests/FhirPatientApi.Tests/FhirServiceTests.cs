using System.Text.Json;
using FhirPatientApi.Services;
using FhirPatientApi.Stores;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;
using Xunit;

// Hl7.Fhir.Model also defines a `Task` (the FHIR Task resource), which
// collides with System.Threading.Tasks.Task — disambiguate explicitly.
using Task = System.Threading.Tasks.Task;

namespace FhirPatientApi.Tests;

public sealed class FhirServiceTests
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

    private static string ObservationJson(string patientId) => $$"""
        {
          "resourceType": "Observation",
          "status": "final",
          "code": { "coding": [{ "system": "http://loinc.org", "code": "8480-6" }] },
          "subject": { "reference": "Patient/{{patientId}}" },
          "valueQuantity": { "value": 120, "unit": "mmHg" }
        }
        """;

    [Fact]
    public async Task CreatePatient_Valid_Returns201WithId()
    {
        var service = NewService();

        var result = await service.CreatePatientAsync(ValidPatientJson);

        Assert.Equal(201, result.StatusCode);
        Assert.NotNull(result.ResourceId);
        var patient = new FhirJsonParser().Parse<Patient>(result.Json);
        Assert.Equal("Doe", patient.Name[0].Family);
        Assert.Equal(result.ResourceId, patient.Id);
    }

    [Fact]
    public async Task CreatePatient_NoNameOrIdentifier_Returns400OperationOutcome()
    {
        var service = NewService();

        var result = await service.CreatePatientAsync("""{ "resourceType": "Patient", "gender": "male" }""");

        Assert.Equal(400, result.StatusCode);
        var outcome = new FhirJsonParser().Parse<OperationOutcome>(result.Json);
        Assert.Contains("name or identifier", outcome.Issue[0].Diagnostics);
    }

    [Fact]
    public async Task CreatePatient_InvalidJson_Returns400OperationOutcome()
    {
        var service = NewService();

        var result = await service.CreatePatientAsync("{ not json");

        Assert.Equal(400, result.StatusCode);
        var outcome = new FhirJsonParser().Parse<OperationOutcome>(result.Json);
        Assert.Equal(OperationOutcome.IssueSeverity.Error, outcome.Issue[0].Severity);
    }

    [Fact]
    public async Task GetPatient_Missing_Returns404OperationOutcome()
    {
        var service = NewService();

        var result = await service.GetPatientAsync("does-not-exist");

        Assert.Equal(404, result.StatusCode);
        var outcome = new FhirJsonParser().Parse<OperationOutcome>(result.Json);
        Assert.Equal(OperationOutcome.IssueType.NotFound, outcome.Issue[0].Code);
    }

    [Fact]
    public async Task SearchPatients_ByName_FindsMatchAndIgnoresOthers()
    {
        var service = NewService();
        await service.CreatePatientAsync(ValidPatientJson);
        await service.CreatePatientAsync("""
            { "resourceType": "Patient", "name": [{ "family": "Smith", "given": ["John"] }] }
            """);

        var result = await service.SearchPatientsAsync("doe", null);

        Assert.Equal(200, result.StatusCode);
        var bundle = new FhirJsonParser().Parse<Bundle>(result.Json);
        Assert.Equal(1, bundle.Total);
        Assert.Equal("Doe", ((Patient)bundle.Entry[0].Resource).Name[0].Family);
    }

    [Fact]
    public async Task CreateObservation_UnknownPatient_Returns422()
    {
        var service = NewService();

        var result = await service.CreateObservationAsync(ObservationJson("no-such-patient"));

        Assert.Equal(422, result.StatusCode);
        var outcome = new FhirJsonParser().Parse<OperationOutcome>(result.Json);
        Assert.Contains("does not exist", outcome.Issue[0].Diagnostics);
    }

    [Fact]
    public async Task CreateObservation_Valid_Returns201AndSearchFindsIt()
    {
        var service = NewService();
        var created = await service.CreatePatientAsync(ValidPatientJson);
        var patientId = created.ResourceId!;

        var result = await service.CreateObservationAsync(ObservationJson(patientId));

        Assert.Equal(201, result.StatusCode);
        Assert.NotNull(result.ResourceId);

        var search = await service.SearchObservationsAsync(patientId, "8480-6");
        var bundle = new FhirJsonParser().Parse<Bundle>(search.Json);
        Assert.Equal(1, bundle.Total);
        Assert.Equal("8480-6", ((Observation)bundle.Entry[0].Resource).Code.Coding[0].Code);
    }

    [Fact]
    public void GetMetadata_ReturnsCapabilityStatementWithPatientAndObservation()
    {
        var service = NewService();

        var result = service.GetMetadata();

        Assert.Equal(200, result.StatusCode);
        var statement = new FhirJsonParser().Parse<CapabilityStatement>(result.Json);
        Assert.Equal("FhirPatientApi", statement.Name);
        Assert.Equal(FHIRVersion.N4_0_1, statement.FhirVersion);
        var types = statement.Rest[0].Resource.Select(r => r.Type).ToList();
        Assert.Contains("Patient", types);
        Assert.Contains("Observation", types);
    }
}
