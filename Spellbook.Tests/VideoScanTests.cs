using System.Text.Json;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Assert = Microsoft.VisualStudio.TestTools.UnitTesting.Assert;
using Spellbook.Models;
using Spellbook.Pages;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class VideoScanTests
{
    [TestMethod]
    public void NearbySightingsDeduplicateAndStackEstimateRemainsEditable()
    {
        var candidates = VideoCardCandidateBuilder.Build([
            new(0, "Lightning Bolt\n{R}", null),
            new(.75, "Lightning Bolt\n{R}", 5),
            new(1.5, "Island\nBasic Land", null),
            new(4, "Lightning Bolt\n{R}", 300)
        ]);

        Assert.AreEqual(3, candidates.Count);
        Assert.AreEqual("Lightning Bolt", candidates[0].Name);
        Assert.AreEqual(5, candidates[0].Quantity);
        StringAssert.Contains(candidates[0].EstimateLabel, "low confidence");
        candidates[0].Quantity = 3;
        Assert.AreEqual(3, candidates[0].Quantity);
        Assert.IsFalse(candidates[1].HasStackEstimate);
        StringAssert.Contains(candidates[1].EstimateLabel, "enter quantity manually");
        Assert.AreEqual("Lightning Bolt", candidates[2].Name);
        Assert.AreEqual(1, candidates[2].Quantity);

        var sparse = VideoCardCandidateBuilder.Build([
            new(0, "Island\nBasic Land", null, 0),
            new(3.6, "Island\nBasic Land", null, 1)
        ]);
        Assert.AreEqual(1, sparse.Count, "Adjacent sparse samples from a long clip still describe the same card.");
    }

    [TestMethod]
    public void InvalidOcrAndEstimatesAreIgnoredAndSeparatedSightingsRemainDistinct()
    {
        var candidates = VideoCardCandidateBuilder.Build([
            new(0, "", 3),
            new(1, "Island", 1, 0),
            new(4, "island", 251, 2),
            new(7, "Forest", 2),
            new(8, "Forest", 250)
        ]);

        Assert.AreEqual(3, candidates.Count);
        Assert.AreEqual("Island", candidates[0].Name);
        Assert.AreEqual(1, candidates[0].Quantity);
        Assert.IsFalse(candidates[0].HasStackEstimate);
        Assert.AreEqual("island", candidates[1].Name);
        Assert.IsFalse(candidates[1].HasStackEstimate);
        Assert.AreEqual("Forest", candidates[2].Name);
        Assert.AreEqual(2, candidates[2].Quantity);
        Assert.IsTrue(candidates[2].HasStackEstimate);
    }

    [TestMethod]
    public void VideoReviewShowsEstimateAndRequiresExplicitAdd()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Video deck", Cards = [new DeckCard { Name = "Lightning Bolt", Quantity = 2 }] } }));
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        using var scan = JsonDocument.Parse("""{"frames":[{"time":0,"text":"Lightning Bolt\n{R}","stackCountEstimate":4},{"time":0.75,"text":"Lightning Bolt\n{R}","stackCountEstimate":4},{"time":1.5,"text":"Island\nBasic Land","stackCountEstimate":null}],"cancelled":false}""");
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.Instance.OnVideoScanProgress(1, 1, 3).GetAwaiter().GetResult();
        page.FindComponents<InputFile>()[0].UploadFiles(InputFileContent.CreateFromBinary([1], "scan.mp4", contentType: "video/mp4"));
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll("#card-video-preview").Count));
        var savesBeforeScan = context.JSInterop.Invocations.Count(i => i.Identifier == "spellbookStorage.set");

        page.FindAll("button").Single(b => b.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(2, page.FindAll(".video-candidate").Count));
        Assert.IsTrue(page.Markup.Contains("Estimated from visible edges: 4"));
        Assert.AreEqual(savesBeforeScan, context.JSInterop.Invocations.Count(i => i.Identifier == "spellbookStorage.set"));

        page.FindAll(".video-candidate input[type=number]")[0].Change("3");
        page.FindAll("button").Single(b => b.TextContent == "Add reviewed cards").Click();
        var saved = JsonSerializer.Deserialize<List<Deck>>(
            (string)context.JSInterop.Invocations.Last(i => i.Identifier == "spellbookStorage.set").Arguments[1]!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.AreEqual(5, saved.Single().Cards.Single(c => c.Name == "Lightning Bolt").Quantity);
        Assert.IsTrue(saved.Single().Cards.Any(c => c.Name == "Island"));
    }

    [TestMethod]
    public void ScanFailureKeepsOutcomeAndManualCaptureGuidanceVisible()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Video deck" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        context.JSInterop.Setup<System.Text.Json.JsonElement>("spellbookMedia.scanVideo", _ => true)
            .SetException(new JSException("OCR worker unavailable"));

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(InputFileContent.CreateFromBinary([1], "scan.mp4", contentType: "video/mp4"));
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("card-video-preview")));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Local video scanning failed. You can still capture a frame manually.")));
    }

    [TestMethod]
    public void NonadjacentSamplesAndUnknownSampleIndexesDoNotMergeDistantSightings()
    {
        var candidates = VideoCardCandidateBuilder.Build([
            new(12, "Island", 250, 4),
            new(0, "Island", 2, -1),
            new(3, "island", 1, 0),
            new(6, "Island", 300, -1),
            new(9, "Island", null, 2),
            new(1, "X", null),
            new(2, new string('A', 201), null)
        ]);
        Assert.AreEqual(5, candidates.Count);
        Assert.AreEqual(2, candidates[0].Quantity);
        Assert.IsTrue(candidates[0].HasStackEstimate);
        Assert.AreEqual(1, candidates[1].Quantity);
        Assert.IsFalse(candidates[1].HasStackEstimate);
        Assert.AreEqual(1, candidates[4].Quantity);
        Assert.IsFalse(candidates[4].HasStackEstimate);
    }

    [TestMethod]
    public void OcrSkipsUnusableLinesAndPreservesTheNextValidTitle()
    {
        Assert.AreEqual("", CardTitleExtractor.FromOcr(null));
        Assert.AreEqual("", CardTitleExtractor.FromOcr("X"));
        Assert.AreEqual("Island", CardTitleExtractor.FromOcr(new string('A', 201) + "\nX\nIsland"));
        Assert.AreEqual("Fire // Ice", CardTitleExtractor.FromOcr("Fire // Ice {U}"));
    }

    [TestMethod]
    public void CancelledScanOnlyAddsValidReviewedCandidates()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Video deck" } }));
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        using var scan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"Island","stackCountEstimate":2,"sampleIndex":0},
              {"time":3,"text":"Forest","stackCountEstimate":null,"sampleIndex":2},
              {"time":6,"text":"Mountain","stackCountEstimate":"unknown","sampleIndex":3}],
             "cancelled":true}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);
        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "scan.mp4", contentType: "video/mp4"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(3, page.FindAll(".video-candidate").Count));
        StringAssert.Contains(page.Markup, "Scan cancelled; review the cards found so far");

        page.FindAll(".video-candidate input[type=number]")[1].Change("0");
        page.FindAll(".video-candidate input[type=number]")[2].Change("251");
        page.FindAll("button").Single(button => button.TextContent == "Add reviewed cards").Click();

        var saved = JsonSerializer.Deserialize<List<Deck>>(
            (string)context.JSInterop.Invocations["spellbookStorage.set"].Last().Arguments[1]!,
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.AreEqual("Island", saved.Single().Cards.Single().Name);
        Assert.AreEqual(2, saved.Single().Cards.Single().Quantity);
        Assert.AreEqual(0, page.FindAll(".video-candidate").Count);
    }

    [TestMethod]
    public void IosUppercaseMovWithBlankMimeTypeAndEmptyClipAreHandledCleanly()
    {
        Assert.IsTrue(VideoCardCandidateBuilder.IsSupportedVideoFile("video/quicktime", "clip.bin"));
        Assert.IsTrue(VideoCardCandidateBuilder.IsSupportedVideoFile("", "20261107_031908000_iOS.MOV"));
        Assert.IsTrue(VideoCardCandidateBuilder.IsSupportedVideoFile(null, "clip.webm"));
        Assert.IsTrue(VideoCardCandidateBuilder.IsSupportedVideoFile("", "clip.m4v"));
        Assert.IsTrue(VideoCardCandidateBuilder.IsSupportedVideoFile("", "clip.mp4"));
        Assert.IsFalse(VideoCardCandidateBuilder.IsSupportedVideoFile("application/octet-stream", "notes.txt"));
        Assert.IsFalse(VideoCardCandidateBuilder.IsSupportedVideoFile(null, null));

        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "iOS MOV deck" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:ios-mov");
        context.JSInterop.SetupVoid("spellbookMedia.releaseVideo", _ => true).SetVoidResult();

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        var picker = page.FindComponents<InputFile>()[0];

        // 0-byte iCloud placeholder .MOV is rejected with an actionable message.
        picker.UploadFiles(InputFileContent.CreateFromBinary([], "20261107_031908000_iOS.MOV", contentType: ""));
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "The selected video file is empty"));
        Assert.AreEqual(0, page.FindAll("#card-video-preview").Count);

        // Real iOS uppercase .MOV with blank MIME type renders muted/playsinline/preload=auto preview.
        picker.UploadFiles(InputFileContent.CreateFromBinary([0, 0, 0, 20], "20261107_031908000_iOS.MOV", contentType: ""));
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll("#card-video-preview").Count));
        var videoEl = page.Find("#card-video-preview");
        Assert.IsTrue(videoEl.HasAttribute("muted"));
        Assert.IsTrue(videoEl.HasAttribute("playsinline"));
        Assert.AreEqual("auto", videoEl.GetAttribute("preload"));
    }

    [TestMethod]
    public void UncertainOcrMatchesAreFlaggedForReviewInsteadOfSilentlyDiscarded()
    {
        var candidates = VideoCardCandidateBuilder.Build([
            new(0, "L1ghtning B|lt", null, 0, 48.5),
            new(0.75, "L1ghtning B|lt", null, 1, 88.0),
            new(2.0, "Island", null, 2, 55.0),
            new(2.5, "Island", null, 3, 92.0),
            new(5.0, "Swamp", null, 4, 62.0),
            new(7.5, "12345", null, 5, 95.0),
            new(10.0, "Plains", null, 6, double.NaN)
        ]);

        Assert.AreEqual(4, candidates.Count);
        Assert.IsTrue(candidates[0].IsUncertainName, "Noisy OCR glyph '|' remains flagged for review even after higher confidence frame.");
        StringAssert.Contains(candidates[0].ReviewLabel, "Uncertain OCR match");
        Assert.IsFalse(candidates[1].IsUncertainName, "Improved clean OCR confidence clears uncertainty on merged sightings.");
        Assert.AreEqual("", candidates[1].ReviewLabel);
        Assert.AreEqual(92.0, candidates[1].OcrConfidence);
        Assert.IsTrue(candidates[2].IsUncertainName, "Low OCR confidence (<70) flags Swamp for user verification.");
        Assert.IsFalse(candidates[3].IsUncertainName, "Non-finite confidence falls back to title noise check only.");
    }

    [TestMethod]
    public void MultiCardFramesUseSpatialTitleSegmentsInsteadOfFirstFullFrameLine()
    {
        var candidates = VideoCardCandidateBuilder.Build([
            new(0, """
                mat, mm 0 eA .
                l(( Baneslayer Angel < | ((Adarkar Vi
                Flying, first strike, lifelink, protection
                Oblivion Ring
                """, null, 0, 42, [
                    new("Baneslayer Angel", 75.4),
                    new("Adarkar Vi", 47.6),
                    new("Flying, first strike, lifelink, protection", 82),
                    new("Oblivion Ring", 91.3)
                ]),
            new(.8, "not a card title", null, 1, 35, [
                new("Baneslayer Angel", 88),
                new("Adarkar Vi", 51),
                new("Oblivion Ring", 94)
            ])
        ]);

        var expected = new[] { "Baneslayer Angel", "Adarkar Vi", "Oblivion Ring" };
        var actual = candidates.Select(candidate => candidate.Name).ToArray();
        Assert.AreEqual(expected.Length, actual.Length, string.Join(" | ", actual));
        CollectionAssert.AreEqual(expected, actual);
        Assert.IsTrue(candidates[1].IsUncertainName);
        Assert.AreEqual(88, candidates[0].OcrConfidence);
        Assert.AreEqual(94, candidates[2].OcrConfidence);
    }

    [TestMethod]
    public void CardTitleExtractionPreservesValidShortAndKeywordTitles()
    {
        Assert.AreEqual("Lightning Bolt", CardTitleExtractor.Candidate("Lightning Bolt {R}")?.Name);
        Assert.AreEqual("Incinerate", CardTitleExtractor.Candidate("Incinerate 1 R")?.Name);
        Assert.AreEqual("Incinerate", CardTitleExtractor.Candidate("Incinerate {1}{R}")?.Name);
        Assert.AreEqual("Gilded Lotus", CardTitleExtractor.Candidate("Gilded Lotus 5")?.Name);
        Assert.AreEqual("Platinum Angel", CardTitleExtractor.Candidate("Platinum Angel 7")?.Name);
        Assert.AreEqual("Ornithopter", CardTitleExtractor.Candidate("Ornithopter 0")?.Name);
        Assert.AreEqual("Juggernaut", CardTitleExtractor.Candidate("Juggernaut 4")?.Name);
        Assert.IsNull(CardTitleExtractor.Candidate("Scry 1"));
        Assert.IsNull(CardTitleExtractor.Candidate("Crew 3"));
        Assert.IsNull(CardTitleExtractor.Candidate("Toxic 1"));
        Assert.IsNull(CardTitleExtractor.Candidate("Annihilator 6"));
        Assert.IsNull(CardTitleExtractor.Candidate("Dredge 6"));
        Assert.IsNull(CardTitleExtractor.Candidate("Fabricate 3"));
        Assert.IsNull(CardTitleExtractor.Candidate("Ward 2"));
        Assert.IsNull(CardTitleExtractor.Candidate("Equip 2"));
        Assert.IsNull(CardTitleExtractor.Candidate("Creature — Angel"));

        var candidates = CardTitleExtractor.CandidatesFromOcr("""
            Land Tax
            Battle Hymn
            Return to Dust
            Artifact Mutation
            Opt
            Fog
            Pox
            War Tax
            Orc Spy
            Roc Egg
            Assembly-Worker
            Man-o'-War
            Will-o'-the-Wisp
            SOL RING
            LIGHTNING BOLT
            COUNTERSPELL
            Light 'Em Up
            It Doesn't Add Up
            Instant
            Sorcery
            Enchantment
            Basic Land
            Legendary Enchantment
            Flying
            First strike
            Lifelink
            Vigilance
            Deathtouch
            Double strike
            Flying, first strike, lifelink
            Creature - Angel
            """);

        CollectionAssert.AreEqual(
            new[]
            {
                "Land Tax", "Battle Hymn", "Return to Dust", "Artifact Mutation", "Opt", "Fog", "Pox",
                "War Tax", "Orc Spy", "Roc Egg", "Assembly-Worker", "Man-o'-War", "Will-o'-the-Wisp",
                "SOL RING", "LIGHTNING BOLT", "COUNTERSPELL", "Light 'Em Up", "It Doesn't Add Up",
                "Flying", "First strike", "Lifelink", "Vigilance", "Deathtouch", "Double strike"
            },
            candidates.Select(candidate => candidate.Name).ToArray());
    }

    [TestMethod]
    public void CardCreditsAndNonTitleRowsDoNotBecomeConfidentCandidates()
    {
        Assert.IsNull(CardTitleExtractor.Candidate("Illus. Christopher Moeller", 95));
        Assert.IsNull(CardTitleExtractor.Candidate("Illustration by Mark Tedin", 95));
        Assert.IsNull(CardTitleExtractor.Candidate("Wizards of the Coast", 95));
        Assert.IsNull(CardTitleExtractor.Candidate("© 2026 Wizards of the Coast. All rights reserved.", 95));
        Assert.AreEqual(
            "Lightning Bolt",
            CardTitleExtractor.FromOcr("Illus. Christopher Moeller\nWizards of the Coast\nLightning Bolt"));

        var candidates = VideoCardCandidateBuilder.Build([
            new(0, "", null, 0, 99, [
                new("Chris Rahn", 95, false, 10),
                new("Artist's Talent", 96, true, 24),
                new("Illus. Christopher Moeller", 99, false, 10),
                new("Wizard's Rock", 95, true, 23)
            ])
        ]);

        CollectionAssert.AreEqual(
            new[] { "Artist's Talent", "Wizard's Rock" },
            candidates.Select(candidate => candidate.Name).ToArray());
        Assert.IsTrue(candidates.All(candidate => candidate.IsLikelyTitleRow == true));
    }

    [TestMethod]
    public void StructuredFramesPreserveDistinctShortAndNearbyCardTitles()
    {
        var sameFrame = VideoCardCandidateBuilder.Build([
            new(0, "", null, 0, 20, [
                new("Fireball", 96),
                new("Firebolt", 95),
                new("Opt", 92),
                new("Fog", 91),
                new("Pox", 90)
            ])
        ]);
        CollectionAssert.AreEqual(
            new[] { "Fireball", "Firebolt", "Opt", "Fog", "Pox" },
            sameFrame.Select(candidate => candidate.Name).ToArray());

        var nearbyFrames = VideoCardCandidateBuilder.Build([
            new(0, "", null, 0, 20, [new("Nature's Claim", 92)]),
            new(.75, "", null, 1, 20, [new("Nature's Charm", 93)])
        ]);
        CollectionAssert.AreEqual(
            new[] { "Nature's Claim", "Nature's Charm" },
            nearbyFrames.Select(candidate => candidate.Name).ToArray());

        var uncertainRepeated = VideoCardCandidateBuilder.Build([
            new(0, "", null, 0, 50, [
                new("Fireball", 60),
                new("Firebolt", 61)
            ]),
            new(.75, "", null, 1, 50, [
                new("Fireball", 62),
                new("Firebolt", 63)
            ])
        ]);
        CollectionAssert.AreEqual(
            new[] { "Fireball", "Firebolt" },
            uncertainRepeated.Select(candidate => candidate.Name).ToArray());
        Assert.IsTrue(uncertainRepeated.All(candidate => candidate.Sightings == 2));

        var ambiguousAbilities = VideoCardCandidateBuilder.Build([
            new(0, "", null, 0, 50, [
                new("Lifelink", 96),
                new("Deathtouch", 95),
                new("Double strike", 97)
            ])
        ]);
        CollectionAssert.AreEqual(
            new[] { "Lifelink", "Deathtouch", "Double strike" },
            ambiguousAbilities.Select(candidate => candidate.Name).ToArray());
        Assert.IsTrue(ambiguousAbilities.All(candidate => candidate.IsUncertainName));
    }

    [TestMethod]
    public void ExactSightingsAreConsumedBeforeFuzzyCandidates()
    {
        var candidates = VideoCardCandidateBuilder.Build([
            new(0, "", null, 0, 50, [new("Fireball", 60)]),
            new(.75, "", null, 1, 50, [
                new("Firebolt", 61),
                new("Fireball", 62)
            ])
        ]);

        Assert.AreEqual(1, candidates.Count);
        Assert.AreEqual("Fireball", candidates[0].Name);
        Assert.AreEqual(2, candidates[0].Sightings);

        var fuzzyOnly = VideoCardCandidateBuilder.Build([
            new(0, "", null, 0, 50, [new("Fireball", 60)]),
            new(.75, "", null, 1, 50, [new("Firebolt", 61)])
        ]);
        Assert.AreEqual(1, fuzzyOnly.Count);
        Assert.AreEqual("Firebolt", fuzzyOnly[0].Name);
        Assert.AreEqual(2, fuzzyOnly[0].Sightings);
    }

    [TestMethod]
    public void SpatiallyDistinctSameNameSightingsRemainSeparateAndSkipStackEstimate()
    {
        var singleFrame = VideoCardCandidateBuilder.Build([
            new(0, "", 7, 0, 95, [
                new("Forest", 97),
                new("Forest", 96)
            ])
        ]);

        Assert.AreEqual(2, singleFrame.Count);
        Assert.IsTrue(singleFrame.All(candidate => candidate.Quantity == 1));
        Assert.IsTrue(singleFrame.All(candidate => !candidate.HasStackEstimate));

        var repeated = VideoCardCandidateBuilder.Build([
            new(0, "", 7, 0, 95, [
                new("Forest", 97),
                new("Forest", 96)
            ]),
            new(.75, "", 8, 1, 95, [
                new("Forest", 98),
                new("Forest", 97)
            ])
        ]);

        Assert.AreEqual(2, repeated.Count);
        Assert.IsTrue(repeated.All(candidate => candidate.Sightings == 2));
        Assert.IsTrue(repeated.All(candidate => candidate.Quantity == 1));
        Assert.IsTrue(repeated.All(candidate => !candidate.HasStackEstimate));
    }

    [TestMethod]
    public void RawMultiCardOcrKeepsLikelyTitlesAndDropsBackgroundAndRulesText()
    {
        var candidates = CardTitleExtractor.CandidatesFromOcr("""
            mat, mm 0 eA .
            or BS 1 \ (Rar 5
            l(( Baneslayer Angel < | ((Adarkar Vi
            Flying, first strike, lifelink, protection
            Creature - Angel
            ((Oblivion Ring
            Counterspell {U}{U}
            Gilded Lotus 5
            12345
            """);

        CollectionAssert.AreEqual(
            new[] { "Baneslayer Angel", "Adarkar Vi", "Oblivion Ring", "Counterspell", "Gilded Lotus" },
            candidates.Select(candidate => candidate.Name).ToArray());
    }

    [TestMethod]
    public void VideoCandidateVerificationCorrectsNamesOnlyAfterExplicitAction()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Verification deck" } }));
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.fuzzy", _ => true)
            .SetResult(new ScryfallCard { Name = "Adarkar Valkyrie" });
        using var scan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"raw OCR not sent","segments":[{"text":"Adarkar Vi","confidence":80}],"sampleIndex":0}
             ],"cancelled":false}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "scan.mov", contentType: "video/quicktime"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll(".video-candidate").Count));
        Assert.AreEqual(0, context.JSInterop.Invocations["spellbookScryfall.fuzzy"].Count);

        page.FindAll("button").Single(button => button.TextContent == "Verify candidate names with Scryfall").Click();
        page.WaitForAssertion(() =>
        {
            Assert.AreEqual("Adarkar Valkyrie", page.Find(".video-candidate input").GetAttribute("value"));
            StringAssert.Contains(page.Markup, "Corrected 1 candidate name(s)");
        });
        var lookup = TestChecks.Single(context.JSInterop.Invocations["spellbookScryfall.fuzzy"]);
        Assert.AreEqual("Adarkar Vi", lookup.Arguments[0]);
        Assert.IsFalse(lookup.Arguments.Any(argument => string.Equals(argument?.ToString(), "raw OCR not sent", StringComparison.Ordinal)));

        page.Find(".video-candidate input").Input("Adarkar Valkyrie");
        page.WaitForAssertion(() =>
        {
            TestChecks.DoesNotContain("Spelling corrected with Scryfall", page.Markup);
            StringAssert.Contains(page.Markup, "Uncertain OCR match");
        });
    }

    [TestMethod]
    public void StructuredVideoEvidenceDropsNoiseMergesOcrVariantsAndAvoidsFalseStackCounts()
    {
        var candidates = VideoCardCandidateBuilder.Build([
            new(0, "background OCR", 45, 0, 30, [
                new("Gilded Lotu", 66),
                new("Baneslayer Angel", 92)
            ]),
            new(.75, "background OCR", 45, 1, 28, [
                new("Gilded Lotus", 94)
            ]),
            new(1.5, "background OCR", 45, 2, 27, [
                new("Cio on", 91),
                new("SingleNoise", 98)
            ])
        ]);

        Assert.AreEqual(2, candidates.Count);
        CollectionAssert.AreEqual(
            new[] { "Gilded Lotus", "Baneslayer Angel" },
            candidates.Select(candidate => candidate.Name).ToArray());
        Assert.AreEqual(2, candidates[0].Sightings);
        Assert.IsTrue(candidates.All(candidate => candidate.Quantity == 1));
        Assert.IsTrue(candidates.All(candidate => !candidate.HasStackEstimate));
    }

    [TestMethod]
    public void VideoCandidateVerificationFailurePreservesEditableCandidates()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Offline verification" } }));
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.fuzzy", _ => true)
            .SetException(new JSException("Scryfall unavailable"));
        using var scan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"raw OCR stays local","segments":[{"text":"Adarkar Vi","confidence":80}],"sampleIndex":0}
             ],"cancelled":false}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "scan.mov", contentType: "video/quicktime"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual("Adarkar Vi", page.Find(".video-candidate input").GetAttribute("value")));

        page.FindAll("button").Single(button => button.TextContent == "Verify candidate names with Scryfall").Click();

        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "Existing candidates and edits were preserved"));
        Assert.AreEqual("Adarkar Vi", page.Find(".video-candidate input").GetAttribute("value"));
        Assert.AreEqual(0, context.JSInterop.Invocations.Count(invocation => invocation.Identifier == "spellbookStorage.set"));
    }

    [TestMethod]
    public void SpellingVerificationDoesNotHideDetectionUncertainty()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Ambiguous OCR" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.fuzzy", _ => true)
            .SetResult(new ScryfallCard { Name = "Lifelink" });
        using var scan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"Lifelink","segments":[{"text":"Lifelink","confidence":96}],"sampleIndex":0}
             ],"cancelled":false}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "ability.mov", contentType: "video/quicktime"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll(".video-candidate-uncertain").Count));

        page.FindAll("button").Single(button => button.TextContent == "Verify candidate names with Scryfall").Click();

        page.WaitForAssertion(() =>
        {
            Assert.AreEqual("Lifelink", page.Find(".video-candidate input").GetAttribute("value"));
            Assert.AreEqual(1, page.FindAll(".video-candidate-uncertain").Count);
        });
    }

    [TestMethod]
    public void VideoCandidateVerificationPreservesSeparateReviewedQuantities()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Two stacks" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.fuzzy", _ => true)
            .SetResult(new ScryfallCard { Name = "Lightning Bolt" });
        using var scan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"Lightning Bolt","stackCountEstimate":3,"sampleIndex":0},
              {"time":4,"text":"Lightning Bolt","stackCountEstimate":2,"sampleIndex":5}
             ],"cancelled":false}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "stacks.mov", contentType: "video/quicktime"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(2, page.FindAll(".video-candidate").Count));

        page.FindAll("button").Single(button => button.TextContent == "Verify candidate names with Scryfall").Click();

        page.WaitForAssertion(() => Assert.AreEqual(2, page.FindAll(".video-candidate").Count));
        CollectionAssert.AreEqual(
            new[] { "3", "2" },
            page.FindAll(".video-candidate input[type=number]").Select(input => input.GetAttribute("value")).ToArray());
    }

    [TestMethod]
    public async Task DelayedVerificationDoesNotOverwriteNewerCandidateEdits()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Pending edit" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        using var scan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"Adarkar Vi","segments":[{"text":"Adarkar Vi","confidence":80}],"sampleIndex":0}
             ],"cancelled":false}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);
        var delayedJs = new DelayedFuzzyJsRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(delayedJs);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "pending.mov", contentType: "video/quicktime"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll(".video-candidate").Count));

        var verification = page.FindAll("button")
            .Single(button => button.TextContent == "Verify candidate names with Scryfall")
            .ClickAsync();
        await delayedJs.LookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        page.Find(".video-candidate input").Input("Adarkar Valkyrie, edited");
        delayedJs.Complete(new ScryfallCard { Name = "Adarkar Valkyrie" });
        await verification;

        page.WaitForAssertion(() =>
        {
            Assert.AreEqual(
                "Adarkar Valkyrie, edited",
                page.Find(".video-candidate input").GetAttribute("value"));
            TestChecks.DoesNotContain("Spelling corrected with Scryfall", page.Markup);
        });
    }

    [TestMethod]
    public async Task ClearingScanDuringVerificationReleasesNewMediaControls()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Pending verification" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        using var scan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"Adarkar Vi","segments":[{"text":"Adarkar Vi","confidence":80}],"sampleIndex":0}
             ],"cancelled":false}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);
        var delayedJs = new DelayedFuzzyJsRuntime(context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IJSRuntime>(delayedJs);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "first.mov", contentType: "video/quicktime"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll(".video-candidate").Count));

        var verification = page.FindAll("button")
            .Single(button => button.TextContent == "Verify candidate names with Scryfall")
            .ClickAsync();
        await delayedJs.LookupStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.IsTrue(page.Find(".video-candidate input").HasAttribute("disabled"));

        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([2], "second.mov", contentType: "video/quicktime"));
        page.WaitForAssertion(() =>
        {
            Assert.AreEqual(0, page.FindAll(".video-candidate").Count);
            Assert.IsFalse(page.FindAll("button").Single(button => button.TextContent == "Scan video for cards")
                .HasAttribute("disabled"));
        });

        delayedJs.Complete(new ScryfallCard { Name = "Adarkar Valkyrie" });
        await verification;
        Assert.AreEqual(0, page.FindAll(".video-candidate").Count);
        Assert.IsFalse(page.FindAll("button").Single(button => button.TextContent == "Scan video for cards")
            .HasAttribute("disabled"));
    }

    [TestMethod]
    public void VideoScanOutcomesAndFailureMessagesCoverIosMovEdgeCases()
    {
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanCompletion(0, false, true, 2, 0),
            "Scan cancelled before any cards were found");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanCompletion(2, true, false, 4, 0),
            "Uncertain OCR matches are flagged for verification");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanCompletion(2, false, false, 4, 0),
            "Scan complete. Review 2 candidate(s).");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanCompletion(0, false, false, 0, 0),
            "No video frames could be decoded");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanCompletion(0, false, false, 3, 3),
            "frames appeared blank or lacked visible card text");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanCompletion(0, false, false, 3, 1),
            "no readable card titles were found");

        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanFailure("[VIDEO_CODEC_UNSUPPORTED] HEVC/HDR .MOV codec"),
            "HEVC/HDR .MOV");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanFailure("Unsupported HEVC video"),
            "HEVC/HDR .MOV");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanFailure("[VIDEO_NO_VISUAL_TRACK] width is 0"),
            "No decodable video image track");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanFailure("[VIDEO_TIMEOUT] Video frame timed out"),
            "Timed out waiting for video frames");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanFailure("Video metadata timed out"),
            "Timed out waiting for video frames");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeScanFailure("OCR library could not load"),
            "Local video scanning failed. You can still capture a frame manually.");
        Assert.AreEqual(
            "Local video scanning failed. You can still capture a frame manually.",
            VideoCardCandidateBuilder.DescribeScanFailure(null));

        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeCaptureFailure("[VIDEO_CODEC_UNSUPPORTED]"),
            "cannot decode the video track");
        StringAssert.Contains(
            VideoCardCandidateBuilder.DescribeCaptureFailure("[VIDEO_NO_VISUAL_TRACK]"),
            "cannot decode the video track");
        Assert.AreEqual(
            "Could not capture this frame. Pause the video and wait for the image to load.",
            VideoCardCandidateBuilder.DescribeCaptureFailure(null));
    }

    [TestMethod]
    public void MovScanRendersUncertainCandidateAndActionableCodecOrZeroCardMessages()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "iOS MOV deck" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:ios-mov");
        context.JSInterop.SetupVoid("spellbookMedia.releaseVideo", _ => true).SetVoidResult();

        using var uncertainScan = JsonDocument.Parse("""
            {"frames":[
              {"time":0,"text":"Avacyn, Angel of Hope","ocrConfidence":52.5,"stackCountEstimate":null,"sampleIndex":0}],
             "cancelled":false,"sampledFrames":1,"uniformFrames":0}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(uncertainScan.RootElement);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1, 2], "20261107_031908000_iOS.MOV", contentType: "video/quicktime"));
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll("#card-video-preview").Count));

        page.FindAll("button").Single(b => b.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll(".video-candidate-uncertain").Count));
        StringAssert.Contains(page.Markup, "Uncertain OCR matches are flagged for verification.");

        // HEVC codec failure renders actionable recovery message rather than silent no-op.
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true)
            .SetException(new JSException("[VIDEO_CODEC_UNSUPPORTED] HEVC/HDR .MOV codec could not be decoded"));
        page.FindAll("button").Single(b => b.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "convert the clip to H.264 MP4"));

        // Capture frame codec failure also renders specific message.
        context.JSInterop.Setup<string>("spellbookMedia.captureFrame", _ => true)
            .SetException(new JSException("[VIDEO_NO_VISUAL_TRACK] This video has no decodable visual frames"));
        page.FindAll("button").Single(b => b.TextContent == "Capture selected video frame").Click();
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "cannot decode the video track"));

        // Blank/uniform frames with 0 cards give explicit iPhone Play-once guidance.
        using var blankScan = JsonDocument.Parse("""
            {"frames":[{"time":0,"text":"","ocrConfidence":0,"stackCountEstimate":null,"sampleIndex":0}],
             "cancelled":false,"sampledFrames":1,"uniformFrames":1}
            """);
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(blankScan.RootElement);
        page.FindAll("button").Single(b => b.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "tap Play once on the video preview"));
    }

    [TestMethod]
    public void OversizedVideoIsRejectedBeforeLocalScanning()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Video deck" } }));
        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));

        var method = typeof(Home).GetMethod("MediaSelected", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var args = new InputFileChangeEventArgs([new SizedBrowserFile("clip.mp4", "video/mp4", 250_000_001)]);
        page.InvokeAsync(() =>
        {
            ((Task)method!.Invoke(page.Instance, [args])!).GetAwaiter().GetResult();
            typeof(ComponentBase).GetMethod(
                "StateHasChanged",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(page.Instance, null);
        }).GetAwaiter().GetResult();

        StringAssert.Contains(page.Markup, "Video exceeds the 250 MB limit.");
        Assert.AreEqual(0, page.FindAll("#card-video-preview").Count);
    }

    [TestMethod]
    public async Task ActiveVideoScanReportsProgressAndSurvivesAFailedCancel()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Video deck" } }));
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        var scan = context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true);
        context.JSInterop.SetupVoid("spellbookMedia.cancelVideoScan", _ => true)
            .SetException(new JSException("frame in progress"));

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "scan.mp4", contentType: "video/mp4"));
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll("#card-video-preview").Count));

        var click = page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").ClickAsync();
        page.WaitForAssertion(() => Assert.AreEqual(1, context.JSInterop.Invocations["spellbookMedia.scanVideo"].Count));
        var generation = (int)context.JSInterop.Invocations["spellbookMedia.scanVideo"].Single().Arguments[2]!;
        await page.InvokeAsync(() => page.Instance.OnVideoScanProgress(generation, 2, 5));
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "Scanning local frames: 2 of 5."));

        page.FindAll("button").Single(button => button.TextContent == "Cancel video scan").Click();
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "Could not stop the scan"));

        using var document = JsonDocument.Parse("""{"frames":[],"cancelled":true}""");
        scan.SetResult(document.RootElement.Clone());
        await click;
    }

    [TestMethod]
    public void UnmatchedVideoCandidateNamesStayUnverified()
    {
        using var context = new BunitContext();
        context.Services.AddScoped<DeckStore>();
        context.JSInterop.Setup<string?>("spellbookStorage.get", _ => true)
            .SetResult(JsonSerializer.Serialize(new[] { new Deck { Name = "Video deck" } }));
        context.JSInterop.SetupVoid("spellbookStorage.set", _ => true).SetVoidResult();
        context.JSInterop.Setup<string>("spellbookMedia.prepareVideo", _ => true).SetResult("blob:video");
        using var scan = JsonDocument.Parse("""{"frames":[{"time":0,"text":"Not A Real Card","stackCountEstimate":null}],"cancelled":false}""");
        context.JSInterop.Setup<JsonElement>("spellbookMedia.scanVideo", _ => true).SetResult(scan.RootElement);
        context.JSInterop.Setup<ScryfallCard?>("spellbookScryfall.fuzzy", _ => true).SetResult(null);

        var page = context.Render<Home>();
        page.WaitForAssertion(() => Assert.IsTrue(page.Markup.Contains("Add a card")));
        page.FindComponents<InputFile>()[0].UploadFiles(
            InputFileContent.CreateFromBinary([1], "scan.mp4", contentType: "video/mp4"));
        page.FindAll("button").Single(button => button.TextContent == "Scan video for cards").Click();
        page.WaitForAssertion(() => Assert.AreEqual(1, page.FindAll(".video-candidate").Count));
        page.FindAll("button").Single(button => button.TextContent == "Verify candidate names with Scryfall").Click();
        page.WaitForAssertion(() => StringAssert.Contains(page.Markup, "did not match"));
    }

    private sealed class SizedBrowserFile(string name, string contentType, long size) : IBrowserFile
    {
        public string Name => name;
        public DateTimeOffset LastModified => DateTimeOffset.UnixEpoch;
        public long Size => size;
        public string ContentType => contentType;
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("The oversized video must be rejected before it is read.");
    }

    private sealed class DelayedFuzzyJsRuntime(IJSRuntime inner) : IJSRuntime
    {
        private readonly TaskCompletionSource<ScryfallCard?> lookup =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> LookupStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Complete(ScryfallCard card) => lookup.SetResult(card);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            InvokeAsync<TValue>(identifier, CancellationToken.None, args);

        public ValueTask<TValue> InvokeAsync<TValue>(
            string identifier,
            CancellationToken cancellationToken,
            object?[]? args)
        {
            if (identifier == "spellbookScryfall.fuzzy")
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
}
