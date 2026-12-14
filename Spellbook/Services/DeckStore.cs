using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.JSInterop;
using Spellbook.Models;

namespace Spellbook.Services;

public sealed class DeckStore(IJSRuntime js)
{
    public const int MaxDeckCount = 500;
    public const int MaxBackupBytes = 10_000_000;
    private const string Key = "spellbook.decks.v1";
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly ConditionalWeakTable<List<Deck>, Snapshot> snapshots = new();
    private string? damagedRaw;
    private bool recoveryAvailable;

    private sealed record Snapshot(string? Raw, string Json);

    public Task<int> SubscribeAsync<T>(DotNetObjectReference<T> target) where T : class =>
        js.InvokeAsync<int>("spellbookStorage.subscribe", Key, target).AsTask();

    public ValueTask UnsubscribeAsync(int subscriptionId) =>
        subscriptionId == 0 ? ValueTask.CompletedTask : js.InvokeVoidAsync("spellbookStorage.unsubscribe", subscriptionId);

    public async Task<List<Deck>> LoadAsync()
    {
        recoveryAvailable = false;
        string? json = null;
        try
        {
            json = await js.InvokeAsync<string?>("spellbookStorage.get", Key);
            var decks = string.IsNullOrWhiteSpace(json) ? [] : ParseImport(json);
            snapshots.Add(decks, new(json, JsonSerializer.Serialize(decks, Options)));
            return decks;
        }
        catch (Exception ex) when (ex is JSException or JsonException or InvalidDataException)
        {
            damagedRaw = json;
            recoveryAvailable = ex is not JSException && json is not null;
            // Never pretend a damaged store is empty: saving an empty collection would destroy user data.
            throw new InvalidDataException("Saved deck data could not be loaded. Nothing has been changed. Restore a JSON backup or recover your browser data.", ex);
        }
    }

    public async Task ExportDamagedAsync()
    {
        var raw = await js.InvokeAsync<string?>("spellbookStorage.get", Key);
        if (!string.IsNullOrWhiteSpace(raw))
            await js.InvokeVoidAsync(
                "spellbookStorage.download",
                DeckBackupFileName.Create(null, DeckBackupFileName.CurrentAppVersion(), DateTime.Now),
                raw);
    }

