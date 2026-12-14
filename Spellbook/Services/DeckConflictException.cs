using Spellbook.Models;

namespace Spellbook.Services;

public sealed class DeckConflictException(string message, List<Deck> unsavedDecks) : Exception(message)
{
    public List<Deck> UnsavedDecks { get; } = unsavedDecks;
}
