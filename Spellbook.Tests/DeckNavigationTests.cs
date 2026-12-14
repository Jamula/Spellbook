using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Spellbook.Models;
using Spellbook.Pages;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class DeckNavigationTests
{
    [TestMethod]
    [DataRow("create")]
    [DataRow("rename")]
    [DataRow("delete")]
    public void CollectionConflictsOfferDownloadAndReloadWithoutLosingIntent(string operation)
    {
        var deck = new Deck { Name = "Original" };
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult(JsonSerializer.Serialize(new[] { deck }));
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => Assert.HasCount(1, page.FindAll(".deck-tile")));
        deck.Name = "Remote";
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(operation == "create" ? "damaged" : JsonSerializer.Serialize(new[] { deck }));
        switch (operation)
        {
            case "create":
                page.Find("input[aria-label='New deck name']").Change("Pending create");
                page.Find(".toolbar button").Click();
                break;
            case "rename": page.Find("input[aria-label='Deck name for Original']").Change("Pending rename"); break;
            case "delete": page.Find("button.danger").Click(); break;
        }
        Assert.HasCount(1, page.FindAll("[aria-label='Unsaved deck conflict']"));
        Assert.IsEmpty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
        Assert.IsEmpty(page.FindAll(".deck-tile"));
        page.FindAll("button").Single(b => b.TextContent == "Download unsaved changes").Click();
        var json = (string)context.JSInterop.Invocations["spellbookStorage.download"].Single().Arguments[1]!;
        var pending = context.Services.GetRequiredService<DeckStore>().ParseImport(json);
        Assert.AreEqual(operation == "create" ? 2 : operation == "delete" ? 0 : 1, pending.Count);
        if (operation == "create") Assert.AreEqual("Pending create", pending[1].Name);
        if (operation == "rename") Assert.AreEqual("Pending rename", pending[0].Name);
        page.FindAll("button").Single(b => b.TextContent == "Reload saved decks").Click();
        Assert.AreEqual("/", new Uri(context.Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath);
    }

    [TestMethod]
    public void ConflictDownloadFailureIsVisibleAndRetryKeepsTheSameSnapshot()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetException(new JSException("download denied"));
        var conflict = new DeckConflictException("Remote edit", [new Deck { Name = "Pending" }]);
        var notice = context.Render<Spellbook.Components.DeckConflictNotice>(p => p.Add(c => c.Conflict, conflict));
        notice.Find("button").Click();
        Assert.Contains("Could not download unsaved changes: download denied", notice.Markup);
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        notice.Find("button").Click();
        var attempts = context.JSInterop.Invocations["spellbookStorage.download"];
        Assert.AreEqual(attempts[0].Arguments[1], attempts[1].Arguments[1]);
        Assert.AreEqual("Pending", conflict.UnsavedDecks.Single().Name);
    }

    [TestMethod]
    [DataRow("json")]
    [DataRow("text")]
    [DataRow("recovery")]
    public async Task SettingsConflictsKeepImportOrRecoveryIntentUntilExplicitReload(string operation)
    {
        using var context = new BunitContext();
        SetupSettingsStorage(context, operation == "recovery" ? "damaged" : "[]");
        context.JSInterop.Setup<bool>("spellbookStorage.compareExchangeDecks", _ => true).SetResult(false);
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => Assert.Contains("Deck backup and restore", page.Markup));
        if (operation == "text")
        {
            var transfer = page.FindComponent<Spellbook.Components.DeckListTransfer>();
            transfer.Find("textarea").Change("2 Island");
            transfer.FindAll("button").Single(b => b.TextContent == "Review deck list").Click();
            transfer.Find("input[type=checkbox]").Change(true);
            transfer.FindAll("button").Single(b => b.TextContent == "Import reviewed deck").Click();
        }
        else
        {
            if (operation == "recovery") page.Find(".recovery-confirm input").Change(true);
            var id = operation == "recovery" ? "json-backup-restore" : "json-backup-import";
            page.FindComponents<InputFile>().Single(f => f.Find("input").Id == id)
                .UploadFiles(InputFileContent.CreateFromText("""[{"name":"Pending JSON","cards":[]}]""", "synthetic.json"));
        }
        Assert.HasCount(1, page.FindAll("[aria-label='Unsaved deck conflict']"));
        var calls = context.JSInterop.Invocations["spellbookStorage.get"].Count;
        await page.InvokeAsync(() => page.Instance.OnStorageChanged());
        Assert.AreEqual(calls, context.JSInterop.Invocations["spellbookStorage.get"].Count);
        page.FindAll("button").Single(b => b.TextContent == "Download unsaved changes").Click();
        var json = (string)context.JSInterop.Invocations["spellbookStorage.download"].Single().Arguments[1]!;
        var pending = context.Services.GetRequiredService<DeckStore>().ParseImport(json).Single();
        Assert.AreEqual(operation == "text" ? "Imported deck" : "Pending JSON", pending.Name);
        if (operation == "text") Assert.AreEqual(2, pending.CardCount);
        Assert.IsEmpty(page.FindAll("#json-backup-import, #json-backup-restore, .decklist-transfer"));
    }

    [TestMethod]
    public void DeckCollectionCreatesDeckAndNavigatesToEditor()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult("[]");
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();

        page.WaitForAssertion(() => TestChecks.Contains("No decks yet", page.Markup));
        page.Find("input[aria-label='New deck name']").Change("Alpha");
        page.Find("button").Click();
        TestChecks.Contains("/deck/", context.Services.GetRequiredService<NavigationManager>().Uri);

    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public void DeckCollectionRejectsBlankNamesWithoutSaving(string name)
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult("[]");
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => TestChecks.Contains("No decks yet", page.Markup));
        page.Find("input[aria-label='New deck name']").Change(name);
        page.Find("button").Click();

        TestChecks.Contains("Deck name must be", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
        TestChecks.AreEqual("/", new Uri(context.Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath);
    }

    [TestMethod]
    public void DeckCollectionRestoresEmptyListWhenCreatingDeckFails()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult("[]");
        context.JSInterop.Setup<bool>("spellbookStorage.compareExchangeDecks", _ => true).SetException(new JSException("Quota exceeded"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => TestChecks.Contains("No decks yet", page.Markup));
        page.Find("input[aria-label='New deck name']").Change("Alpha");
        page.Find("button").Click();

        TestChecks.Contains("Could not save this deck", page.Markup);
        TestChecks.Contains("No decks yet", page.Markup);
        TestChecks.AreEqual("/", new Uri(context.Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath);
    }

    [TestMethod]
    public void DeckCollectionRollsBackAndShowsLimitWhenCreatingPastMaxDeckCount()
    {
        var maxDecks = Enumerable.Range(0, DeckStore.MaxDeckCount).Select(i => new Deck { Name = $"Deck {i}" }).ToList();
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(maxDecks));
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => TestChecks.AreEqual(DeckStore.MaxDeckCount, page.FindAll(".deck-tile").Count));

        page.Find("input[aria-label='New deck name']").Change("Deck 501");
        page.Find(".toolbar button").Click();

        TestChecks.Contains("Could not save this deck: A backup can contain at most 500 decks.", page.Markup);
        TestChecks.AreEqual(DeckStore.MaxDeckCount, page.FindAll(".deck-tile").Count);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
        TestChecks.AreEqual("/", new Uri(context.Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath);
    }

    [TestMethod]
    public void SettingsDeckListImportPreservesReviewAndShowsLimitWhenCollectionIsFull()
    {
        var maxDecks = Enumerable.Range(0, DeckStore.MaxDeckCount).Select(i => new Deck { Name = $"Deck {i}" }).ToList();
        using var context = new BunitContext();
        SetupSettingsStorage(context, JsonSerializer.Serialize(maxDecks));
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Deck-list import and export", page.Markup));

        var transfer = page.FindComponent<Spellbook.Components.DeckListTransfer>();
        transfer.Find("textarea").Change("4 Lightning Bolt");
        transfer.FindAll("button").Single(b => b.TextContent == "Review deck list").Click();
        transfer.Find("input[type=checkbox]").Change(true);
        transfer.FindAll("button").Single(b => b.TextContent == "Import reviewed deck").Click();

        TestChecks.Contains("Could not save the imported deck: A backup can contain at most 500 decks.", transfer.Markup);
        TestChecks.Contains("Review: Imported deck", transfer.Markup);
        TestChecks.AreEqual("4 Lightning Bolt", transfer.Find("textarea").GetAttribute("value"));
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
    }

    [TestMethod]
    public void DeckCollectionRejectsOverlongRenameWithoutSaving()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult("[{\"name\":\"Alpha\",\"cards\":[]}]");
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => TestChecks.Contains("Alpha", page.Markup));

        page.Find("input[aria-label='Deck name for Alpha']").Change(new string('x', 161));

        TestChecks.Contains("Deck name must be", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
        TestChecks.Single(page.FindAll("input[aria-label='Deck name for Alpha']"));
    }

    [TestMethod]
    public void DeckCollectionKeepsSettingsRecoveryLinkWhenSavedDataIsDamaged()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult("not json");
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();

        page.WaitForAssertion(() => TestChecks.Contains("Saved decks could not be loaded.", page.Markup));
        TestChecks.AreEqual("/settings", page.Find("a").GetAttribute("href"));
        TestChecks.Contains("No edits were saved.", page.Markup);
    }

    [TestMethod]
    public void DeckCollectionRenamesAndDeletesDecks()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult("[{\"name\":\"Alpha\",\"cards\":[]}]");
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => TestChecks.Contains("Alpha", page.Markup));
        TestChecks.Empty(page.FindAll(".decklist-transfer"));
        var openButton = page.Find(".deck-tile button[aria-label='Open deck Alpha']");
        var deleteButton = page.Find(".deck-tile button[aria-label='Delete deck Alpha']");
        TestChecks.Contains("icon-action", openButton.GetAttribute("class") ?? "");
        TestChecks.AreEqual("Open deck", openButton.GetAttribute("title"));
        TestChecks.AreEqual("↗", openButton.TextContent);
        TestChecks.AreEqual("true", openButton.QuerySelector("span")?.GetAttribute("aria-hidden"));
        TestChecks.Contains("icon-action", deleteButton.GetAttribute("class") ?? "");
        TestChecks.AreEqual("Delete deck", deleteButton.GetAttribute("title"));
        TestChecks.AreEqual("×", deleteButton.TextContent);
        TestChecks.AreEqual("true", deleteButton.QuerySelector("span")?.GetAttribute("aria-hidden"));
        page.Find("input[aria-label='Deck name for Alpha']").Change("Beta");
        TestChecks.Contains("Deck name saved", page.Markup);
        page.Find("button.danger").Click();
        TestChecks.Contains("No decks yet", page.Markup);
    }

    [TestMethod]
    public void DeckCollectionCanOpenAnExistingDeckAndRollBackFailedEdits()
    {
        var deck = new Deck { Name = "Alpha" };
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { deck }));
        context.JSInterop.Setup<bool>("spellbookStorage.compareExchangeDecks", _ => true)
            .SetException(new JSException("Quota exceeded"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => TestChecks.Contains("Alpha", page.Markup));

        page.Find(".deck-tile button:not(.danger)").Click();
        TestChecks.Contains(deck.Id.ToString(), context.Services.GetRequiredService<NavigationManager>().Uri);

        var secondContext = new BunitContext();
        using (secondContext)
        {
            secondContext.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
                .SetResult(JsonSerializer.Serialize(new[] { deck }));
            secondContext.JSInterop.Setup<bool>("spellbookStorage.compareExchangeDecks", _ => true)
                .SetException(new JSException("Quota exceeded"));
            secondContext.Services.AddScoped<DeckStore>();
            var pageWithFailedWrites = secondContext.Render<Decks>();
            pageWithFailedWrites.WaitForAssertion(() => TestChecks.Contains("Alpha", pageWithFailedWrites.Markup));
            pageWithFailedWrites.Find("input[aria-label='Deck name for Alpha']").Change("Beta");
            TestChecks.Contains("Could not rename this deck", pageWithFailedWrites.Markup);
            TestChecks.AreEqual("Alpha", pageWithFailedWrites.Find("input[aria-label='Deck name for Alpha']").GetAttribute("value"));
            pageWithFailedWrites.Find("button.danger").Click();
            TestChecks.Contains("Could not delete this deck", pageWithFailedWrites.Markup);
            TestChecks.Single(pageWithFailedWrites.FindAll(".deck-tile"));
        }
    }

    [TestMethod]
    public void SettingsRecoversDamagedDataOnlyAfterConfirmingAndValidatingBackup()
    {
        using var context = new BunitContext();
        SetupSettingsStorage(context, "not json");
        context.SetupDeckWrites();
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Saved deck data could not be loaded", page.Markup));

        page.Find("button").Click();
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            TestChecks.IsType<string>(context.JSInterop.Invocations["spellbookStorage.download"].Last().Arguments[0]),
            @"^\d{4}-\d{2}-\d{2}-local-decks-[A-Za-z0-9._-]+-[0-9a-f]{32}\.json$"));
        var restore = page.FindComponents<InputFile>().Single();
        TestChecks.AreEqual("json-backup-restore", restore.Find("input").GetAttribute("id"));
        TestChecks.AreEqual("json-backup-restore", page.Find("label[for='json-backup-restore']").GetAttribute("for"));
        TestChecks.IsTrue(restore.Find("input").HasAttribute("disabled"));
        page.Find("input[type=checkbox]").Change(true);
        restore.UploadFiles(InputFileContent.CreateFromText("not json", "invalid.json"));
        TestChecks.Contains("Recovery failed", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);

        restore.UploadFiles(InputFileContent.CreateFromBinary(new byte[DeckStore.MaxBackupBytes + 1], "oversized.json"));
        TestChecks.Contains("Backup must be smaller than 10 MB.", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);

        restore.UploadFiles(InputFileContent.CreateFromText("[]", "empty.json"));
        TestChecks.Contains("Restored 0 deck(s).", page.Markup);
        TestChecks.Contains("Deck backup and restore", page.Markup);
    }

    [TestMethod]
    public void SettingsImportsAndExportsTheFullJsonBackup()
    {
        var original = new Deck { Name = "Alpha", Cards = [new DeckCard { Name = "Island", Quantity = 2 }] };
        using var context = new BunitContext();
        SetupSettingsStorage(context, JsonSerializer.Serialize(new[] { original }));
        context.SetupDeckWrites();
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Export JSON backup", page.Markup));

        var importer = page.FindComponents<InputFile>().Single(input =>
            input.Find("input").GetAttribute("id") == "json-backup-import");
        TestChecks.AreEqual(".json,application/json", importer.Find("input").GetAttribute("accept"));
        TestChecks.AreEqual("json-backup-import", page.Find("label[for='json-backup-import']").GetAttribute("for"));
        importer.UploadFiles(InputFileContent.CreateFromText("not json", "invalid.json"));
        TestChecks.Contains("Import failed", page.Markup);

        page.FindAll("button").Single(b => b.TextContent == "Export JSON backup").Click();
        var download = TestChecks.Single(context.JSInterop.Invocations["spellbookStorage.download"]);
        TestChecks.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            TestChecks.IsType<string>(download.Arguments[0]),
            @"^\d{4}-\d{2}-\d{2}-local-decks-[A-Za-z0-9._-]+-[0-9a-f]{32}\.json$"));
        TestChecks.AreEqual("Alpha", JsonSerializer.Deserialize<List<Deck>>(
            TestChecks.IsType<string>(download.Arguments[1]), new JsonSerializerOptions(JsonSerializerDefaults.Web))![0].Name);

        var imported = new Deck { Name = "Imported", Cards = [new DeckCard { Name = "Forest", Quantity = 3 }] };
        importer.UploadFiles(
            InputFileContent.CreateFromText(JsonSerializer.Serialize(new[] { imported }), "spellbook-decks.json"));
        TestChecks.Contains("Imported 1 deck(s).", page.Markup);
        var saved = JsonSerializer.Deserialize<List<Deck>>(
            TestChecks.IsType<string>(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"].Last().Arguments[1]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        TestChecks.AreEqual(2, saved.Count);
        TestChecks.AreEqual("Imported", saved[1].Name);
        TestChecks.AreEqual(3, saved[1].CardCount);
    }

    [TestMethod]
    [DataRow("shared", "JSON backup shared.")]
    [DataRow("cancelled", "Backup share was cancelled.")]
    [DataRow("downloaded", "JSON backup downloaded. Store it somewhere safe.")]
    public void SettingsSharesJsonBackupAndReportsOutcome(string outcome, string expectedMessage)
    {
        using var context = new BunitContext();
        SetupSettingsStorage(context, "[]");
        context.JSInterop.Setup<string>("spellbookStorage.share", _ => true).SetResult(outcome);
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Share JSON backup", page.Markup));

        page.FindAll("button").Single(b => b.TextContent == "Share JSON backup").Click();

        TestChecks.Contains(expectedMessage, page.Markup);
    }

    [TestMethod]
    public void SettingsReportsShareFailureWithoutLosingData()
    {
        using var context = new BunitContext();
        SetupSettingsStorage(context, "[]");
        context.JSInterop.Setup<string>("spellbookStorage.share", _ => true)
            .SetException(new JSException("share denied"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Share JSON backup", page.Markup));

        page.FindAll("button").Single(b => b.TextContent == "Share JSON backup").Click();

        TestChecks.Contains("Could not share or download the backup.", page.Markup);
    }

    [TestMethod]
    public async Task SettingsSynchronizesCrossTabStorageUpdatesBeforeSharingAndHandlesDamagedUpdates()
    {
        var initial = new Deck { Name = "Initial" };
        var fromOtherTab = new Deck { Name = "Edited In Other Tab" };
        var stored = JsonSerializer.Serialize(new[] { initial });
        using var context = new BunitContext();
        context.JSInterop.Setup<string[]?>("spellbookTheme.load", _ => true).SetResult(null);
        context.JSInterop.Setup<int>("spellbookStorage.subscribe", _ => true).SetResult(7);
        context.JSInterop.SetupVoid("spellbookStorage.unsubscribe", _ => true).SetVoidResult();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult(stored);
        context.JSInterop.Setup<string>("spellbookStorage.share", _ => true).SetResult("shared");
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Share JSON backup", page.Markup));

        // Simulate another tab updating localStorage and notifying the Settings listener.
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { initial, fromOtherTab }));
        await page.InvokeAsync(() => page.Instance.OnStorageChanged());
        var getsBeforeShare = context.JSInterop.Invocations["spellbookStorage.get"].Count;

        page.FindAll("button").Single(b => b.TextContent == "Share JSON backup").Click();

        // Share invokes spellbookStorage.share immediately without an extra async get (preserving user activation).
        TestChecks.AreEqual(getsBeforeShare, context.JSInterop.Invocations["spellbookStorage.get"].Count);
        var sharedPayload = TestChecks.IsType<string>(context.JSInterop.Invocations["spellbookStorage.share"].Single().Arguments[1]);
        var sharedDecks = JsonSerializer.Deserialize<List<Deck>>(sharedPayload, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        TestChecks.AreEqual(["Initial", "Edited In Other Tab"], sharedDecks.Select(d => d.Name));

        // If storage becomes damaged before Export or Import, Settings switches to recovery without downloading/overwriting.
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult("{corrupt");
        page.FindAll("button").Single(b => b.TextContent == "Export JSON backup").Click();
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.download"]);
        TestChecks.Contains("Download raw saved data", page.Markup);

        // Restore healthy storage via cross-tab update, then verify Import also guards against damaged storage.
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { initial }));
        await page.InvokeAsync(() => page.Instance.OnStorageChanged());
        page.WaitForAssertion(() => TestChecks.Contains("Import JSON backup", page.Markup));
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult("{corrupt");
        page.FindComponents<InputFile>().Single(i => i.Find("input").GetAttribute("id") == "json-backup-import")
            .UploadFiles(InputFileContent.CreateFromText("[{\"name\":\"New\"}]", "new.json"));
        TestChecks.Contains("Download raw saved data", page.Markup);
    }

    [TestMethod]
    public void SettingsRoundTripsBackupLargerThanTwoMegabytes()
    {
        var largeDecks = Enumerable.Range(0, 25).Select(deckIndex => new Deck
        {
            Name = $"Big Deck {deckIndex:D2} " + new string('A', 60),
            Cards = Enumerable.Range(0, 400).Select(cardIndex => new DeckCard
            {
                Name = $"Card {deckIndex:D2}-{cardIndex:D4} " + new string('B', 40),
                Quantity = 1,
                Details = new CardDetails { TypeLine = "Creature " + new string('C', 40) }
            }).ToList()
        }).ToList();

        using var context = new BunitContext();
        SetupSettingsStorage(context, JsonSerializer.Serialize(largeDecks));
        context.SetupDeckWrites();
        context.JSInterop.Setup<string>("spellbookStorage.share", _ => true).SetResult("shared");
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Share JSON backup", page.Markup));

        page.FindAll("button").Single(b => b.TextContent == "Share JSON backup").Click();
        var sharedJson = TestChecks.IsType<string>(context.JSInterop.Invocations["spellbookStorage.share"].Single().Arguments[1]);
        TestChecks.IsTrue(System.Text.Encoding.UTF8.GetByteCount(sharedJson) > 2_000_000);

        using var restoreContext = new BunitContext();
        SetupSettingsStorage(restoreContext, "[]");
        restoreContext.SetupDeckWrites();
        restoreContext.Services.AddScoped<DeckStore>();
        var importPage = restoreContext.Render<Settings>();
        importPage.WaitForAssertion(() => TestChecks.Contains("Import JSON backup", importPage.Markup));

        importPage.FindComponents<InputFile>().Single(i => i.Find("input").GetAttribute("id") == "json-backup-import")
            .UploadFiles(InputFileContent.CreateFromText(sharedJson, "2026-12-05-local-decks-0.1.1.json"));

        TestChecks.Contains("Imported 25 deck(s).", importPage.Markup);
        var savedJson = TestChecks.IsType<string>(restoreContext.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"].Single().Arguments[1]);
        var restored = JsonSerializer.Deserialize<List<Deck>>(savedJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        TestChecks.AreEqual(25, restored.Count);
        TestChecks.AreEqual(400, restored[0].CardCount);
    }

    [TestMethod]
    public void SettingsKeepsBackupAvailableWhenBrowserDownloadFails()
    {
        using var context = new BunitContext();
        SetupSettingsStorage(context, "[]");
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true)
            .SetException(new JSException("download denied"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Export JSON backup", page.Markup));

        page.Find("button.secondary").Click();

        TestChecks.Contains("Could not download the backup", page.Markup);
    }

    [TestMethod]
    public void SettingsReportsRawBackupDownloadFailureForDamagedStorage()
    {
        using var context = new BunitContext();
        SetupSettingsStorage(context, "not json");
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true)
            .SetException(new JSException("download denied"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Download raw saved data", page.Markup));

        page.Find("button.secondary").Click();

        TestChecks.Contains("Could not download the raw saved data", page.Markup);
    }

    [TestMethod]
    public void SettingsReportsImportSaveFailureAndPreservesExistingData()
    {
        var original = new Deck { Name = "Alpha" };
        using var context = new BunitContext();
        SetupSettingsStorage(context, JsonSerializer.Serialize(new[] { original }));
        context.JSInterop.Setup<bool>("spellbookStorage.compareExchangeDecks", _ => true)
            .SetException(new JSException("Quota exceeded"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Import JSON backup", page.Markup));

        page.FindComponents<InputFile>().First().UploadFiles(
            InputFileContent.CreateFromText("[{\"name\":\"Imported\"}]", "backup.json"));

        TestChecks.Contains("Import failed", page.Markup);
        TestChecks.AreEqual(1, context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"].Count);
    }

    [TestMethod]
    public void DeckEditorCanDeleteTheSelectedDeckAndReturnToCollection()
    {
        var deck = new Deck { Name = "Alpha" };
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { deck }));
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Home>(parameters => parameters.Add(component => component.DeckId, deck.Id));
        page.WaitForAssertion(() => TestChecks.Contains("Alpha", page.Markup));

        var deleteButton = page.Find("button[aria-label='Delete deck']");
        TestChecks.AreEqual("Delete deck", deleteButton.GetAttribute("title"));
        TestChecks.AreEqual("×", deleteButton.TextContent);
        deleteButton.Click();
        TestChecks.Contains("Delete this deck permanently?", page.Markup);
        TestChecks.Contains("Alpha", page.Markup);
        page.FindAll("button").Single(button => button.TextContent == "Cancel").Click();
        TestChecks.DoesNotContain("Confirm deck deletion", page.Markup);
        page.Find("button[aria-label='Delete deck']").Click();
        page.FindAll("button").Single(button => button.TextContent == "Confirm delete").Click();
        TestChecks.AreEqual("/", new Uri(context.Services.GetRequiredService<NavigationManager>().Uri).AbsolutePath);
    }

    [TestMethod]
    public void DeckEditorSwitchesRoutesAndReportsMissingDeckWithoutChangingData()
    {
        var first = new Deck { Name = "First", Cards = [new DeckCard { Name = "Island" }] };
        var second = new Deck { Name = "Second", Cards = [new DeckCard { Name = "Forest" }] };
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { first, second }));
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Home>(parameters => parameters.Add(component => component.DeckId, first.Id));
        page.WaitForAssertion(() => TestChecks.Contains("Island", page.Markup));

        page.Render(parameters => parameters.Add(component => component.DeckId, second.Id));
        TestChecks.Contains("Forest", page.Markup);
        TestChecks.DoesNotContain("Island", page.Markup);

        page.Render(parameters => parameters.Add(component => component.DeckId, Guid.NewGuid()));
        TestChecks.Contains("This deck could not be found", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
    }

    [TestMethod]
    public void SettingsPageExposesPrivacyControlsAndLocalBackupGuidance()
    {
        using var context = new BunitContext();
        SetupSettingsStorage(context, "[]");
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Export JSON backup", page.Markup));
        TestChecks.Contains("Settings", page.Markup);
        TestChecks.Contains("Privacy", page.Markup);
        TestChecks.Contains("backup", page.Markup);
        TestChecks.Contains("Export JSON backup", page.Markup);
        TestChecks.Contains("Import JSON backup", page.Markup);
    }

    private static void SetupSettingsStorage(BunitContext context, string? storedJson)
    {
        context.JSInterop.Setup<string[]?>("spellbookTheme.load", _ => true).SetResult(null);
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true).SetResult(storedJson);
        context.JSInterop.Setup<int>("spellbookStorage.subscribe", _ => true).SetResult(1);
        context.JSInterop.SetupVoid("spellbookStorage.unsubscribe", _ => true).SetVoidResult();
    }

    [TestMethod]
    public void ChangingDeckRouteRefreshesEditorAndMissingRouteCannotWrite()
    {
        var alpha = new Deck { Name = "Alpha" };
        var beta = new Deck { Name = "Beta" };
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { alpha, beta }));
        context.SetupDeckWrites();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Home>(p => p.Add(c => c.DeckId, alpha.Id));
        page.WaitForAssertion(() => Assert.AreEqual("Alpha", page.Find("h1").TextContent));
        page.Render(p => p.Add(c => c.DeckId, beta.Id));
        Assert.AreEqual("Beta", page.Find("h1").TextContent);
        page.Render(p => p.Add(c => c.DeckId, Guid.NewGuid()));
        Assert.AreEqual("Edit deck", page.Find("h1").TextContent);
        TestChecks.Empty(page.FindAll(".editor"));
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
    }

    [TestMethod]
    public void InvalidCollectionNamesAndFailedCreationDoNotMutateStorage()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult("[{\"name\":\"Alpha\"}]");
        context.JSInterop.Setup<bool>("spellbookStorage.compareExchangeDecks", _ => true)
            .SetException(new JSException("Quota exceeded"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Decks>();
        page.WaitForAssertion(() => TestChecks.Contains("Alpha", page.Markup));
        var newName = page.Find("[aria-label='New deck name']");
        newName.Change("  ");
        page.Find(".toolbar button").Click();
        TestChecks.Contains("Deck name must be", page.Markup);
        newName.Change(new string('x', 161));
        page.Find(".toolbar button").Click();
        TestChecks.Contains("Deck name must be", page.Markup);
        page.Find("[aria-label='Deck name for Alpha']").Change("");
        TestChecks.Contains("Deck name must be", page.Markup);
        page.Find("[aria-label='Deck name for Alpha']").Change(new string('x', 161));
        TestChecks.Contains("Deck name must be", page.Markup);
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
        newName.Change("New deck");
        page.Find(".toolbar button").Click();
        TestChecks.Contains("Could not save this deck", page.Markup);
        TestChecks.Single(page.FindAll(".deck-tile"));
        TestChecks.AreEqual("Alpha", page.Find(".deck-tile input").GetAttribute("value"));
    }

    [TestMethod]
    public void SettingsImportShowsSupportedFormatsAndPreservesTextAndExistingDecksOnInvalidInput()
    {
        var existing = new Deck { Name = "Existing", Cards = [new DeckCard { Name = "Island", Quantity = 2 }] };
        using var context = new BunitContext();
        SetupSettingsStorage(context, JsonSerializer.Serialize(new[] { existing }));
        context.SetupDeckWrites();
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true).SetVoidResult();
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Deck-list import and export", page.Markup));

        var importSection = page.Find("section[aria-labelledby='deck-list-import-heading']");
        TestChecks.Contains("Supported formats:", importSection.TextContent);
        TestChecks.Contains("4 Lightning Bolt", importSection.TextContent);
        TestChecks.Contains("Sideboard", importSection.TextContent);
        TestChecks.Contains("Quantity", importSection.TextContent);

        var transfer = page.FindComponent<Spellbook.Components.DeckListTransfer>();
        transfer.Find("textarea[aria-label='Deck list']").Change("Not a valid card line");
        transfer.FindAll("button").Single(button => button.TextContent == "Review deck list").Click();

        var alert = transfer.Find("[role='alert']");
        TestChecks.Contains("expected a quantity followed by a card name", alert.TextContent);
        TestChecks.AreEqual("Not a valid card line", transfer.Find("textarea[aria-label='Deck list']").GetAttribute("value"));
        TestChecks.Empty(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]);
        TestChecks.AreEqual("Existing", TestChecks.Single(transfer.FindAll("select[aria-label='Deck to export'] option")).TextContent);

        transfer.Find("input[aria-label='Imported deck name']").Change("Izzet Burn");
        transfer.Find("textarea[aria-label='Deck list']").Change("4 Lightning Bolt\nSideboard\n2 Negate");
        transfer.FindAll("button").Single(button => button.TextContent == "Review deck list").Click();
        transfer.Find("input[type=checkbox]").Change(true);
        transfer.FindAll("button").Single(button => button.TextContent == "Import reviewed deck").Click();

        TestChecks.Contains("Deck list imported as a new deck.", transfer.Find("[role='status']").TextContent);
        var saved = JsonSerializer.Deserialize<List<Deck>>(
            TestChecks.IsType<string>(TestChecks.Single(context.JSInterop.Invocations["spellbookStorage.compareExchangeDecks"]).Arguments[1]),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        TestChecks.AreEqual(["Existing", "Izzet Burn"], saved.Select(deck => deck.Name));

        transfer.Find("select[aria-label='Deck to export']").Change("1");
        transfer.FindAll("button").Single(button => button.TextContent == "Export deck TXT").Click();
        TestChecks.Contains("Deck list exported.", transfer.Find("[role='status']").TextContent);
        var exportedText = TestChecks.IsType<string>(TestChecks.Single(context.JSInterop.Invocations["spellbookStorage.download"]).Arguments[1]);
        var roundTrip = DeckListCodec.Parse(exportedText, "Round trip").Deck;
        TestChecks.AreEqual(4, roundTrip.Cards.Single(c => c.Name == "Lightning Bolt" && c.Section == "Main").Quantity);
        TestChecks.AreEqual(2, roundTrip.Cards.Single(c => c.Name == "Negate" && c.Section == "Sideboard").Quantity);
    }

    [TestMethod]
    public void SettingsImportReportsEmptyDeckAndDownloadFailureOnDeckListExport()
    {
        var emptyDeck = new Deck { Name = "Empty" };
        var populatedDeck = new Deck { Name = "Populated", Cards = [new DeckCard { Name = "Opt", Quantity = 4 }] };
        using var context = new BunitContext();
        SetupSettingsStorage(context, JsonSerializer.Serialize(new[] { emptyDeck, populatedDeck }));
        context.JSInterop.SetupVoid("spellbookStorage.download", _ => true)
            .SetException(new JSException("download denied"));
        context.Services.AddScoped<DeckStore>();
        var page = context.Render<Settings>();
        page.WaitForAssertion(() => TestChecks.Contains("Deck-list import and export", page.Markup));

        var transfer = page.FindComponent<Spellbook.Components.DeckListTransfer>();
        transfer.FindAll("button").Single(button => button.TextContent == "Export deck TXT").Click();
        TestChecks.Contains("This deck has no cards to export", transfer.Find("[role='alert']").TextContent);

        transfer.Find("select[aria-label='Deck to export']").Change("1");
        transfer.FindAll("button").Single(button => button.TextContent == "Export deck CSV").Click();
        TestChecks.Contains("Could not export the deck list", transfer.Find("[role='alert']").TextContent);
    }
}
