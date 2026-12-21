using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Spellbook.Layout;
using Spellbook.Models;
using Spellbook.Pages;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class DeckEditorTests
{
    [TestMethod]
    public void EditDecksAndCardsThroughTheRenderedInterface()
    {
        using var context = CreateContext();
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        TestChecks.Contains("Edit one deck", page.Markup);

        page.Find(".editor label input").Change("Modern burn");
        page.Find("select").Change("Modern");
        TestChecks.AreEqual("Modern burn", TestChecks.Single(SavedDecks(context)).Name);
        TestChecks.AreEqual("Modern", TestChecks.Single(SavedDecks(context)).Format);

        page.Find("[aria-label='Quantity']").Change("0");
        Button(page, "Add").Click();
        TestChecks.Empty(TestChecks.Single(SavedDecks(context)).Cards);

        page.Find("[aria-label='Card name']").Change("Lightning Bolt");
        page.Find("[aria-label='Quantity']").Change("4");
        page.Find("[aria-label='Card name']").KeyDown("Enter");
        TestChecks.AreEqual(4, TestChecks.Single(SavedDecks(context)[0].Cards).Quantity);

        page.Find("[aria-label='Card name']").Change(" lightning bolt ");
        page.Find("[aria-label='Quantity']").Change("246");
        Button(page, "Add").Click();
        page.Find("[aria-label='Increase quantity for Lightning Bolt']").Click();
        TestChecks.AreEqual(250, TestChecks.Single(SavedDecks(context)[0].Cards).Quantity);
        page.Find("[aria-label='Decrease quantity for Lightning Bolt']").Click();
        TestChecks.AreEqual(249, TestChecks.Single(SavedDecks(context)[0].Cards).Quantity);

        page.Find("[aria-label='Card name']").Change("Island");
        Button(page, "Add").Click();
        page.Find("[aria-label='Remove Lightning Bolt']").Click();
        TestChecks.AreEqual(1, TestChecks.Single(SavedDecks(context)).CardCount);
    }

    [TestMethod]
    [DataRow(201, 1, "Enter a card name with 1-200 characters.")]
    [DataRow(0, 1, "Enter a card name with 1-200 characters.")]
    [DataRow(6, 0, "Card quantity must be between 1 and 250.")]
    [DataRow(6, 251, "Card quantity must be between 1 and 250.")]
    public void ManualAddRejectsInvalidInputWithoutWritingOrClearingIt(int nameLength, int quantity, string error)
    {
        using var context = CreateContext();
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        var name = new string('N', nameLength);
        page.Find("[aria-label='Card name']").Change(name);
        page.Find("[aria-label='Quantity']").Change(quantity.ToString());

        Button(page, "Add").Click();

        Assert.Contains(error, page.Markup);
        Assert.IsEmpty(context.JSInterop.Invocations["spellbookStorage.set"]);
        Assert.AreEqual(name, page.Find("[aria-label='Card name']").GetAttribute("value") ?? "");
        Assert.AreEqual(quantity.ToString(), page.Find("[aria-label='Quantity']").GetAttribute("value"));
        Assert.IsEmpty(page.FindAll(".card-row"));

        page.Find("[aria-label='Card name']").Change(new string('C', 200));
        page.Find("[aria-label='Quantity']").Change("250");
        Button(page, "Add").Click();
        var saved = TestChecks.Single(SavedDecks(context)[0].Cards);
        Assert.AreEqual(200, saved.Name.Length);
        Assert.AreEqual(250, saved.Quantity);
        Assert.DoesNotContain(error, page.Markup);
    }

    [TestMethod]
    public void ManualAddAtCardLimitAllowsExistingEntryButRejectsNewEntryAndQuantityOverflow()
    {
        var deck = new Deck
        {
            Cards = Enumerable.Range(0, 1000).Select(i => new DeckCard { Name = $"Card {i}" }).ToList()
        };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.HasCount(1000, page.FindAll(".card-row")));
        page.Find("[aria-label='Card name']").Change("One more card");
        Button(page, "Add").Click();
        Assert.Contains("A deck cannot contain more than 1,000 distinct card entries.", page.Markup);
        Assert.IsEmpty(context.JSInterop.Invocations["spellbookStorage.set"]);
        Assert.AreEqual("One more card", page.Find("[aria-label='Card name']").GetAttribute("value"));
        Assert.HasCount(1000, page.FindAll(".card-row"));

        page.Find("[aria-label='Card name']").Change(" card 0 ");
        page.Find("[aria-label='Quantity']").Change("250");
        Button(page, "Add").Click();
        Assert.Contains("The combined card quantity cannot exceed 250.", page.Markup);
        Assert.IsEmpty(context.JSInterop.Invocations["spellbookStorage.set"]);
        Assert.AreEqual(" card 0 ", page.Find("[aria-label='Card name']").GetAttribute("value"));
        Assert.AreEqual("250", page.Find("[aria-label='Quantity']").GetAttribute("value"));

        page.Find("[aria-label='Quantity']").Change("249");
        Button(page, "Add").Click();
        Assert.HasCount(1000, SavedDecks(context)[0].Cards);
        Assert.AreEqual(250, SavedDecks(context)[0].Cards[0].Quantity);
    }

    [TestMethod]
    public async Task InvalidSuggestionDetailsRollBackWithoutWritingAndKeepManualInputForRetry()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true)
            .SetResult([new ScryfallCard { Name = "Island", ManaValue = -1 }]);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        await page.Find("[aria-label='Card name']").TriggerEventAsync("oninput", new ChangeEventArgs { Value = "Is" });
        page.WaitForAssertion(() => Assert.HasCount(1, page.FindAll(".card-suggestion")));
        await page.Find(".card-suggestion").ClickAsync();
        page.Find("[aria-label='Quantity']").Change("4");

        await Button(page, "Add").ClickAsync();

        Assert.Contains("Could not save changes: Card details contain an invalid", page.Markup);
        Assert.IsEmpty(context.JSInterop.Invocations["spellbookStorage.set"]);
        Assert.IsEmpty(page.FindAll(".card-row"));
        Assert.AreEqual("Island", page.Find("[aria-label='Card name']").GetAttribute("value"));
        Assert.AreEqual("4", page.Find("[aria-label='Quantity']").GetAttribute("value"));

        await page.Find("[aria-label='Card name']").TriggerEventAsync("oninput", new ChangeEventArgs { Value = "Island" });
        await Button(page, "Add").ClickAsync();
        var saved = TestChecks.Single(SavedDecks(context)[0].Cards);
        Assert.AreEqual("Island", saved.Name);
        Assert.AreEqual(4, saved.Quantity);
        Assert.IsNull(saved.Details);
    }

    [TestMethod]
    [DataRow("unchanged", "", 1)]
    [DataRow("name", "Forest", 4)]
    [DataRow("quantity", "Island", 7)]
    [DataRow("retyped", "Island", 4)]
    public async Task PendingManualAddPreventsDuplicatesAndPreservesNewerDraft(string edit, string expectedName, int expectedQuantity)
    {
        using var context = CreateContext();
        var storageWrite = context.JSInterop.SetupVoid("spellbookStorage.set", _ => true);
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true).SetResult([]);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.Find("[aria-label='Card name']").Change("Island");
        page.Find("[aria-label='Quantity']").Change("4");

        var pendingAdd = Button(page, "Add").ClickAsync();
        try
        {
            page.WaitForAssertion(() => Assert.HasCount(1, context.JSInterop.Invocations["spellbookStorage.set"]));
            page.Find("[aria-label='Card name']").KeyDown("Enter");
            Assert.HasCount(1, context.JSInterop.Invocations["spellbookStorage.set"]);
            Assert.IsTrue(Button(page, "Add").HasAttribute("disabled"));
            Assert.AreEqual(4, TestChecks.Single(SavedDecks(context)[0].Cards).Quantity);

            if (edit == "name")
                await page.Find("[aria-label='Card name']").TriggerEventAsync("oninput", new ChangeEventArgs { Value = "Forest" });
            else if (edit == "quantity")
                page.Find("[aria-label='Quantity']").Change("7");
            else if (edit == "retyped")
            {
                page.Find("[aria-label='Quantity']").Input("5");
                page.Find("[aria-label='Quantity']").Input("4");
            }
        }
        finally
        {
            storageWrite.SetVoidResult();
            await pendingAdd;
        }

        Assert.AreEqual(expectedName, page.Find("[aria-label='Card name']").GetAttribute("value"));
        Assert.AreEqual(expectedQuantity.ToString(), page.Find("[aria-label='Quantity']").GetAttribute("value"));
        Assert.IsFalse(Button(page, "Add").HasAttribute("disabled"));
        Assert.AreEqual(4, TestChecks.Single(SavedDecks(context)[0].Cards).Quantity);

        if (edit != "unchanged")
        {
            await Button(page, "Add").ClickAsync();
            var cards = SavedDecks(context)[0].Cards;
            Assert.AreEqual(edit == "name" ? 4 : 4 + expectedQuantity, cards.Single(card => card.Name == "Island").Quantity);
            if (edit == "name")
                Assert.AreEqual(4, cards.Single(card => card.Name == "Forest").Quantity);
        }
    }

    [TestMethod]
    public void FailedDeckListSaveDoesNotChangeTheLiveCollection()
    {
        var existing = new Deck { Name = "Existing" };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { existing }));
        context.JSInterop.Setup<string[]?>("spellbookTheme.load", _ => true).SetResult(null);
        context.JSInterop.Setup<int>("spellbookStorage.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookStorage.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true)
            .SetException(new JSException("Quota exceeded"));
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Deck-list import and export", page.Markup));
        var transfer = page.FindComponent<Spellbook.Components.DeckListTransfer>();
        transfer.Find("textarea").Change("1 Island");
        transfer.FindAll("button").Single(button => button.TextContent == "Review deck list").Click();
        transfer.Find("input[type=checkbox]").Change(true);

        transfer.FindAll("button").Single(button => button.TextContent == "Import reviewed deck").Click();

        TestChecks.Contains("Could not save the imported deck", transfer.Markup);
        TestChecks.Contains("Review: Imported deck", transfer.Markup);
        TestChecks.IsFalse(transfer.FindAll("button").Single(button => button.TextContent == "Import reviewed deck").HasAttribute("disabled"));
        TestChecks.AreEqual("1 Island", transfer.Find("textarea").GetAttribute("value"));
        TestChecks.AreEqual("Existing", TestChecks.Single(ReadDecks(context.Services.GetRequiredService<InitialDeckStorage>().Json)).Name);
        var attemptedSave = JsonSerializer.Deserialize<List<Deck>>(
            TestChecks.IsType<string>(TestChecks.Single(context.JSInterop.Invocations["spellbookStorage.set"]).Arguments[1]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        TestChecks.AreEqual(["Existing", "Imported deck"], attemptedSave.Select(deck => deck.Name));
    }

    [TestMethod]
    public void DeckEditorReloadsAndReportsLimitWhenSaveExceedsMaxBackupSize()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var filler = new string('X', 160);
        var typeFiller = new string('T', 400);
        var target = new Deck { Name = "Editable Target", Cards = [new DeckCard { Name = "Island", Quantity = 1 }] };
        var nearLimitDecks = new List<Deck> { target };
        var fullDeck = () => new Deck
        {
            Name = $"Near Limit {nearLimitDecks.Count}",
            Cards = Enumerable.Range(0, 1000).Select(c => new DeckCard
            {
                Name = $"Card-{nearLimitDecks.Count:D2}-{c:D4}-{filler}",
                Quantity = 1,
                Details = new CardDetails { TypeLine = typeFiller, ManaCost = "{1}{W}" }
            }).ToList()
        };
        // Compute deck count dynamically so the fixture works identically on Linux (LF) and Windows (CRLF).
        var oneDeckBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new[] { fullDeck() }, options));
        var fullCount = (DeckStore.MaxBackupBytes - 100_000) / oneDeckBytes;
        for (var d = 0; d < fullCount; d++) nearLimitDecks.Add(fullDeck());

        var currentBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(nearLimitDecks, options));
        var sampleCardBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new DeckCard
        {
            Name = $"Pad-0000-{filler}",
            Quantity = 1,
            Details = new CardDetails { TypeLine = typeFiller, ManaCost = "{1}{W}" }
        }, options)) + 60;
        var padDecks = new List<Deck>();
        while (DeckStore.MaxBackupBytes - currentBytes > 5_000)
        {
            var padDeck = new Deck { Name = $"Padding Deck {nearLimitDecks.Count}" };
            nearLimitDecks.Add(padDeck);
            padDecks.Add(padDeck);
            var batch = Math.Clamp((DeckStore.MaxBackupBytes - currentBytes - 2_000) / sampleCardBytes, 1, 990);
            for (var c = 0; c < batch; c++)
            {
                padDeck.Cards.Add(new DeckCard
                {
                    Name = $"Pad-{nearLimitDecks.Count}-{c:D4}-{filler}",
                    Quantity = 1,
                    Details = new CardDetails { TypeLine = typeFiller, ManaCost = "{1}{W}" }
                });
            }
            currentBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(nearLimitDecks, options));
            while (currentBytes > DeckStore.MaxBackupBytes && padDeck.Cards.Count > 0)
            {
                padDeck.Cards.RemoveAt(padDeck.Cards.Count - 1);
                currentBytes = System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(nearLimitDecks, options));
            }
            if (batch == 1) break;
        }
        // Fine-tune existing padding cards' TypeLine (400 -> up to 500 chars) to hit MaxBackupBytes exactly.
        var finalSerialized = JsonSerializer.Serialize(nearLimitDecks, options);
        foreach (var card in padDecks.SelectMany(deck => deck.Cards))
        {
            var gap = DeckStore.MaxBackupBytes - System.Text.Encoding.UTF8.GetByteCount(finalSerialized);
            if (gap <= 0) break;
            var add = Math.Min(gap, 500 - card.Details!.TypeLine!.Length);
            if (add <= 0) continue;
            card.Details.TypeLine += new string('L', add);
            finalSerialized = JsonSerializer.Serialize(nearLimitDecks, options);
        }
        TestChecks.AreEqual(DeckStore.MaxBackupBytes, System.Text.Encoding.UTF8.GetByteCount(finalSerialized));

        using var context = CreateContext(finalSerialized);
        var page = context.Render<Home>(p => p.Add(c => c.DeckId, target.Id));
        page.WaitForAssertion(() => TestChecks.Contains("Editable Target", page.Markup));

        page.Find("[aria-label='Card name']").Change("Overflow-" + new string('Z', 190));
        Button(page, "Add").Click();

        TestChecks.Contains("Could not save changes: Backup must be smaller than 10 MB.", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.set"]);
        TestChecks.AreEqual(1, page.FindAll(".card-row").Count);
        Assert.AreEqual("Overflow-" + new string('Z', 190), page.Find("[aria-label='Card name']").GetAttribute("value"));
        Assert.AreEqual("1", page.Find("[aria-label='Quantity']").GetAttribute("value"));
    }

    [TestMethod]
    public void DeckEditorSaveFailureGatesRenameDeleteVideoAndScannedCardSuccessAndEntersRecoveryWhenReloadFails()
    {
        var deck = new Deck { Name = "Save Failure Deck", Cards = [new DeckCard { Name = "Island", Quantity = 1 }] };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true)
            .SetException(new JSException("Quota exceeded"));
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetResult(new ScryfallCard { Name = "Plains", ManaValue = 0, TypeLine = "Basic Land", Colors = [] });
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        context.JSInterop.SetupVoid("spellbookMedia.releaseVideo", _ => true).SetVoidResult();
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true)
            .SetResult(JsonDocument.Parse("""{"cancelled":false,"frames":[{"time":0.5,"text":"Sol Ring","sampleIndex":0}]}""").RootElement);

        var page = context.Render<Home>(p => p.Add(c => c.DeckId, deck.Id));
        page.WaitForAssertion(() => TestChecks.Contains("Save Failure Deck", page.Markup));

        // SaveCardName must not report success when Persist fails.
        page.Find("button[aria-label='Edit card name for Island']").Click();
        page.Find("input[aria-label='New card name for Island']").Input("Plains");
        page.Find("button[aria-label='Save card name for Island']").Click();
        TestChecks.Contains("Could not save changes: Quota exceeded", page.Markup);
        TestChecks.DoesNotContain("Card name verified and saved.", page.Markup);

        // DeleteDeck must not navigate away when Persist fails.
        page.Find("button[aria-label='Delete deck']").Click();
        Button(page, "Confirm delete").Click();
        TestChecks.Contains("Could not save changes: Quota exceeded", page.Markup);
        TestChecks.Contains("Save Failure Deck", page.Markup);

        // AddVideoCandidates must keep reviewed candidates and not report success when Persist fails.
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "clip.mov", contentType: "video/quicktime"));
        page.WaitForAssertion(() => TestChecks.Single(page.FindAll("#card-video-preview")));
        Button(page, "Scan video for cards").Click();
        page.WaitForAssertion(() => TestChecks.Contains("Review cards found in video", page.Markup));
        Button(page, "Add reviewed cards").Click();
        TestChecks.Contains("Could not save changes: Quota exceeded", page.Markup);
        TestChecks.Contains("Review cards found in video", page.Markup);
        TestChecks.DoesNotContain("Reviewed video cards were added", page.Markup);

        // ConfirmScannedCard must not report success when AddCard/Persist fails.
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "card.png", contentType: "image/png"));
        page.WaitForAssertion(() => TestChecks.Single(page.FindAll(".scan-preview")));
        page.Find("[aria-label='Name from photo']").Change("Sol Ring");
        Button(page, "Add confirmed card").Click();
        TestChecks.Contains("Could not save changes: Quota exceeded", page.Markup);
        TestChecks.DoesNotContain("Confirmed card added", page.Markup);

        // When browser storage also becomes unreadable during rollback, enter loadFailed and expose Settings recovery.
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetException(new JSException("Storage unavailable"));
        page.Find("[aria-label='Card name']").Change("Forest");
        Button(page, "Add").Click();
        TestChecks.Contains("Saved decks could not be loaded.", page.Markup);
        TestChecks.AreEqual("/settings", page.Find("a[href='/settings']").GetAttribute("href"));
    }

    [TestMethod]
    public void EmptySettingsCanImportDeckListAndKeepsItInTheLocalCollection()
    {
        using var context = CreateContext("[]");
        context.JSInterop.Setup<string[]?>("spellbookTheme.load", _ => true).SetResult(null);
        context.JSInterop.Setup<int>("spellbookStorage.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookStorage.unsubscribe", _ => true).SetVoidResult();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Deck-list import and export", page.Markup));
        TestChecks.Contains("<h2 id=\"deck-list-import-heading\">Import</h2>", page.Markup);
        TestChecks.Single(page.FindAll("section[aria-labelledby='deck-list-import-heading'] .decklist-transfer textarea[aria-label='Deck list']"));

        var transfer = page.FindComponent<Spellbook.Components.DeckListTransfer>();
        transfer.Find("textarea").Change("4 Lightning Bolt");
        transfer.FindAll("button").Single(button => button.TextContent == "Review deck list").Click();
        transfer.Find("input[type=checkbox]").Change(true);
        transfer.FindAll("button").Single(button => button.TextContent == "Import reviewed deck").Click();

        var imported = TestChecks.Single(SavedDecks(context));
        TestChecks.AreEqual("Imported deck", imported.Name);
        TestChecks.AreEqual(4, TestChecks.Single(imported.Cards).Quantity);
        TestChecks.Contains("Deck list imported as a new deck.", transfer.Markup);
    }

    [TestMethod]
    public void DamagedStorageInEditorDirectsToSettingsWithoutOverwritingOrDuplicatingControls()
    {
        using var context = CreateContext("not json");
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Saved decks could not be loaded.", page.Markup));

        TestChecks.AreEqual("/settings", page.Find("a[href='/settings']").GetAttribute("href"));
        TestChecks.Empty(page.FindComponents<InputFile>());
        TestChecks.DoesNotContain("Download raw saved data", page.Markup);
        TestChecks.DoesNotContain("Restore JSON backup", page.Markup);
        TestChecks.DoesNotContain(context.JSInterop.Invocations.Select(call => call.Identifier), "spellbookStorage.set");
    }

    [TestMethod]
    public void LocalPhotoPreviewRequiresUserConfirmationBeforeAddingToDeck()
    {
        using var context = CreateContext();
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));

        var media = page.FindComponents<InputFile>()[0];
        media.UploadFiles(InputFileContent.CreateFromBinary([1, 2, 3, 4], "card.jpg", contentType: "image/jpeg"));

        TestChecks.Contains("Selected: card.jpg", page.Markup);
        TestChecks.AreEqual("data:image/jpeg;base64,AQIDBA==", page.Find(".scan-preview").GetAttribute("src"));
        TestChecks.Empty(SavedDecks(context)[0].Cards);

        page.Find("[aria-label='Name from photo']").Change("Lightning Bolt");
        Button(page, "Add confirmed card").Click();
        TestChecks.AreEqual("Lightning Bolt", TestChecks.Single(SavedDecks(context)[0].Cards).Name);
        TestChecks.AreEqual(1, TestChecks.Single(SavedDecks(context)[0].Cards).Quantity);

        Button(page, "Clear photo").Click();
        TestChecks.Empty(page.FindAll(".scan-preview"));
        TestChecks.DoesNotContain("Selected: card.jpg", page.Markup);
    }

    [TestMethod]
    public void PhotoOcrRequiresReviewAndNeverAddsCardWithoutConfirmation()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<JsonElement>("spellbookMedia.recognizeDetailed", _ => true)
            .SetResult(JsonSerializer.SerializeToElement(new
            {
                text = "Lightning Bolt\nInstant\nDeal 3 damage",
                segments = Array.Empty<object>()
            }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "bolt.png", contentType: "image/png"));
        Button(page, "Recognize text on device").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("Lightning Bolt", page.Find("[aria-label='Name from photo']").GetAttribute("value")));
        TestChecks.Contains("Deal 3 damage", page.Markup);
        TestChecks.Empty(SavedDecks(context)[0].Cards);

        page.Find("[aria-label='Name from photo']").Change(" ");
        Button(page, "Add confirmed card").Click();
        TestChecks.Contains("Enter a valid card name", page.Markup);
        TestChecks.Empty(SavedDecks(context)[0].Cards);

        page.Find("[aria-label='Name from photo']").Change("Lightning Bolt");
        Button(page, "Add confirmed card").Click();
        TestChecks.AreEqual("Lightning Bolt", TestChecks.Single(SavedDecks(context)[0].Cards).Name);
    }

    [TestMethod]
    public void PhotoOcrUsesTitleRowEvidenceAndKeepsArtistFootersOutOfSuggestions()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<JsonElement>("spellbookMedia.recognizeDetailed", _ => true)
            .SetResult(JsonSerializer.SerializeToElement(new
            {
                text = "Cloudhoof Kirin\nIllus. Chris Rahn\nChris Rahn",
                segments = new object[]
                {
                    new { text = "Cloudhoof Kirin", confidence = 95, isLikelyTitleRow = true, height = 24 },
                    new { text = "Illus. Chris Rahn", confidence = 99, isLikelyTitleRow = false, height = 10 },
                    new { text = "Chris Rahn", confidence = 99, isLikelyTitleRow = false, height = 10 }
                }
            }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "card.png", contentType: "image/png"));

        Button(page, "Recognize text on device").Click();

        page.WaitForAssertion(() =>
            TestChecks.AreEqual("Cloudhoof Kirin", page.Find("[aria-label='Name from photo']").GetAttribute("value")));
        TestChecks.Contains("Chris Rahn", page.Markup);
        TestChecks.Empty(SavedDecks(context)[0].Cards);
    }

    [TestMethod]
    public void NativeVideoFrameAndHeicFlowRequireExplicitConfirmation()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:local-video");
        context.JSInterop.Setup<string>("spellbookMedia.captureFrame", _ => true)
            .SetResult("data:image/jpeg;base64,AQID");
        context.JSInterop.Setup<string>("spellbookMedia.convertHeic", _ => true)
            .SetResult("data:image/jpeg;base64,BAUG");
        context.JSInterop.SetupVoid("spellbookMedia.releaseVideo", _ => true).SetVoidResult();

        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        var media = page.FindComponents<InputFile>()[0];

        media.UploadFiles(InputFileContent.CreateFromBinary([1, 2], "movie.mov", contentType: "video/quicktime"));
        page.WaitForAssertion(() => TestChecks.AreEqual("blob:local-video",
            page.Find("#card-video-preview").GetAttribute("src")));
        TestChecks.Empty(page.FindAll(".scan-preview"));
        Button(page, "Capture selected video frame").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("data:image/jpeg;base64,AQID",
            page.Find(".scan-preview").GetAttribute("src")));
        TestChecks.Empty(SavedDecks(context)[0].Cards);

        media.UploadFiles(InputFileContent.CreateFromBinary([3, 4], "photo.heic", contentType: "image/heic"));
        page.WaitForAssertion(() => TestChecks.AreEqual("data:image/jpeg;base64,BAUG",
            page.Find(".scan-preview").GetAttribute("src")));
        TestChecks.Empty(page.FindAll("#card-video-preview"));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
        page.Find("[aria-label='Name from photo']").Change("Avacyn, Angel of Hope");
        Button(page, "Add confirmed card").Click();
        TestChecks.AreEqual("Avacyn, Angel of Hope", TestChecks.Single(SavedDecks(context)[0].Cards).Name);
    }

    [TestMethod]
    public void AutomaticVideoScanDeduplicatesAdjacentFramesAndRequiresReviewBeforeAdding()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:local-video");
        context.JSInterop.Setup<System.Text.Json.JsonElement>("spellbookMedia.scanVideo", _ => true)
            .SetResult(JsonDocument.Parse("""{"frames":[{"time":0,"text":"Lightning Bolt\n{R}"},{"time":0.75,"text":"Lightning Bolt\n{R}"},{"time":1.5,"text":"Island\nBasic Land"}],"cancelled":false}""").RootElement);
        context.JSInterop.SetupVoid("spellbookMedia.releaseVideo", _ => true).SetVoidResult();

        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "clip.mov", contentType: "video/quicktime"));
        page.WaitForAssertion(() => TestChecks.AreEqual(1, page.FindAll("#card-video-preview").Count));

        Button(page, "Scan video for cards").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual(2, page.FindAll(".video-candidate").Count));
        TestChecks.Contains("Lightning Bolt", page.Markup);
        TestChecks.Contains("Stack estimate unavailable · enter quantity manually", page.Markup);
        TestChecks.Empty(SavedDecks(context)[0].Cards);

        page.FindAll(".video-candidate input[type=number]")[0].Change("3");
        Button(page, "Add reviewed cards").Click();
        TestChecks.AreEqual(2, SavedDecks(context)[0].Cards.Count);
        TestChecks.AreEqual(3, SavedDecks(context)[0].Cards.Single(c => c.Name == "Lightning Bolt").Quantity);
    }

    [TestMethod]
    public void PhotoPickerRejectsUnsupportedOrOversizedMediaWithoutChangingDeck()
    {
        using var context = CreateContext();
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        var media = page.FindComponents<InputFile>()[0];

        media.UploadFiles(InputFileContent.CreateFromBinary([1, 2], "unsupported.xyz", contentType: "application/octet-stream"));
        TestChecks.Contains("Select a JPEG, PNG", page.Markup);
        TestChecks.Empty(page.FindAll(".scan-preview"));

        media.UploadFiles(InputFileContent.CreateFromBinary(new byte[6_000_001], "big.jpg", contentType: "image/jpeg"));
        TestChecks.Contains("Photo exceeds 6 MB", page.Markup);
        TestChecks.Empty(page.FindAll(".scan-preview"));

        media.UploadFiles(InputFileContent.CreateFromBinary([1, 2], "valid.webp", contentType: "image/webp"));
        TestChecks.Single(page.FindAll(".scan-preview"));
        media.UploadFiles(InputFileContent.CreateFromBinary(new byte[20_000_001], "oversize.heic", contentType: "image/heic"));
        TestChecks.Contains("HEIC exceeds the 20 MB", page.Markup);
        TestChecks.Empty(page.FindAll(".scan-preview"));

        // Unused oversized HEIC must not reject a separately selected valid JPEG.
        media.UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "valid.jpg", contentType: "image/jpeg"),
            InputFileContent.CreateFromBinary(new byte[20_000_001], "unused.heic", contentType: "image/heic"));
        page.WaitForAssertion(() => TestChecks.AreEqual("data:image/jpeg;base64,AQI=",
            page.Find(".scan-preview").GetAttribute("src")));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
    }

    [TestMethod]
    public void InvalidHeicConversionAndVideoPrepareLeaveLocalDeckUnchanged()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<string>("spellbookMedia.convertHeic", _ => true).SetResult("not-jpeg");
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("not-blob");
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        var picker = page.FindComponents<InputFile>()[0];

        picker.UploadFiles(InputFileContent.CreateFromBinary([1, 2], "card.heic", contentType: "image/heic"));
        page.WaitForAssertion(() => TestChecks.Contains("Media could not be processed locally", page.Markup));
        TestChecks.Empty(page.FindAll(".scan-preview"));

        picker.UploadFiles(InputFileContent.CreateFromBinary([1, 2], "movie.mov", contentType: "video/quicktime"));
        page.WaitForAssertion(() => TestChecks.Contains("Media could not be processed locally", page.Markup));
        TestChecks.Empty(page.FindAll("#card-video-preview"));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
    }

    [TestMethod]
    public void InvalidVideoFrameCaptureCanBeRetriedWithoutAddingCard()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:review");
        context.JSInterop.Setup<string>("spellbookMedia.captureFrame", _ => true).SetResult("not-jpeg");
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "movie.mov", contentType: "video/quicktime"));
        page.WaitForAssertion(() => TestChecks.Single(page.FindAll("#card-video-preview")));
        Button(page, "Capture selected video frame").Click();
        page.WaitForAssertion(() => TestChecks.Contains("Could not capture this frame", page.Markup));
        TestChecks.Empty(page.FindAll(".scan-preview"));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
    }

    [TestMethod]
    public void OcrWithNoUsableTitleAllowsManualCorrection()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<JsonElement>("spellbookMedia.recognizeDetailed", _ => true)
            .SetResult(JsonSerializer.SerializeToElement(new { text = "\n ", segments = Array.Empty<object>() }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "blur.jpg", contentType: "image/jpeg"));
        Button(page, "Recognize text on device").Click();
        page.WaitForAssertion(() => TestChecks.Contains("Enter the card name yourself", page.Markup));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
        page.Find("[aria-label='Name from photo']").Change("Island");
        Button(page, "Add confirmed card").Click();
        TestChecks.AreEqual("Island", TestChecks.Single(SavedDecks(context)[0].Cards).Name);
    }

    [TestMethod]
    public void SavedCardTitleCanBeEditedAndInvalidNamesAreRejected()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetResult(new ScryfallCard { Name = "New title", ManaCost = "{1}{U}" });
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.Find("[aria-label='Card name']").Change("Old title");
        Button(page, "Add").Click();

        var row = page.Find(".card-row");
        TestChecks.Empty(row.QuerySelectorAll("input[aria-label^='New card name for']"));
        row.QuerySelector("button[aria-label='Edit card name for Old title']")!.Click();
        row.QuerySelector("input[aria-label='New card name for Old title']")!.Input("  New title  ");
        row.QuerySelector("button[aria-label='Save card name for Old title']")!.Click();
        TestChecks.Contains("Card name verified and saved", page.Markup);
        TestChecks.AreEqual("New title", row.QuerySelector(".visual-card-info a")!.TextContent);
        TestChecks.AreEqual("New title", TestChecks.Single(SavedDecks(context)[0].Cards).Name);
        TestChecks.AreEqual("{1}{U}", TestChecks.Single(SavedDecks(context)[0].Cards).Details!.ManaCost);

        row.QuerySelector("button[aria-label='Edit card name for New title']")!.Click();
        row.QuerySelector("input[aria-label='New card name for New title']")!.Input("   ");
        row.QuerySelector("button[aria-label='Save card name for New title']")!.Click();
        TestChecks.Contains("Enter a card name", page.Markup);
        TestChecks.AreEqual("New title", TestChecks.Single(SavedDecks(context)[0].Cards).Name);
        row.QuerySelector("button[aria-label='Cancel card name edit for New title']")!.Click();
        TestChecks.Empty(row.QuerySelectorAll("input[aria-label^='New card name for']"));
    }

    [TestMethod]
    public async Task RenameRechecksCanonicalDuplicatesAfterLookupCompletes()
    {
        var deck = new Deck
        {
            Name = "Test deck",
            Cards = [new DeckCard { Name = "Known card", Section = "Main", Quantity = 2 }]
        };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        var delayedJs = new DelayedExactJsRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(delayedJs);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Known card", page.Markup));

        page.Find("button[aria-label='Edit card name for Known card']").Click();
        page.Find("input[aria-label='New card name for Known card']").Input("An alias");
        var save = page.Find("button[aria-label='Save card name for Known card']").ClickAsync();
        await delayedJs.LookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await page.InvokeAsync(() =>
        {
            page.Find("[aria-label='Card name']").Change("Canonical card");
            Button(page, "Add").Click();
        });
        delayedJs.Complete(new ScryfallCard { Name = "Canonical card", Colors = ["U"] });
        await save;

        TestChecks.Contains("already exists in this section", page.Markup);
        var saved = SavedDecks(context)[0].Cards;
        TestChecks.AreEqual(2, saved.Count);
        TestChecks.Contains(saved, card => card.Name == "Known card" && card.Quantity == 2);
        TestChecks.Contains(saved, card => card.Name == "Canonical card" && card.Quantity == 1);
    }

    [TestMethod]
    public void VerifiedColorlessCardsReplaceStaleColorsAndMarkNewCardsColorless()
    {
        var deck = new Deck
        {
            Name = "Test deck",
            Cards = [new DeckCard { Name = "Old name", Details = new CardDetails { Colors = "W" } }]
        };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetResult(new ScryfallCard { Name = "Colorless card", ManaValue = 3, TypeLine = "Artifact" });
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true)
            .SetResult([new ScryfallCard { Name = "Colorless artifact", ManaValue = 2, TypeLine = "Artifact" }]);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Old name", page.Markup));

        page.Find("button[aria-label='Edit card name for Old name']").Click();
        page.Find("input[aria-label='New card name for Old name']").Input("Colorless card");
        page.Find("button[aria-label='Save card name for Old name']").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("C", SavedDecks(context)[0].Cards[0].Details!.Colors));

        var search = page.Find("[aria-label='Card name']");
        search.Input("Colorless artifact");
        page.WaitForAssertion(() => TestChecks.Single(page.FindAll("[role='option']")));
        search.KeyDown("Enter");
        Button(page, "Add").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("C", SavedDecks(context)[0].Cards.Single(card => card.Name == "Colorless artifact").Details!.Colors));
    }

    [TestMethod]
    public void UnverifiableCardNameDoesNotReplaceTheSavedName()
    {
        var original = new Deck { Name = "Test deck", Cards = [new DeckCard { Name = "Known card", Quantity = 2 }] };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { original }));
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true).SetResult(null);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Known card", page.Markup));

        var row = page.Find(".card-row");
        row.QuerySelector("button[aria-label='Edit card name for Known card']")!.Click();
        row.QuerySelector("input[aria-label='New card name for Known card']")!.Input("Unverifiable card");
        row.QuerySelector("button[aria-label='Save card name for Known card']")!.Click();

        TestChecks.Contains("No exact Scryfall card match", page.Markup);
        TestChecks.AreEqual("Known card", TestChecks.Single(SavedDecks(context)[0].Cards).Name);
        TestChecks.AreEqual(2, TestChecks.Single(SavedDecks(context)[0].Cards).Quantity);
    }

    [TestMethod]
    public void CardNameEditorHandlesUnchangedDuplicateAndLookupFailure()
    {
        var deck = new Deck
        {
            Name = "Test deck",
            Cards = [new DeckCard { Name = "Known card" }, new DeckCard { Name = "Another card" }]
        };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetException(new JSException("Network unavailable"));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Known card", page.Markup));

        var edit = page.Find("button[aria-label='Edit card name for Known card']");
        edit.Click();
        page.Find("input[aria-label='New card name for Known card']").Input("Known card");
        page.Find("button[aria-label='Save card name for Known card']").Click();
        TestChecks.Empty(page.FindAll("input[aria-label^='New card name for']"));

        page.Find("button[aria-label='Edit card name for Known card']").Click();
        page.Find("input[aria-label='New card name for Known card']").Input("Another card");
        page.Find("button[aria-label='Save card name for Known card']").Click();
        TestChecks.Contains("already exists in this section", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookScryfall.exact"]);

        page.Find("input[aria-label='New card name for Known card']").Input("Unverified during outage");
        page.Find("button[aria-label='Save card name for Known card']").Click();
        TestChecks.Contains("Scryfall could not verify this name", page.Markup);
        TestChecks.AreEqual("Known card", ReadDecks(context.Services.GetRequiredService<InitialDeckStorage>().Json)[0].Cards[0].Name);
    }

    [TestMethod]
    public void CardSuggestionsSupportKeyboardScrollingAndSaveVisualCardMetadata()
    {
        var existingDeck = new Deck { Name = "Test deck", Cards = [new DeckCard { Name = "Island" }] };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { existingDeck }));
        var cards = new[]
        {
            new ScryfallCard { Name = "Angel of Hope", ManaCost = "{4}{W}{W}", ManaValue = 6, TypeLine = "Creature", Colors = ["W"] },
            new ScryfallCard { Name = "Baneslayer Angel", ManaCost = "{W}{U}{B}{R}{G}{C}{2}{100000}", ManaValue = 5, TypeLine = "Creature", Colors = ["W"], ImageUrl = "https://cards.scryfall.io/small/front/a/b/angel.jpg" }
        };
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true).SetResult(cards);
        context.JSInterop.SetupVoid("spellbookScryfall.scrollSuggestionIntoView", _ => true).SetVoidResult();
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));

        var search = page.Find("[aria-label='Card name']");
        TestChecks.AreEqual("combobox", search.GetAttribute("role"));
        search.Input("Angel");
        page.WaitForAssertion(() => TestChecks.AreEqual(2, page.FindAll("[role='option']").Count));
        TestChecks.AreEqual("card-suggestion-0", search.GetAttribute("aria-activedescendant"));
        search.KeyDown("ArrowUp");
        page.WaitForAssertion(() => TestChecks.AreEqual("card-suggestion-0", search.GetAttribute("aria-activedescendant")));
        search.KeyDown("Escape");
        TestChecks.Empty(page.FindAll("[role='option']"));
        TestChecks.AreEqual("false", search.GetAttribute("aria-expanded"));
        search.Input("Angel");
        page.WaitForAssertion(() => TestChecks.AreEqual(2, page.FindAll("[role='option']").Count));
        search.KeyDown("ArrowDown");
        page.WaitForAssertion(() => TestChecks.AreEqual("card-suggestion-1", search.GetAttribute("aria-activedescendant")));
        TestChecks.AreEqual("true", page.Find("#card-suggestion-1").GetAttribute("aria-selected"));
        TestChecks.AreEqual(2, context.JSInterop.Invocations["spellbookScryfall.scrollSuggestionIntoView"].Count);

        search.KeyDown("Enter");
        TestChecks.AreEqual("Baneslayer Angel", search.GetAttribute("value"));
        Button(page, "Add").Click();
        var saved = TestChecks.Single(SavedDecks(context)[0].Cards.Where(card => card.Name == "Baneslayer Angel"));
        TestChecks.AreEqual("Baneslayer Angel", saved.Name);
        TestChecks.AreEqual("{W}{U}{B}{R}{G}{C}{2}{100000}", saved.Details!.ManaCost);
        TestChecks.AreEqual("https://cards.scryfall.io/small/front/a/b/angel.jpg", saved.Details.ImageUrl);
        TestChecks.AreEqual(5d, saved.Details.ManaValue);
        TestChecks.AreEqual("Card image for Baneslayer Angel", page.Find(".visual-card-art").GetAttribute("alt"));
        TestChecks.AreEqual(8, page.FindAll(".mana-symbol").Count);
        TestChecks.AreEqual("…", page.FindAll(".mana-symbol").Last().TextContent);
        TestChecks.Single(page.FindAll(".visual-card-fallback"));

        Button(page, "List").Click();
        TestChecks.Contains("list-mode", page.Find(".card-rows").GetAttribute("class") ?? "");
        TestChecks.Empty(page.FindAll(".visual-card-art"));
        Button(page, "Visual").Click();
        TestChecks.Contains("visual-mode", page.Find(".card-rows").GetAttribute("class") ?? "");
        TestChecks.AreEqual(2, page.FindAll(".visual-card-art").Count);
    }

    [TestMethod]
    public void ListAndVisualModesPreserveUnsavedEditsExposePressedStateAndFallBackOnFailedImages()
    {
        var deck = new Deck
        {
            Name = "Visual acceptance deck",
            Cards =
            [
                new DeckCard
                {
                    Name = "Avacyn, Angel of Hope",
                    Quantity = 2,
                    Section = "Main",
                    Details = new CardDetails
                    {
                        ManaCost = "{5}{W}{W}{W}",
                        ImageUrl = "https://cards.scryfall.io/small/front/a/b/avacyn.jpg"
                    }
                },
                new DeckCard
                {
                    Name = "Path to Exile",
                    Quantity = 3,
                    Section = "Sideboard"
                }
            ]
        };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Avacyn, Angel of Hope", page.Markup));

        var listButton = Button(page, "List");
        var visualButton = Button(page, "Visual");
        TestChecks.AreEqual("button", listButton.GetAttribute("type"));
        TestChecks.AreEqual("button", visualButton.GetAttribute("type"));
        TestChecks.AreEqual("false", listButton.GetAttribute("aria-pressed"));
        TestChecks.AreEqual("true", visualButton.GetAttribute("aria-pressed"));

        var cardImage = TestChecks.Single(page.FindAll("img.visual-card-art"));
        TestChecks.AreEqual("Card image for Avacyn, Angel of Hope", cardImage.GetAttribute("alt"));
        TestChecks.AreEqual("https://cards.scryfall.io/small/front/a/b/avacyn.jpg", cardImage.GetAttribute("src"));
        TestChecks.AreEqual("no-referrer", cardImage.GetAttribute("referrerpolicy"));
        TestChecks.Single(page.FindAll(".visual-card-fallback"));
        TestChecks.Contains("Sideboard", page.Markup);

        page.Find("[aria-label='Card name']").Change("Sol Ring");
        page.Find("button[aria-label='Edit card name for Avacyn, Angel of Hope']").Click();
        page.Find("input[aria-label='New card name for Avacyn, Angel of Hope']").Input("Unsaved draft name");

        Button(page, "List").Click();
        TestChecks.AreEqual("true", Button(page, "List").GetAttribute("aria-pressed"));
        TestChecks.AreEqual("false", Button(page, "Visual").GetAttribute("aria-pressed"));
        TestChecks.Contains("list-mode", page.Find(".card-rows").GetAttribute("class") ?? "");
        TestChecks.Empty(page.FindAll(".visual-card-art"));
        TestChecks.AreEqual("Sol Ring", page.Find("[aria-label='Card name']").GetAttribute("value"));
        TestChecks.AreEqual("Unsaved draft name", page.Find("input[aria-label='New card name for Avacyn, Angel of Hope']").GetAttribute("value"));
        TestChecks.Contains("Path to Exile", page.Markup);
        TestChecks.Contains("Sideboard", page.Markup);
        TestChecks.AreEqual(["2", "3"], page.FindAll(".card-row strong[aria-label='Quantity']").Select(el => el.TextContent));

        Button(page, "Visual").Click();
        TestChecks.AreEqual("false", Button(page, "List").GetAttribute("aria-pressed"));
        TestChecks.AreEqual("true", Button(page, "Visual").GetAttribute("aria-pressed"));
        TestChecks.Contains("visual-mode", page.Find(".card-rows").GetAttribute("class") ?? "");
        TestChecks.AreEqual("Sol Ring", page.Find("[aria-label='Card name']").GetAttribute("value"));
        TestChecks.AreEqual("Unsaved draft name", page.Find("input[aria-label='New card name for Avacyn, Angel of Hope']").GetAttribute("value"));

        page.Find("img.visual-card-art").Error();
        TestChecks.Empty(page.FindAll("img.visual-card-art"));
        TestChecks.AreEqual(2, page.FindAll(".visual-card-fallback").Count);
        TestChecks.AreEqual("Unsaved draft name", page.Find("input[aria-label='New card name for Avacyn, Angel of Hope']").GetAttribute("value"));
        TestChecks.AreEqual(["2", "3"], page.FindAll(".card-row strong[aria-label='Quantity']").Select(el => el.TextContent));

        Button(page, "List").Click();
        Button(page, "Visual").Click();
        TestChecks.Empty(page.FindAll("img.visual-card-art"));
        TestChecks.AreEqual(2, page.FindAll(".visual-card-fallback").Count);
        page.Find("button[aria-label='Retry card image for Avacyn, Angel of Hope']").Click();
        TestChecks.AreEqual("https://cards.scryfall.io/small/front/a/b/avacyn.jpg", page.Find("img.visual-card-art").GetAttribute("src"));
        TestChecks.Single(page.FindAll(".visual-card-fallback"));
        TestChecks.Empty(page.FindAll("button[aria-label^='Retry card image']"));
        page.Find("img.visual-card-art").Error();
        TestChecks.AreEqual(2, page.FindAll(".visual-card-fallback").Count);
        page.Find("button[aria-label='Retry card image for Avacyn, Angel of Hope']").Click();
        TestChecks.Single(page.FindAll("img.visual-card-art"));
        TestChecks.AreEqual("Unsaved draft name", page.Find("input[aria-label='New card name for Avacyn, Angel of Hope']").GetAttribute("value"));
    }

    [TestMethod]
    public void AddingSuggestedExistingCardMergesItsManaAndImageMetadata()
    {
        var deck = new Deck { Name = "Test deck", Cards = [new DeckCard { Name = "Island", Quantity = 2 }] };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true)
            .SetResult([new ScryfallCard
            {
                Name = "Island", ManaCost = "{U}", ManaValue = 0, TypeLine = "Basic Land — Island", Colors = ["U"],
                ImageUrl = "https://cards.scryfall.io/small/front/i/s/island.jpg"
            }]);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        var search = page.Find("[aria-label='Card name']");
        search.Input("Island");
        page.WaitForAssertion(() => TestChecks.Single(page.FindAll("[role='option']")));
        search.KeyDown("Enter");
        page.WaitForAssertion(() => TestChecks.AreEqual("Island", search.GetAttribute("value")));
        Button(page, "Add").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("3", page.Find(".card-row strong[aria-label='Quantity']").TextContent));

        var saved = TestChecks.Single(SavedDecks(context)[0].Cards);
        TestChecks.AreEqual(3, saved.Quantity);
        TestChecks.AreEqual("{U}", saved.Details!.ManaCost);
        TestChecks.AreEqual("https://cards.scryfall.io/small/front/i/s/island.jpg", saved.Details.ImageUrl);
    }

    [TestMethod]
    public void ManaSymbolsFallBackCleanlyForMissingAndMalformedMetadata()
    {
        var deck = new Deck
        {
            Name = "Mana fallback deck",
            Cards =
            [
                new DeckCard { Name = "Alpha Valid", Quantity = 2, Section = "Main", Details = new CardDetails { ManaCost = "{2}{   }{R} junk" } },
                new DeckCard { Name = "Alpha Split", Quantity = 1, Section = "Main", Details = new CardDetails { ManaCost = "{1}{R} // {2}{W}" } },
                new DeckCard { Name = "Beta Missing", Quantity = 1, Section = "Sideboard" },
                new DeckCard { Name = "Gamma Malformed", Quantity = 3, Section = "Main", Details = new CardDetails { ManaCost = "not-a-mana-cost" } },
                new DeckCard { Name = "Delta Unclosed", Quantity = 1, Section = "Main", Details = new CardDetails { ManaCost = "{unclosed" } },
                new DeckCard { Name = "Epsilon BlankBraces", Quantity = 1, Section = "Main", Details = new CardDetails { ManaCost = "{   }" } }
            ]
        };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.AreEqual(6, page.FindAll(".card-row").Count));

        var rows = page.FindAll(".card-row").ToList();
        var splitRow = rows[0];
        var splitManaCost = splitRow.QuerySelector(".mana-cost");
        Assert.IsNotNull(splitManaCost);
        TestChecks.AreEqual("Mana cost {1}{R} // {2}{W}", splitManaCost.GetAttribute("aria-label"));
        TestChecks.AreEqual(4, splitRow.QuerySelectorAll(".mana-symbol").Count);

        var validRow = rows[1];
        var manaCost = validRow.QuerySelector(".mana-cost");
        Assert.IsNotNull(manaCost);
        TestChecks.AreEqual("Mana cost {2}{R}", manaCost.GetAttribute("aria-label"));
        var symbols = validRow.QuerySelectorAll(".mana-symbol");
        TestChecks.AreEqual(2, symbols.Count);
        TestChecks.AreEqual("2", symbols[0].TextContent);
        TestChecks.Contains("mana-generic", symbols[0].GetAttribute("class") ?? "");
        TestChecks.AreEqual("true", symbols[0].GetAttribute("aria-hidden"));
        TestChecks.AreEqual("R", symbols[1].TextContent);
        TestChecks.Contains("mana-red", symbols[1].GetAttribute("class") ?? "");

        // Cards with missing or malformed mana metadata omit .mana-cost without breaking row details or icon actions.
        foreach (var fallbackRow in rows.Skip(2))
        {
            TestChecks.Empty(fallbackRow.QuerySelectorAll(".mana-cost"));
            TestChecks.Empty(fallbackRow.QuerySelectorAll(".mana-symbol"));
            Assert.IsNotNull(fallbackRow.QuerySelector(".visual-card-info a"));
            Assert.IsNotNull(fallbackRow.QuerySelector(".visual-card-info small"));
            Assert.IsNotNull(fallbackRow.QuerySelector("strong[aria-label='Quantity']"));
            var remove = fallbackRow.QuerySelector("button.icon-action.danger");
            Assert.IsNotNull(remove);
            TestChecks.AreEqual("Remove card", remove.GetAttribute("title"));
            TestChecks.AreEqual("true", remove.QuerySelector("span")?.GetAttribute("aria-hidden"));
        }

        // Removing a malformed-metadata card leaves the remaining cards and saved data intact.
        page.Find("button[aria-label='Remove Gamma Malformed']").Click();
        TestChecks.AreEqual(5, SavedDecks(context)[0].Cards.Count);
        TestChecks.DoesNotContain(SavedDecks(context)[0].Cards, c => c.Name == "Gamma Malformed");
    }

    [TestMethod]
    public void SelectedDeckKeepsPendingPhotoUntilUserClearsIt()
    {
        using var context = CreateContext();
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "initial.jpg", contentType: "image/jpeg"));
        TestChecks.Single(page.FindAll(".scan-preview"));
        Button(page, "Clear photo").Click();
        TestChecks.Empty(page.FindAll(".scan-preview"));
    }

    [TestMethod]
    public async Task ScryfallAutocompleteProvidesSuggestionsAndManualEntryRemainsPossible()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true)
            .SetResult([new ScryfallCard { Name = "Lightning Bolt" }, new ScryfallCard { Name = "Lightning Helix" }]);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));

        await page.InvokeAsync(() => page.Find("[aria-label='Card name']").Input("Lightn"));
        page.WaitForAssertion(() => TestChecks.Contains("Lightning Bolt", page.Find(".card-suggestions").TextContent),
            timeout: TimeSpan.FromSeconds(4));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
        await page.InvokeAsync(() => page.Find("[aria-label='Card name']").Change("Lightning Bolt"));
        page.WaitForAssertion(() => TestChecks.AreEqual("Lightning Bolt", page.Find("[aria-label='Card name']").GetAttribute("value")));
        await page.InvokeAsync(() => Button(page, "Add").Click());
        page.WaitForAssertion(() => TestChecks.AreEqual("Lightning Bolt", TestChecks.Single(SavedDecks(context)[0].Cards).Name));

        await page.InvokeAsync(() => page.Find("[aria-label='Card name']").Change("My custom offline card"));
        Button(page, "Add").Click();
        page.WaitForAssertion(() => TestChecks.Contains(SavedDecks(context)[0].Cards, card => card.Name == "My custom offline card"));
    }


    [TestMethod]
    public void ScryfallLookupFailureRetainsManualEntry()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true)
            .SetException(new Microsoft.JSInterop.JSException("Network unavailable"));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.Find("[aria-label='Card name']").Input("Lightning");
        page.WaitForAssertion(() => TestChecks.Contains("Scryfall is unavailable", page.Markup),
            timeout: TimeSpan.FromSeconds(4));
        TestChecks.Empty(page.FindAll(".card-suggestions"));

        page.Find("[aria-label='Card name']").Change("Custom card");
        Button(page, "Add").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("Custom card", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }

    [TestMethod]
    public void OcrFailureCanBeRecoveredByManualCardName()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<JsonElement>("spellbookMedia.recognizeDetailed", _ => true)
            .SetException(new Microsoft.JSInterop.JSException("OCR worker failed"));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "ocr-failure.jpg", contentType: "image/jpeg"));
        Button(page, "Recognize text on device").Click();
        page.WaitForAssertion(() => TestChecks.Contains("On-device OCR is unavailable", page.Markup));
        TestChecks.Empty(SavedDecks(context)[0].Cards);

        page.Find("[aria-label='Name from photo']").Change("Forest");
        Button(page, "Add confirmed card").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("Forest", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }

    [TestMethod]
    public void ExactScryfallLookupWithoutMatchNeverAutomaticallyAddsCard()
    {
        using var context = CreateContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "unknown-card.jpg", contentType: "image/jpeg"));
        page.Find("[aria-label='Name from photo']").Change("Not a known MTG card");
        Button(page, "Verify against Scryfall").Click();
        page.WaitForAssertion(() => TestChecks.Contains("No exact Scryfall match", page.Markup));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
        Button(page, "Add confirmed card").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("Not a known MTG card", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }

    [TestMethod]
    public void InvalidDeckRenameCannotOverwriteSavedName()
    {
        using var context = CreateContext(JsonSerializer.Serialize(new[] { new Deck { Name = "Original" } }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.Find(".editor label input").Change(" ");
        TestChecks.Contains("previous name was restored", page.Markup);
        TestChecks.AreEqual("Original", TestChecks.Single(SavedDecks(context)).Name);

        page.Find(".editor label input").Change(new string('X', 161));
        TestChecks.AreEqual("Original", TestChecks.Single(SavedDecks(context)).Name);
    }


    [TestMethod]
    public void CanonicalAvacynLookupRequiresExplicitConfirmationBeforeSaving()
    {
        // Canonical reference supplied for MVP acceptance:
        // https://scryfall.com/card/avr/6/avacyn-angel-of-hope
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetResult(new ScryfallCard
            {
                Name = "Avacyn, Angel of Hope",
                ManaValue = 8,
                TypeLine = "Legendary Creature — Angel",
                ImageUrl = "https://cards.scryfall.io/normal/front/a/v/avacyn-reference.jpg"
            });
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "avacyn.jpg", contentType: "image/jpeg"));
        page.Find("[aria-label='Name from photo']").Change("Avacyn, Angel of Hope");
        Button(page, "Verify against Scryfall").Click();
        page.WaitForAssertion(() => TestChecks.Contains("Found on Scryfall", page.Markup));
        TestChecks.Contains("mana value 8", page.Markup);
        TestChecks.Contains("Legendary Creature", page.Markup);
        TestChecks.Single(page.FindAll(".verified-card img"));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
        Button(page, "Add confirmed card").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual(
            "Avacyn, Angel of Hope", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }

    [TestMethod]
    public void ScryfallVerificationExceptionAllowsManualConfirmationWithoutAutoSaving()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetException(new Microsoft.JSInterop.JSException("Scryfall offline"));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "offline.jpg", contentType: "image/jpeg"));
        page.Find("[aria-label='Name from photo']").Change("Avacyn, Angel of Hope");
        Button(page, "Verify against Scryfall").Click();
        page.WaitForAssertion(() => TestChecks.Contains("Card lookup unavailable", page.Markup));
        TestChecks.Empty(SavedDecks(context)[0].Cards);
        Button(page, "Add confirmed card").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual(
            "Avacyn, Angel of Hope", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }

    [TestMethod]
    public void EditingScannedCardNameInvalidatesPreviousVerification()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetResult(new ScryfallCard { Name = "Avacyn, Angel of Hope", ManaValue = 8 });
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "card.png", contentType: "image/png"));
        page.Find("[aria-label='Name from photo']").Change("Avacyn, Angel of Hope");
        Button(page, "Verify against Scryfall").Click();
        page.WaitForAssertion(() => TestChecks.Contains("Found on Scryfall", page.Markup));
        page.Find("[aria-label='Name from photo']").Input("Island");
        page.WaitForAssertion(() => TestChecks.Empty(page.FindAll(".verified-card")));
        page.Find("[aria-label='Name from photo']").Change("Island");
        Button(page, "Add confirmed card").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual("Island", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }


    [TestMethod]
    public void ShortScryfallQueriesAreNotSentAndEmptySearchesKeepManualEntry()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true)
            .SetResult([]);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        page.Find("[aria-label='Card name']").Input("A");
        TestChecks.DoesNotContain(context.JSInterop.Invocations.Select(i => i.Identifier),
            "spellbookScryfall.autocomplete");

        page.Find("[aria-label='Card name']").Input("Avacy");
        page.WaitForAssertion(() => TestChecks.Contains("No suggestions", page.Markup),
            timeout: TimeSpan.FromSeconds(4));
        TestChecks.Empty(page.FindAll(".card-suggestions"));

        page.Find("[aria-label='Card name']").Change("Avacyn, Angel of Hope");
        Button(page, "Add").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual(
            "Avacyn, Angel of Hope", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }


    [TestMethod]
    public async Task ScryfallSuggestionClickChoosesCanonicalName()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard[]>("spellbookScryfall.autocomplete", _ => true)
            .SetResult([new ScryfallCard { Name = "Avacyn, Angel of Hope", ManaCost = "{5}{W}{W}{W}" }]);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        await page.InvokeAsync(() => page.Find("[aria-label='Card name']").Input("Avacy"));
        page.WaitForAssertion(() => TestChecks.Contains("Avacyn, Angel of Hope", page.Find(".card-suggestions").TextContent),
            timeout: TimeSpan.FromSeconds(4));

        await page.InvokeAsync(() => Button(page, "Avacyn, Angel of Hope").Click());
        page.WaitForAssertion(() =>
        {
            TestChecks.Empty(page.FindAll(".card-suggestions"));
            TestChecks.AreEqual("Avacyn, Angel of Hope", page.Find("[aria-label='Card name']").GetAttribute("value"));
        });
        await page.InvokeAsync(() => Button(page, "Add").Click());
        page.WaitForAssertion(() => TestChecks.AreEqual("Avacyn, Angel of Hope", TestChecks.Single(SavedDecks(context)[0].Cards).Name));
    }

    [TestMethod]
    [DataRow("Avacyn, Angel of Hope 5WWW\\nLegendary Creature", "Avacyn, Angel of Hope")]
    [DataRow("Lightning Bolt {R}\\nInstant", "Lightning Bolt")]
    [DataRow("Niv-Mizzet, Parun UURRR", "Niv-Mizzet, Parun")]
    [DataRow("Seven Dwarves", "Seven Dwarves")]
    [DataRow("2020 Vision", "2020 Vision")]
    public void OcrTitleExtractorRemovesRecognizableManaSuffixOnly(string recognized, string expected)
    {
        TestChecks.AreEqual(expected, CardTitleExtractor.FromOcr(recognized.Replace("\\n", "\n")));
    }

    [TestMethod]
    public void OcrTitleExtractorSkipsInvalidLinesAndHandlesEmptyInput()
    {
        TestChecks.AreEqual("", CardTitleExtractor.FromOcr(null));
        TestChecks.AreEqual("", CardTitleExtractor.FromOcr(" \n "));
        TestChecks.AreEqual("", CardTitleExtractor.FromOcr("A\n" + new string('x', 201)));
        TestChecks.AreEqual("Island", CardTitleExtractor.FromOcr("A\n" + new string('x', 201) + "\nIsland"));
        TestChecks.AreEqual(new string('x', 200), CardTitleExtractor.FromOcr(new string('x', 200)));
    }

    [TestMethod]
    public void ScanIsDistinctAndVerifiedCardLinksToCanonicalScryfall()
    {
        using var context = CreateContext();
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.exact", _ => true)
            .SetResult(new ScryfallCard
            {
                Name = "Avacyn, Angel of Hope",
                ScryfallUrl = "https://scryfall.com/card/avr/6/avacyn-angel-of-hope",
                ManaValue = 8
            });
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Add a card", page.Markup));
        TestChecks.Single(page.FindAll("section.card-scan-panel[aria-label='Scan a card']"));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "card.png", contentType: "image/png"));
        page.Find("[aria-label='Name from photo']").Change("Avacyn, Angel of Hope");
        Button(page, "Verify against Scryfall").Click();
        page.WaitForAssertion(() => TestChecks.AreEqual(
            "https://scryfall.com/card/avr/6/avacyn-angel-of-hope",
            page.Find(".verified-card a").GetAttribute("href")));
        Button(page, "Add confirmed card").Click();
        TestChecks.Contains("scryfall.com/search?q=", page.Find(".card-row a").GetAttribute("href")!);
    }

    private static BunitContext CreateContext(string? storedJson = null)
    {
        var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        storedJson ??= JsonSerializer.Serialize(new[] { new Deck { Name = "Test deck" } });
        context.Services.AddSingleton(new InitialDeckStorage(storedJson));
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult(storedJson);
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        return context;
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<Home> page, string text) =>
        page.FindAll("button").Single(button => button.TextContent == text);

    private static List<Deck> SavedDecks(BunitContext context)
    {
        var writes = context.JSInterop.Invocations["spellbookStorage.set"];
        return writes.Count > 0
            ? ReadDecks(TestChecks.IsType<string>(writes.Last().Arguments[1]))
            : ReadDecks(context.Services.GetRequiredService<InitialDeckStorage>().Json);
    }

    private sealed record InitialDeckStorage(string Json);

    [TestMethod]
    public async Task RenameDoesNotSaveWhenSelectedCardDisappearsDuringLookup()
    {
        var deck = new Deck
        {
            Name = "Test deck",
            Cards = [new DeckCard { Name = "Known card", Section = "Main", Quantity = 2 }]
        };
        using var context = CreateContext(JsonSerializer.Serialize(new[] { deck }));
        var delayedJs = new DelayedExactJsRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(delayedJs);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => TestChecks.Contains("Known card", page.Markup));

        page.Find("button[aria-label='Edit card name for Known card']").Click();
        page.Find("input[aria-label='New card name for Known card']").Input("An alias");
        var save = page.Find("button[aria-label='Save card name for Known card']").ClickAsync();
        await delayedJs.LookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));

        page.Find("button[aria-label='Remove Known card']").Click();
        delayedJs.Complete(new ScryfallCard { Name = "An alias", Colors = ["R"] });
        await save;

        TestChecks.Contains("The selected deck changed during lookup", page.Markup);
        TestChecks.Empty(SavedDecks(context)[0].Cards);
    }

    private sealed class DelayedExactJsRuntime(IJSRuntime inner) : IJSRuntime
    {
        private readonly TaskCompletionSource<ScryfallCard?> lookup = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> LookupStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Complete(ScryfallCard card) => lookup.SetResult(card);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "spellbookScryfall.exact")
            {
                LookupStarted.TrySetResult(true);
                return new ValueTask<TValue>(WaitForLookup<TValue>());
            }
            return inner.InvokeAsync<TValue>(identifier, cancellationToken, args);
        }

        private async Task<TValue> WaitForLookup<TValue>()
        {
            var result = await lookup.Task.ConfigureAwait(false);
            return (TValue)(object?)result!;
        }
    }

    private static List<Deck> ReadDecks(string json) =>
        JsonSerializer.Deserialize<List<Deck>>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
}
