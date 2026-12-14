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

    public Task<int> SubscribeAsync<T>(DotNetObjectReference<T> target) where T : class =>
        js.InvokeAsync<int>("spellbookStorage.subscribe", Key, target).AsTask();

    public ValueTask UnsubscribeAsync(int subscriptionId) =>
        subscriptionId == 0 ? ValueTask.CompletedTask : js.InvokeVoidAsync("spellbookStorage.unsubscribe", subscriptionId);

    public async Task<List<Deck>> LoadAsync()
    {
        try
        {
            var json = await js.InvokeAsync<string?>("spellbookStorage.get", Key);
            return string.IsNullOrWhiteSpace(json) ? [] : ParseImport(json);
        }
        catch (Exception ex) when (ex is JSException or JsonException or InvalidDataException)
        {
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

    public Task SaveAsync(List<Deck> decks) =>
        js.InvokeVoidAsync("spellbookStorage.set", Key, SerializeCollection(decks)).AsTask();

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
