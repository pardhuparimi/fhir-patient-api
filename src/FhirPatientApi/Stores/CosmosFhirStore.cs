using System.Text.Json;
using System.Text.Json.Nodes;

// Hl7.Fhir.Model also defines a `Task` (the FHIR Task resource), which
// collides with System.Threading.Tasks.Task — disambiguate explicitly.
using Task = System.Threading.Tasks.Task;

namespace FhirPatientApi.Stores;

/// <summary>
/// <see cref="IFhirStore"/> backed by Cosmos DB through
/// <see cref="CosmosRestClient"/> (REST API, no SDK package). One container,
/// partitioned by /resourceType; each document is the FHIR JSON with
/// "id" = resource id and "resourceType" as the partition-key property.
/// Search filters are pushed into Cosmos SQL instead of parsing every
/// document, mirroring the in-memory store's semantics:
/// <list type="bullet">
/// <item>name matches a substring of family or any given name, case-insensitive;</item>
/// <item>subject references match "Patient/{id}" or any reference ending in "/{id}";</item>
/// <item>status codes compare hyphen- and case-insensitively
/// ("in-progress" matches the stored "in-progress");</item>
/// <item>code matches a Coding.code (case-insensitive) or a substring of the CodeableConcept text.</item>
/// </list>
///
/// Bundle atomicity note: Cosmos DB transactions (TransactionalBatch)
/// only span one partition key, and a Bundle can mix resource types, so
/// there is no true cross-partition transaction here. The service's
/// rollback still works — a failing Bundle entry deletes the documents
/// saved earlier in the bundle through <see cref="DeleteAsync"/> — but
/// that is best-effort compensation, not an atomic commit. A Bundle that
/// fails after a partial save can leave the earlier entries behind if a
/// compensating delete itself fails.
/// </summary>
public sealed class CosmosFhirStore : IFhirStore
{
    private readonly CosmosRestClient _client;

    public CosmosFhirStore(CosmosRestClient client)
    {
        _client = client;
    }

    public Task<string?> GetAsync(string resourceType, string id) =>
        _client.ReadDocumentAsync(resourceType, id);

    public Task SaveAsync(string resourceType, string id, string fhirJson) =>
        _client.UpsertDocumentAsync(resourceType, PrepareDocument(resourceType, id, fhirJson));

    public Task DeleteAsync(string resourceType, string id) =>
        _client.DeleteDocumentAsync(resourceType, id);

    public Task<IReadOnlyList<string>> SearchPatientsAsync(string? name, string? birthDate)
    {
        var (sql, parameters) = BuildPatientSearchQuery(name, birthDate);
        return _client.QueryDocumentsAsync("Patient", sql, parameters);
    }

    public Task<IReadOnlyList<string>> SearchObservationsAsync(string? patientId, string? code)
    {
        var (sql, parameters) = BuildObservationSearchQuery(patientId, code);
        return _client.QueryDocumentsAsync("Observation", sql, parameters);
    }

    public Task<IReadOnlyList<string>> SearchMedicationRequestsAsync(string? patientId, string? status)
    {
        var (sql, parameters) = BuildMedicationRequestSearchQuery(patientId, status);
        return _client.QueryDocumentsAsync("MedicationRequest", sql, parameters);
    }

    public Task<IReadOnlyList<string>> SearchSupplyRequestsAsync(string? status, string? itemCode)
    {
        var (sql, parameters) = BuildSupplyRequestSearchQuery(status, itemCode);
        return _client.QueryDocumentsAsync("SupplyRequest", sql, parameters);
    }

    public Task<IReadOnlyList<string>> SearchEncountersAsync(string? patientId, string? status)
    {
        var (sql, parameters) = BuildEncounterSearchQuery(patientId, status);
        return _client.QueryDocumentsAsync("Encounter", sql, parameters);
    }

    /// <summary>
    /// Ensures the document carries the "id" and "resourceType" properties
    /// Cosmos needs (id = document id, resourceType = partition key),
    /// preserving every other FHIR field byte-for-byte in spirit — the
    /// JSON is re-serialized from a parsed node, so formatting may differ
    /// but the content is identical.
    /// </summary>
    public static string PrepareDocument(string resourceType, string id, string fhirJson)
    {
        var node = JsonNode.Parse(fhirJson) as JsonObject
            ?? throw new ArgumentException("FHIR JSON must be a JSON object.", nameof(fhirJson));
        node["id"] = id;
        node["resourceType"] = resourceType;
        return node.ToJsonString();
    }

