using Bunit;

namespace Spellbook.Tests;

internal static class DeckStorageTestInterop
{
    public static void SetupDeckWrites(this BunitContext context)
    {
        context.JSInterop.Setup<bool>("spellbookStorage.compareExchangeDecks", invocation =>
        {
            context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
                .SetResult((string)invocation.Arguments[1]!);
            return true;
        }).SetResult(true);
    }
}