    public async Task SaveAsync(List<Deck> decks)
    {
        var desiredJson = SerializeCollection(decks);
        var baseline = snapshots.TryGetValue(decks, out var snapshot) ? snapshot : new Snapshot(null, "[]");
        var desired = ParseImport(desiredJson);
        var original = JsonSerializer.Deserialize<List<Deck>>(baseline.Json, Options)!;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var raw = await js.InvokeAsync<string?>("spellbookStorage.get", Key);
            List<Deck> current;
            try
            {
                if (raw is null && baseline.Raw is not null)
                    throw new InvalidDataException("Saved decks were removed in another tab. Reload before making new changes.");
                current = raw == baseline.Raw ? JsonSerializer.Deserialize<List<Deck>>(baseline.Json, Options)! :
                    string.IsNullOrWhiteSpace(raw) ? [] : ParseImport(raw);
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                throw new DeckConflictException($"Saved data changed or is unreadable. {ex.Message}", desired);
            }
            var merged = Merge(original, desired, current);
            var mergedJson = SerializeCollection(merged);
            if (!await js.InvokeAsync<bool>("spellbookStorage.compareExchangeDecks", Key, mergedJson, raw))
                continue;

            snapshots.AddOrUpdate(decks, new(mergedJson, mergedJson));
            // Preserve editor object references, and do not replace edits made while awaiting JS.
            if (JsonSerializer.Serialize(decks, Options) == desiredJson)
            {
                var local = decks.ToList();
                decks.Clear();
                foreach (var deck in merged)
                {
                    var match = local.FirstOrDefault(l => l.Id == deck.Id &&
                        JsonSerializer.Serialize(l, Options) == JsonSerializer.Serialize(deck, Options));
                    decks.Add(match ?? deck);
                    if (match is not null) local.Remove(match);
                }
            }
            return;
        }
        throw new DeckConflictException("Other tabs are still saving. Retry after they finish.", desired);
    }

    public async Task RecoverAsync(List<Deck> decks)
    {
        var json = SerializeCollection(decks);
        if (!recoveryAvailable)
            throw new InvalidDataException("Reload and download the damaged data before restoring a backup.");
        if (!await js.InvokeAsync<bool>("spellbookStorage.compareExchangeDecks", Key, json, damagedRaw))
            throw new DeckConflictException("Saved data changed since recovery was opened. Reload before restoring.", ParseImport(json));
        recoveryAvailable = false;
        snapshots.AddOrUpdate(decks, new(json, json));
    }

    public async Task<List<Deck>> ImportAsync(List<Deck> decks, IEnumerable<Deck> imported)
    {
        var candidate = decks.Concat(imported).ToList();
        if (snapshots.TryGetValue(decks, out var baseline))
            snapshots.Add(candidate, baseline);
        await SaveAsync(candidate);
        return candidate;
    }

    private static List<Deck> Merge(List<Deck> original, List<Deck> desired, List<Deck> current)
    {
        static string Json(List<Deck> value) => JsonSerializer.Serialize(value, Options);
        if (Json(current) == Json(original)) return desired;
        if (new[] { original, desired, current }.Any(list => list.Select(d => d.Id).Distinct().Count() != list.Count))
            throw new DeckConflictException("Legacy deck identifiers are ambiguous. Reload before editing this collection.", desired);

        static bool Equal(Deck? a, Deck? b) => JsonSerializer.Serialize(a, Options) == JsonSerializer.Serialize(b, Options);
        var merged = current.ToList();
        foreach (var id in original.Select(d => d.Id).Union(desired.Select(d => d.Id)))
        {
            var before = original.FirstOrDefault(d => d.Id == id);
            var after = desired.FirstOrDefault(d => d.Id == id);
            if (Equal(before, after)) continue;
            var latest = current.FirstOrDefault(d => d.Id == id);
            if (!Equal(before, latest))
            {
                var intent = after is null ? $"Deleting \"{before!.Name}\"" : $"Saving \"{after.Name}\"";
                throw new DeckConflictException($"{intent} conflicts with changes or deletion in another tab. Neither version was overwritten.", desired);
            }
            merged.RemoveAll(d => d.Id == id);
            if (after is not null) merged.Add(after);
        }
        return merged;
    }

    public Task ExportAsync(List<Deck> decks, string? userIdentifier = null) =>
        js.InvokeVoidAsync(
            "spellbookStorage.download",
            DeckBackupFileName.Create(userIdentifier, DeckBackupFileName.CurrentAppVersion(), DateTime.Now),
            JsonSerializer.Serialize(decks, Options)).AsTask();

    public Task<string> ShareAsync(List<Deck> decks) =>
        js.InvokeAsync<string>(
            "spellbookStorage.share",
            DeckBackupFileName.Create(null, DeckBackupFileName.CurrentAppVersion(), DateTime.Now),
            JsonSerializer.Serialize(decks, Options)).AsTask();

    public List<Deck> ParseImport(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidDataException("The deck file is empty.");
        if (Encoding.UTF8.GetByteCount(json) > MaxBackupBytes)
            throw new InvalidDataException("Backup must be smaller than 10 MB.");

        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Expected a JSON array of decks.");

        // JSON deserialization supplies default property values, so inspect the raw document
        // before deserializing to reject omitted required names instead of silently inventing them.
        foreach (var rawDeck in document.RootElement.EnumerateArray())
        {
            if (rawDeck.ValueKind != JsonValueKind.Object ||
                !rawDeck.EnumerateObject().Any(p => string.Equals(p.Name, "name", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Every deck in a backup must specify a name.");
        }

        var data = JsonSerializer.Deserialize<List<Deck>>(json, Options)
            ?? throw new InvalidDataException("Invalid deck file.");

        ValidateCollection(data);
        return data;
    }

    private static void ValidateCollection(List<Deck> decks)
    {
        if (decks.Count > MaxDeckCount)
            throw new InvalidDataException("A backup can contain at most 500 decks.");

        foreach (var deck in decks)
        {
            if (deck is null)
                throw new InvalidDataException("A deck entry is missing.");
            var error = DeckValidation.ValidateLocalDeck(deck);
            if (error is not null)
                throw new InvalidDataException(error);
        }
    }

    private static string SerializeCollection(List<Deck> decks)
    {
        ValidateCollection(decks);
        var json = JsonSerializer.Serialize(decks, Options);
        if (Encoding.UTF8.GetByteCount(json) > MaxBackupBytes)
            throw new InvalidDataException("Backup must be smaller than 10 MB.");
        return json;
    }
}