    // ---- Query builders (public static so they are unit-testable without
    // a live Cosmos account) ---------------------------------------------

    public static (string Sql, Dictionary<string, object?> Parameters) BuildPatientSearchQuery(string? name, string? birthDate)
    {
        var conditions = new List<string>();
        var parameters = new Dictionary<string, object?>();
        if (!string.IsNullOrWhiteSpace(name))
        {
            conditions.Add(
                "EXISTS(SELECT VALUE n FROM n IN c.name WHERE " +
                "CONTAINS(LOWER(n.family), @name) OR " +
                "EXISTS(SELECT VALUE g FROM g IN n.given WHERE CONTAINS(LOWER(g), @name)))");
            parameters["@name"] = name.ToLowerInvariant();
        }

        if (!string.IsNullOrWhiteSpace(birthDate))
        {
            conditions.Add("c.birthDate = @birthDate");
            parameters["@birthDate"] = birthDate;
        }

        return ("SELECT * FROM c" + Where(conditions), parameters);
    }

    public static (string Sql, Dictionary<string, object?> Parameters) BuildObservationSearchQuery(string? patientId, string? code)
    {
        var conditions = new List<string>();
        var parameters = new Dictionary<string, object?>();
        AddSubjectCondition(conditions, parameters, patientId);
        if (!string.IsNullOrWhiteSpace(code))
        {
            conditions.Add(
                "(EXISTS(SELECT VALUE coding FROM coding IN c.code.coding WHERE LOWER(coding.code) = @code) " +
                "OR CONTAINS(LOWER(c.code.text), @code))");
            parameters["@code"] = code.ToLowerInvariant();
        }

        return ("SELECT * FROM c" + Where(conditions), parameters);
    }

    public static (string Sql, Dictionary<string, object?> Parameters) BuildMedicationRequestSearchQuery(string? patientId, string? status)
    {
        var conditions = new List<string>();
        var parameters = new Dictionary<string, object?>();
        AddSubjectCondition(conditions, parameters, patientId);
        AddStatusCondition(conditions, parameters, status);
        return ("SELECT * FROM c" + Where(conditions), parameters);
    }

    public static (string Sql, Dictionary<string, object?> Parameters) BuildSupplyRequestSearchQuery(string? status, string? itemCode)
    {
        var conditions = new List<string>();
        var parameters = new Dictionary<string, object?>();
        AddStatusCondition(conditions, parameters, status);
        if (!string.IsNullOrWhiteSpace(itemCode))
        {
            conditions.Add(
                "(EXISTS(SELECT VALUE coding FROM coding IN c.itemCodeableConcept.coding WHERE LOWER(coding.code) = @item) " +
                "OR CONTAINS(LOWER(c.itemCodeableConcept.text), @item))");
            parameters["@item"] = itemCode.ToLowerInvariant();
        }

        return ("SELECT * FROM c" + Where(conditions), parameters);
    }

    public static (string Sql, Dictionary<string, object?> Parameters) BuildEncounterSearchQuery(string? patientId, string? status)
    {
        var conditions = new List<string>();
        var parameters = new Dictionary<string, object?>();
        AddSubjectCondition(conditions, parameters, patientId);
        AddStatusCondition(conditions, parameters, status);
        return ("SELECT * FROM c" + Where(conditions), parameters);
    }

    private static void AddSubjectCondition(List<string> conditions, Dictionary<string, object?> parameters, string? patientId)
    {
        if (string.IsNullOrWhiteSpace(patientId))
        {
            return;
        }

        conditions.Add("(c.subject.reference = @ref OR ENDSWITH(c.subject.reference, @suffix))");
        parameters["@ref"] = $"Patient/{patientId}";
        parameters["@suffix"] = $"/{patientId}";
    }

    private static void AddStatusCondition(List<string> conditions, Dictionary<string, object?> parameters, string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return;
        }

        // Mirror InMemoryFhirStore.StatusMatches: strip hyphens, compare
        // case-insensitively. The stored JSON carries the hyphenated FHIR
        // code ("in-progress"), so normalize both sides in the query.
        conditions.Add("REPLACE(LOWER(c.status), '-', '') = @status");
        parameters["@status"] = status.Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
    }

    private static string Where(List<string> conditions) =>
        conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
}
