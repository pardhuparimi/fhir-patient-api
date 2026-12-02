using System.Collections.Concurrent;
using Hl7.Fhir.Model;
using Hl7.Fhir.Serialization;

// Hl7.Fhir.Model also defines a `Task` (the FHIR Task resource), which
// collides with System.Threading.Tasks.Task — disambiguate explicitly.
using Task = System.Threading.Tasks.Task;

namespace FhirPatientApi.Stores;

/// <summary>
/// Thread-safe in-memory store. Resources are kept as FHIR JSON strings
/// keyed by resource type + id. Search is done by parsing the stored
/// JSON back into the Hl7.Fhir model — fine for a starter scaffold and
/// for tests; a Cosmos DB implementation should push the filters into
/// the database query instead.
///
/// TODO (Cosmos DB): implement IFhirStore on top of CosmosClient, one
/// container per resource type (or a single container partitioned by
/// resource type), storing the FHIR JSON document with id = resource id.
/// </summary>
public sealed class InMemoryFhirStore : IFhirStore
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, string>> _data = new();
    private readonly FhirJsonParser _parser = new();

    public Task<string?> GetAsync(string resourceType, string id)
    {
        if (_data.TryGetValue(resourceType, out var bucket) &&
            bucket.TryGetValue(id, out var json))
        {
            return Task.FromResult<string?>(json);
        }

        return Task.FromResult<string?>(null);
    }

    public Task SaveAsync(string resourceType, string id, string fhirJson)
    {
        var bucket = _data.GetOrAdd(resourceType, static _ => new ConcurrentDictionary<string, string>());
        bucket[id] = fhirJson;
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string resourceType, string id)
    {
        if (_data.TryGetValue(resourceType, out var bucket))
        {
            bucket.TryRemove(id, out _);
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> SearchPatientsAsync(string? name, string? birthDate)
    {
        var results = new List<string>();
        if (!_data.TryGetValue(nameof(Patient), out var bucket))
        {
            return Task.FromResult<IReadOnlyList<string>>(results);
        }

        foreach (var json in bucket.Values)
        {
            var patient = _parser.Parse<Patient>(json);

            if (!string.IsNullOrWhiteSpace(name))
            {
                var names = patient.Name.SelectMany(n =>
                    new[] { n.Family }.Concat(n.Given ?? Enumerable.Empty<string>()));
                if (!names.Any(n => n != null &&
                        n.Contains(name, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(birthDate) &&
                !string.Equals(patient.BirthDate, birthDate, StringComparison.Ordinal))
            {
                continue;
            }

            results.Add(json);
        }

        return Task.FromResult<IReadOnlyList<string>>(results);
    }

    public Task<IReadOnlyList<string>> SearchObservationsAsync(string? patientId, string? code)
    {
        var results = new List<string>();
        if (!_data.TryGetValue(nameof(Observation), out var bucket))
        {
            return Task.FromResult<IReadOnlyList<string>>(results);
        }

        foreach (var json in bucket.Values)
        {
            var observation = _parser.Parse<Observation>(json);

            if (!string.IsNullOrWhiteSpace(patientId))
            {
                var reference = observation.Subject?.Reference;
                if (reference != $"Patient/{patientId}" &&
                    !(reference?.EndsWith($"/{patientId}", StringComparison.Ordinal) ?? false))
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(code))
            {
                var matchesCode = observation.Code?.Coding.Any(c =>
                        string.Equals(c.Code, code, StringComparison.OrdinalIgnoreCase)) ?? false
                    || (observation.Code?.Text?.Contains(code, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!matchesCode)
                {
                    continue;
                }
            }

            results.Add(json);
        }

        return Task.FromResult<IReadOnlyList<string>>(results);
    }

    public Task<IReadOnlyList<string>> SearchMedicationRequestsAsync(string? patientId, string? status)
    {
        var results = new List<string>();
        if (!_data.TryGetValue(nameof(MedicationRequest), out var bucket))
        {
            return Task.FromResult<IReadOnlyList<string>>(results);
        }

        foreach (var json in bucket.Values)
        {
            var request = _parser.Parse<MedicationRequest>(json);
            if (!string.IsNullOrWhiteSpace(patientId))
            {
                var reference = request.Subject?.Reference;
                if (reference != $"Patient/{patientId}" &&
                    !(reference?.EndsWith($"/{patientId}", StringComparison.Ordinal) ?? false))
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(status) &&
                !StatusMatches(request.Status?.ToString(), status))
            {
                continue;
            }

            results.Add(json);
        }

        return Task.FromResult<IReadOnlyList<string>>(results);
    }

    public Task<IReadOnlyList<string>> SearchSupplyRequestsAsync(string? status, string? itemCode)
    {
        var results = new List<string>();
        if (!_data.TryGetValue(nameof(SupplyRequest), out var bucket))
        {
            return Task.FromResult<IReadOnlyList<string>>(results);
        }

        foreach (var json in bucket.Values)
        {
            var request = _parser.Parse<SupplyRequest>(json);
            if (!string.IsNullOrWhiteSpace(status) &&
                !StatusMatches(request.Status?.ToString(), status))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(itemCode))
            {
                var matchesCode = request.Item is CodeableConcept concept &&
                    (concept.Coding.Any(c => string.Equals(c.Code, itemCode, StringComparison.OrdinalIgnoreCase)) ||
                     (concept.Text?.Contains(itemCode, StringComparison.OrdinalIgnoreCase) ?? false));
                if (!matchesCode)
                {
                    continue;
                }
            }

            results.Add(json);
        }

        return Task.FromResult<IReadOnlyList<string>>(results);
    }

    public Task<IReadOnlyList<string>> SearchEncountersAsync(string? patientId, string? status)
    {
        var results = new List<string>();
        if (!_data.TryGetValue(nameof(Encounter), out var bucket))
        {
            return Task.FromResult<IReadOnlyList<string>>(results);
        }

        foreach (var json in bucket.Values)
        {
            var encounter = _parser.Parse<Encounter>(json);
            if (!string.IsNullOrWhiteSpace(patientId))
            {
                var reference = encounter.Subject?.Reference;
                if (reference != $"Patient/{patientId}" &&
                    !(reference?.EndsWith($"/{patientId}", StringComparison.Ordinal) ?? false))
                {
                    continue;
                }
            }

            if (!string.IsNullOrWhiteSpace(status) &&
                !StatusMatches(encounter.Status?.ToString(), status))
            {
                continue;
            }

            results.Add(json);
        }

        return Task.FromResult<IReadOnlyList<string>>(results);
    }

    // FHIR status codes are hyphenated ("in-progress", "entered-in-error")
    // while the Hl7 enum names are PascalCase ("InProgress"). Compare
    // hyphen- and case-insensitively so ?status=in-progress works.
    private static bool StatusMatches(string? actual, string expected) =>
        actual is not null &&
        string.Equals(
            actual.Replace("-", string.Empty, StringComparison.Ordinal),
            expected.Replace("-", string.Empty, StringComparison.Ordinal),
            StringComparison.OrdinalIgnoreCase);
}
