namespace FhirPatientApi.Stores;

/// <summary>
/// Minimal persistence abstraction for FHIR resources, stored as raw
/// FHIR JSON. The in-memory implementation is the default; a Cosmos DB
/// implementation can replace it without touching the service or the
/// HTTP functions (see README.md, "Swapping the store for Cosmos DB").
/// </summary>
public interface IFhirStore
{
    Task<string?> GetAsync(string resourceType, string id);

    Task SaveAsync(string resourceType, string id, string fhirJson);

    Task DeleteAsync(string resourceType, string id);

    Task<IReadOnlyList<string>> SearchPatientsAsync(string? name, string? birthDate);

    Task<IReadOnlyList<string>> SearchObservationsAsync(string? patientId, string? code);

    Task<IReadOnlyList<string>> SearchMedicationRequestsAsync(string? patientId, string? status);

    Task<IReadOnlyList<string>> SearchSupplyRequestsAsync(string? status, string? itemCode);

    Task<IReadOnlyList<string>> SearchEncountersAsync(string? patientId, string? status);
}
