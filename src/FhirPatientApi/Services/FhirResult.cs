namespace FhirPatientApi.Services;

/// <summary>Outcome of a service operation: an HTTP status plus a FHIR JSON body.</summary>
public sealed record FhirResult(int StatusCode, string Json, string? ResourceId = null);
