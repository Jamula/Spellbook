using Microsoft.VisualStudio.TestTools.UnitTesting;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using Spellbook.Layout;
using Spellbook.Services;

namespace Spellbook.Tests;

[TestClass]
public sealed class FeedbackLinkTests
{
    private static BunitContext Context(
        bool configured = true,
        bool videoUploadsEnabled = true,
        long maxVideoBytes = FeedbackVideoPolicy.MaxBytes,
        int maxVideoDurationSeconds = FeedbackVideoPolicy.MaxDurationSeconds)
    {
        var context = new BunitContext();
        context.JSInterop.Setup<FeedbackOpenResult>("spellbookFeedback.open", _ => true)
            .SetResult(new FeedbackOpenResult(configured, videoUploadsEnabled, maxVideoBytes, maxVideoDurationSeconds));
        context.JSInterop.SetupVoid("spellbookFeedback.close", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("spellbookFeedback.openVideoPicker", _ => true).SetVoidResult();
        context.JSInterop.SetupVoid("spellbookFeedback.clearVideo", _ => true).SetVoidResult();
        return context;
    }

    private static FeedbackVideoSelection ValidVideo(
        string name = "scan-bug.mp4",
        string contentType = "video/mp4",
        long sizeBytes = 2_048_000,
        double durationSeconds = 12.4,
        string previewUrl = "blob:spellbook/video-1") =>
        new(true, true, name, contentType, sizeBytes, durationSeconds, previewUrl, null);

    [TestMethod]
    public void FeedbackOpensInAppDialogWithoutReadingDecksOrNavigatingToGitHub()
    {
        using var context = Context();
        var page = context.Render<MainLayout>(p => p.Add(x => x.Body,
            (RenderFragment)(builder => builder.AddContent(0, "Private deck: Confidential collection"))));
        page.Find(".feedback-link").Click();
        TestChecks.AreEqual("dialog", page.Find(".feedback-dialog").TagName.ToLowerInvariant());
        TestChecks.Contains("issues are public", page.Markup, StringComparison.OrdinalIgnoreCase);
        TestChecks.Empty(page.FindAll("a[href*='/issues/new']"));
        TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.open"]);
        TestChecks.DoesNotContain("Confidential collection", page.Find(".feedback-dialog").TextContent);
        var version = page.Find(".brand-version").TextContent;
        TestChecks.Matches(@"^v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$", version);
        TestChecks.DoesNotContain("+", version);
        page.Find(".feedback-actions .secondary").Click();
        TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.close"]);
    }

    [TestMethod]
    public void UnconfiguredServiceDisablesSubmitAndProvidesDirectIssueFallback()
    {
        using var context = Context(configured: false, videoUploadsEnabled: false);
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        TestChecks.Contains("In-app feedback is unavailable", page.Markup);
        TestChecks.AreEqual("https://github.com/Jamula/Spellbook/issues/new", page.Find("a[href*=\"/issues/new\"]").GetAttribute("href"));
        var submit = page.Find(".feedback-actions button:last-child");
        TestChecks.IsTrue(submit.HasAttribute("disabled"));
        page.Find("#feedback-subject").Input("Hi");
        page.Find("#feedback-details").Input("short");
        TestChecks.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
        TestChecks.Empty(context.JSInterop.Invocations["spellbookFeedback.submit"]);
    }

    [TestMethod]
    public void MissingVideoStorageBindingDisablesVideoPickerWhileKeepingTextSubmissionWorking()
    {
        using var context = Context(configured: true, videoUploadsEnabled: false);
        context.JSInterop.Setup<string>("spellbookFeedback.submit", _ => true)
            .SetResult("https://github.com/Jamula/Spellbook/issues/210");
        var page = context.Render<FeedbackLink>();

        page.Find(".feedback-link").Click();

        TestChecks.Contains("Optional video attachments are currently unavailable", page.Markup);
        TestChecks.Empty(page.FindAll("#feedback-video"));

        page.Find("#feedback-subject").Input("Text-only report");
        page.Find("#feedback-details").Input("Text-only feedback keeps working when R2 is not bound.");
        page.Find(".feedback-consent input").Change(true);
        page.Find(".feedback-actions button:last-child").Click();

        page.WaitForAssertion(() => TestChecks.Contains("feedback was submitted", page.Markup));
        var invocation = TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.submit"]);
        TestChecks.AreEqual(false, invocation.Arguments[3]);
        TestChecks.AreEqual(false, invocation.Arguments[4]);
    }

    [TestMethod]
    [DataRow("https://github.com/Jamula/Spellbook/issues/123", true)]
    [DataRow("https://example.net/looks-like-an-issue", false)]
    public void FeedbackSubmissionConfirmsOnlyExpectedGitHubIssueLinks(string returnedUrl, bool valid)
    {
        using var context = Context();
        context.JSInterop.Setup<string>("spellbookFeedback.submit", _ => true).SetResult(returnedUrl);
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input("Missing card ability");
        page.Find("#feedback-details").Input("Opening a card does not display its abilities yet.");
        TestChecks.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
        page.Find(".feedback-consent input").Change(true);
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
        page.Find(".feedback-actions button:last-child").Click();
        if (valid)
        {
            page.WaitForAssertion(() => TestChecks.Contains("feedback was submitted", page.Markup));
            TestChecks.AreEqual(returnedUrl, page.Find("a[href*='/issues/123']").GetAttribute("href"));
        }
        else
        {
            page.WaitForAssertion(() => TestChecks.Contains("could not be submitted", page.Markup));
            TestChecks.Empty(page.FindAll("a[href*='/issues/123']"));
        }
        var invocation = TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.submit"]);
        TestChecks.AreEqual("Bug", invocation.Arguments[0]);
        TestChecks.AreEqual("Missing card ability", invocation.Arguments[1]);
        TestChecks.AreEqual("Opening a card does not display its abilities yet.", invocation.Arguments[2]);
        TestChecks.AreEqual(false, invocation.Arguments[3]);
        TestChecks.AreEqual(false, invocation.Arguments[4]);
    }

    [TestMethod]
    public void VideoAttachmentRequiresExplicitPublicConsentAndSupportsPreviewReplaceRemoveAndSubmit()
    {
        using var context = Context(configured: true, videoUploadsEnabled: true);
        context.JSInterop.Setup<FeedbackVideoSelection>("spellbookFeedback.inspectSelectedVideo", _ => true)
            .SetResult(ValidVideo("scan-glare.mov", "video/quicktime", 3_145_728, 18.2, "blob:spellbook/mov-1"));
        context.JSInterop.Setup<string>("spellbookFeedback.submit", _ => true)
            .SetResult("https://github.com/Jamula/Spellbook/issues/412");

        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();

        var fileInput = page.Find("#feedback-video");
        TestChecks.AreEqual("video/mp4,video/quicktime,video/webm,.mp4,.mov,.webm", fileInput.GetAttribute("accept"));

        page.Find("#feedback-subject").Input("Video scan missed card title");
        page.Find("#feedback-details").Input("Attached a short clip showing glare on the card frame.");
        page.Find(".feedback-consent input").Change(true);
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        // Attach video: preview renders and submit is blocked until explicit video public consent is checked.
        fileInput.Change("scan-glare.mov");
        var videoEl = page.Find("video.feedback-video-preview");
        TestChecks.AreEqual("blob:spellbook/mov-1", videoEl.GetAttribute("src"));
        TestChecks.Contains("scan-glare.mov", page.Find(".feedback-video-meta").TextContent);
        TestChecks.Contains("3 MiB", page.Find(".feedback-video-meta").TextContent);
        TestChecks.Contains("18s", page.Find(".feedback-video-meta").TextContent);
        TestChecks.Contains("local filename stays on your device", page.Markup);
        TestChecks.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        // Replace button opens file picker cleanly.
        page.Find(".feedback-video-actions button:first-child").Click();
        TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.openVideoPicker"]);

        // Confirm public video sharing -> submit becomes enabled.
        page.Find(".feedback-video-consent input").Change(true);
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        // Remove video -> preview and video consent disappear, text-only submit remains enabled.
        page.Find(".feedback-video-actions button:last-child").Click();
        TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.clearVideo"]);
        TestChecks.Empty(page.FindAll("video.feedback-video-preview"));
        TestChecks.Empty(page.FindAll(".feedback-video-consent"));
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        // Re-attach and submit with video consent.
        fileInput.Change("scan-glare.mov");
        TestChecks.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
        page.Find(".feedback-video-consent input").Change(true);
        page.Find(".feedback-actions button:last-child").Click();

        page.WaitForAssertion(() => TestChecks.Contains("feedback and video attachment were submitted", page.Markup));
        TestChecks.AreEqual("https://github.com/Jamula/Spellbook/issues/412", page.Find("a[href*='/issues/412']").GetAttribute("href"));
        TestChecks.Empty(page.FindAll("video.feedback-video-preview"));
        var invocation = TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.submit"]);
        TestChecks.AreEqual(true, invocation.Arguments[3]);
        TestChecks.AreEqual(true, invocation.Arguments[4]);
    }

    [TestMethod]
    public void InvalidOrCancelledVideoSelectionPreservesWrittenFeedbackAndShowsActionableErrors()
    {
        using var context = Context(configured: true, videoUploadsEnabled: true);
        var inspectHandler = context.JSInterop.Setup<FeedbackVideoSelection>("spellbookFeedback.inspectSelectedVideo", _ => true);
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();

        page.Find("#feedback-subject").Input("Card glare bug");
        page.Find("#feedback-details").Input("Keep this written description even if the clip fails validation.");

        // 1. User cancels file picker -> no error, no attachment.
        inspectHandler.SetResult(new FeedbackVideoSelection(Selected: false, Valid: false));
        page.Find("#feedback-video").Change("");
        TestChecks.Empty(page.FindAll(".feedback-video-error"));
        TestChecks.Empty(page.FindAll("video.feedback-video-preview"));

        // 2. Client JS reports unsupported format / oversized clip.
        inspectHandler.SetResult(new FeedbackVideoSelection(
            Selected: true, Valid: false, Name: "huge.avi", ContentType: "video/x-msvideo",
            SizeBytes: 25_000_000, Error: "Unsupported video format. Choose an MP4, MOV, or WebM clip."));
        page.Find("#feedback-video").Change("huge.avi");
        TestChecks.Contains("Unsupported video format", page.Find(".feedback-video-error").TextContent);
        TestChecks.AreEqual("Card glare bug", page.Find("#feedback-subject").GetAttribute("value"));
        TestChecks.Empty(page.FindAll("video.feedback-video-preview"));

        // 3. Client JS returns invalid without custom error -> fallback message shown.
        inspectHandler.SetResult(new FeedbackVideoSelection(Selected: true, Valid: false, Error: ""));
        page.Find("#feedback-video").Change("bad.mp4");
        TestChecks.Contains("could not be attached", page.Find(".feedback-video-error").TextContent);

        // 4. Defense-in-depth C# policy rejects invalid metadata even if JS returned Valid=true.
        inspectHandler.SetResult(new FeedbackVideoSelection(
            Selected: true, Valid: true, Name: "too-long.mp4", ContentType: "video/mp4",
            SizeBytes: 1024, DurationSeconds: 95, PreviewUrl: "blob:spellbook/too-long"));
        page.Find("#feedback-video").Change("too-long.mp4");
        TestChecks.Contains("Maximum allowed length is 60 seconds", page.Find(".feedback-video-error").TextContent);
        TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.clearVideo"]);

        // 5. Missing preview URL is also caught cleanly.
        inspectHandler.SetResult(new FeedbackVideoSelection(
            Selected: true, Valid: true, Name: "no-preview.mp4", ContentType: "video/mp4",
            SizeBytes: 1024, DurationSeconds: 5, PreviewUrl: ""));
        page.Find("#feedback-video").Change("no-preview.mp4");
        TestChecks.Contains("Video preview could not be prepared", page.Find(".feedback-video-error").TextContent);

        // 6. JSException while inspecting video preserves written text.
        inspectHandler.SetException(new JSException("Probe failed"));
        page.Find("#feedback-video").Change("broken.mp4");
        TestChecks.Contains("Could not inspect the selected video", page.Find(".feedback-video-error").TextContent);
        TestChecks.AreEqual("Card glare bug", page.Find("#feedback-subject").GetAttribute("value"));
    }

    [TestMethod]
    public void FailedVideoUploadPreservesTextAndAttachmentForRetryWithoutFalseSuccess()
    {
        using var context = Context(configured: true, videoUploadsEnabled: true);
        context.JSInterop.Setup<FeedbackVideoSelection>("spellbookFeedback.inspectSelectedVideo", _ => true)
            .SetResult(ValidVideo(name: "", previewUrl: "blob:spellbook/retry-1"));
        context.JSInterop.Setup<string>("spellbookFeedback.submit", _ => true)
            .SetException(new JSException("Video upload unavailable"));

        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input("Upload retry test");
        page.Find("#feedback-details").Input("Written details must survive a failed video upload.");
        page.Find("#feedback-video").Change("clip.mp4");
        TestChecks.Contains("Selected video", page.Find(".feedback-video-meta").TextContent);

        page.Find(".feedback-consent input").Change(true);
        page.Find(".feedback-video-consent input").Change(true);
        page.Find(".feedback-actions button:last-child").Click();

        page.WaitForAssertion(() => TestChecks.Contains("Video attachment could not be submitted: Video upload unavailable", page.Markup));
        TestChecks.Contains("Your text is still here", page.Markup);
        TestChecks.Empty(page.FindAll("a[href*='/issues/']"));
        TestChecks.AreEqual("Upload retry test", page.Find("#feedback-subject").GetAttribute("value"));
        TestChecks.AreEqual("blob:spellbook/retry-1", page.Find("video.feedback-video-preview").GetAttribute("src"));
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
    }

    [TestMethod]
    public void FailedBackendKeepsTextAvailableForRetry()
    {
        using var context = Context();
        context.JSInterop.Setup<string>("spellbookFeedback.submit", _ => true)
            .SetException(new JSException("backend unavailable"));
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input("Card scan incorrect");
        page.Find("#feedback-details").Input("The printed mana cost was appended to the card title.");
        page.Find(".feedback-consent input").Change(true);
        page.Find(".feedback-actions button:last-child").Click();
        page.WaitForAssertion(() => TestChecks.Contains("could not be submitted", page.Markup));
        TestChecks.AreEqual("Card scan incorrect", page.Find("#feedback-subject").GetAttribute("value"));
        var prior = TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.submit"]);
        TestChecks.Contains("printed mana cost", TestChecks.IsType<string>(prior.Arguments[2]));
        // Retry with no new typing: the component must retain the edited text.
        page.Find(".feedback-actions button:last-child").Click();
        TestChecks.AreEqual(2, context.JSInterop.Invocations["spellbookFeedback.submit"].Count);
        TestChecks.AreEqual(prior.Arguments[2], context.JSInterop.Invocations["spellbookFeedback.submit"].Last().Arguments[2]);
    }

    [TestMethod]
    public void OpenFailureOffersFallbackWithoutSubmission()
    {
        using var context = new BunitContext();
        context.JSInterop.Setup<FeedbackOpenResult>("spellbookFeedback.open", _ => true)
            .SetException(new JSException("Unavailable"));
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.WaitForAssertion(() => TestChecks.Contains("In-app feedback is unavailable", page.Markup));
        Assert.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
        TestChecks.Empty(context.JSInterop.Invocations["spellbookFeedback.submit"]);
    }

    [TestMethod]
    [DataRow(2, 10, false)]
    [DataRow(3, 10, true)]
    [DataRow(120, 4000, true)]
    [DataRow(121, 10, false)]
    [DataRow(3, 9, false)]
    [DataRow(3, 4001, false)]
    public void SubmissionRequiresConsentAndLengthBoundaries(int subjectLength, int detailsLength, bool valid)
    {
        using var context = Context();
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input(new string('t', subjectLength));
        page.Find("#feedback-details").Input(new string('d', detailsLength));
        TestChecks.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        page.Find(".feedback-consent input").Change(true);

        TestChecks.AreEqual(!valid, page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
        TestChecks.Empty(context.JSInterop.Invocations["spellbookFeedback.submit"]);
    }

    [TestMethod]
    [DataRow("http://github.com/Jamula/Spellbook/issues/123")]
    [DataRow("https://example.net/Jamula/Spellbook/issues/123")]
    [DataRow("https://github.com/Jamula/Other/issues/123")]
    [DataRow("https://github.com/Jamula/Spellbook/issues/123?extra=1")]
    [DataRow("https://github.com/Jamula/Spellbook/issues/abc")]
    [DataRow("not a url")]
    public void RejectsUnsafeOrMalformedIssueResults(string url)
    {
        using var context = Context();
        context.JSInterop.Setup<string>("spellbookFeedback.submit", _ => true).SetResult(url);
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input("Valid subject");
        page.Find("#feedback-details").Input("Valid description");
        page.Find(".feedback-consent input").Change(true);
        page.Find(".feedback-actions button:last-child").Click();
        page.WaitForAssertion(() => TestChecks.Contains("could not be submitted", page.Markup));
        TestChecks.Empty(page.FindAll("a[href='" + url + "']"));
    }

    [TestMethod]
    public void SpamChallengeFailureRetainsTextAndExplainsRecovery()
    {
        using var context = Context();
        context.JSInterop.Setup<string>("spellbookFeedback.submit", _ => true)
            .SetException(new JSException("Complete the spam prevention challenge"));
        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input("  Valid subject  ");
        page.Find("#feedback-details").Input("  Valid description  ");
        page.Find(".feedback-consent input").Change(true);
        page.Find(".feedback-actions button:last-child").Click();
        page.WaitForAssertion(() => TestChecks.Contains("Complete the spam prevention challenge", page.Markup));
        var invocation = TestChecks.Single(context.JSInterop.Invocations["spellbookFeedback.submit"]);
        TestChecks.AreEqual("Valid subject", invocation.Arguments[1]);
        TestChecks.AreEqual("Valid description", invocation.Arguments[2]);
        Assert.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
    }

    [TestMethod]
    public void PendingVideoInspectionDisablesSubmitUntilSelectionSettles()
    {
        using var context = Context(configured: true, videoUploadsEnabled: true);
        var pending = context.JSInterop.Setup<FeedbackVideoSelection>("spellbookFeedback.inspectSelectedVideo", _ => true);

        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input("Card scan timeout");
        page.Find("#feedback-details").Input("Submit must wait until the chosen clip finishes metadata inspection.");
        page.Find(".feedback-consent input").Change(true);
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        // Start video inspection without resolving JS yet: Submit must be disabled while inspecting.
        var changeTask = page.InvokeAsync(() => page.Find("#feedback-video").Change("slow-clip.mp4"));
        page.WaitForAssertion(() => TestChecks.Contains("Checking selected video", page.Markup));
        TestChecks.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        // Complete inspection -> preview renders and Submit remains disabled until video consent is checked.
        pending.SetResult(ValidVideo("slow-clip.mp4", "video/mp4", 1_048_576, 8, "blob:spellbook/slow-1"));
        changeTask.GetAwaiter().GetResult();
        page.WaitForAssertion(() => TestChecks.AreEqual("blob:spellbook/slow-1", page.Find("video.feedback-video-preview").GetAttribute("src")));
        TestChecks.DoesNotContain("Checking selected video", page.Markup);
        TestChecks.IsTrue(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        page.Find(".feedback-video-consent input").Change(true);
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));
    }

    [TestMethod]
    public void RemovingOrClosingDuringPendingInspectionIgnoresStaleCompletionAndErrors()
    {
        using var context = Context(configured: true, videoUploadsEnabled: true);
        var initialSetup = context.JSInterop.Setup<FeedbackVideoSelection>("spellbookFeedback.inspectSelectedVideo", _ => true);

        var page = context.Render<FeedbackLink>();
        page.Find(".feedback-link").Click();
        page.Find("#feedback-subject").Input("Stale replacement test");
        page.Find("#feedback-details").Input("Removing a video while replacement loads must not restore it.");
        page.Find(".feedback-consent input").Change(true);

        // Attach an initial clip.
        initialSetup.SetResult(ValidVideo("first.mp4", "video/mp4", 1024, 4, "blob:spellbook/first"));
        page.Find("#feedback-video").Change("first.mp4");
        TestChecks.AreEqual("blob:spellbook/first", page.Find("video.feedback-video-preview").GetAttribute("src"));

        // Start a slow replacement inspection, then remove the attachment before it resolves.
        var replacementHandler = context.JSInterop.Setup<FeedbackVideoSelection>("spellbookFeedback.inspectSelectedVideo", _ => true);
        var replaceTask = page.InvokeAsync(() => page.Find("#feedback-video").Change("second.mp4"));
        page.WaitForAssertion(() => TestChecks.Contains("Checking selected video", page.Markup));

        page.Find(".feedback-video-actions button:last-child").Click();
        TestChecks.Empty(page.FindAll("video.feedback-video-preview"));
        TestChecks.IsFalse(page.Find(".feedback-actions button:last-child").HasAttribute("disabled"));

        // Late completion of the stale replacement must be ignored completely.
        replacementHandler.SetResult(ValidVideo("second.mp4", "video/mp4", 2048, 6, "blob:spellbook/second"));
        replaceTask.GetAwaiter().GetResult();
        TestChecks.Empty(page.FindAll("video.feedback-video-preview"));
        TestChecks.Empty(page.FindAll(".feedback-video-error"));

        // Start another slow inspection, close dialog before it throws JSException -> stale error ignored.
        var failingHandler = context.JSInterop.Setup<FeedbackVideoSelection>("spellbookFeedback.inspectSelectedVideo", _ => true);
        var failingTask = page.InvokeAsync(() => page.Find("#feedback-video").Change("third.mp4"));
        page.WaitForAssertion(() => TestChecks.Contains("Checking selected video", page.Markup));
        page.Find(".feedback-actions .secondary").Click();
        failingHandler.SetException(new JSException("Stale probe error"));
        failingTask.GetAwaiter().GetResult();
        TestChecks.Empty(page.FindAll(".feedback-video-error"));
    }

    [TestMethod]
    public void OpenDefaultsNonPositiveVideoLimitsToPolicyConstants()
    {
        using var context = Context(configured: true, videoUploadsEnabled: true, maxVideoBytes: 0, maxVideoDurationSeconds: 0);
        var page = context.Render<FeedbackLink>();

        page.Find(".feedback-link").Click();

        TestChecks.Contains("10 MiB", page.Markup);
        TestChecks.Contains("60 s max", page.Markup);
    }

    [TestMethod]
    public void FeedbackVideoPolicyEnforcesMimeSizeDurationUrlAndErrorMappingRules()
    {
        TestChecks.AreEqual(string.Empty, FeedbackVideoPolicy.NormalizeMimeType(null));
        TestChecks.AreEqual("video/mp4", FeedbackVideoPolicy.NormalizeMimeType("  VIDEO/MP4; codecs=\"avc1.42E01E\" "));
        TestChecks.IsTrue(FeedbackVideoPolicy.IsAllowedMimeType("video/mp4"));
        TestChecks.IsTrue(FeedbackVideoPolicy.IsAllowedMimeType("video/quicktime"));
        TestChecks.IsTrue(FeedbackVideoPolicy.IsAllowedMimeType("video/webm"));
        TestChecks.IsFalse(FeedbackVideoPolicy.IsAllowedMimeType("video/x-msvideo"));

        TestChecks.IsNull(FeedbackVideoPolicy.Validate("video/mp4", 1_048_576, 15));
        TestChecks.IsNull(FeedbackVideoPolicy.Validate("video/webm; codecs=vp9", FeedbackVideoPolicy.MaxBytes, 60, maxBytes: 0, maxDurationSeconds: -1));
        TestChecks.Contains("Unsupported video format", FeedbackVideoPolicy.Validate("image/png", 1024, 5)!);
        TestChecks.Contains("empty", FeedbackVideoPolicy.Validate("video/mp4", 0, 5)!);
        TestChecks.Contains("too large", FeedbackVideoPolicy.Validate("video/mp4", FeedbackVideoPolicy.MaxBytes + 1, 5)!);
        TestChecks.Contains("Could not read the video duration", FeedbackVideoPolicy.Validate("video/mp4", 1024, null)!);
        TestChecks.Contains("Could not read the video duration", FeedbackVideoPolicy.Validate("video/mp4", 1024, double.NaN)!);
        TestChecks.Contains("Could not read the video duration", FeedbackVideoPolicy.Validate("video/mp4", 1024, 0)!);
        TestChecks.Contains("too long", FeedbackVideoPolicy.Validate("video/mp4", 1024, 60.1)!);

        TestChecks.AreEqual("512 B", FeedbackVideoPolicy.FormatSize(512));
        TestChecks.AreEqual("2.5 KiB", FeedbackVideoPolicy.FormatSize(2560));
        TestChecks.AreEqual("10 MiB", FeedbackVideoPolicy.FormatSize(FeedbackVideoPolicy.MaxBytes));
        TestChecks.AreEqual("1s", FeedbackVideoPolicy.FormatDuration(0.2));
        TestChecks.AreEqual("13s", FeedbackVideoPolicy.FormatDuration(12.6));

        TestChecks.IsTrue(FeedbackVideoPolicy.IsValidGitHubIssueUrl("https://github.com/Jamula/Spellbook/issues/86"));
        TestChecks.IsFalse(FeedbackVideoPolicy.IsValidGitHubIssueUrl(null));
        TestChecks.IsFalse(FeedbackVideoPolicy.IsValidGitHubIssueUrl("https://github.com/Jamula/Spellbook/issues/86#top"));

        TestChecks.Contains("spam prevention challenge", FeedbackVideoPolicy.MapSubmitError("Complete the spam prevention challenge", true));
        TestChecks.Contains("Video attachment could not be submitted", FeedbackVideoPolicy.MapSubmitError("Video attachment exceeds the 10 MiB limit.", true));
        TestChecks.Contains("Video attachment could not be submitted", FeedbackVideoPolicy.MapSubmitError("Unsupported format", true));
        TestChecks.Contains("Video attachment could not be submitted", FeedbackVideoPolicy.MapSubmitError("Exceeds 10 MiB", true));
        TestChecks.Contains("Video attachment could not be submitted", FeedbackVideoPolicy.MapSubmitError("Invalid duration", true));
        TestChecks.Contains("Video attachment could not be submitted", FeedbackVideoPolicy.MapSubmitError("Confirm public GitHub issue consent", true));
        TestChecks.AreEqual("Feedback could not be submitted. Your text is still here; please try again.",
            FeedbackVideoPolicy.MapSubmitError("Unexpected error", true));
        TestChecks.AreEqual("Feedback could not be submitted. Your text is still here; please try again.",
            FeedbackVideoPolicy.MapSubmitError(null, false));
    }
}
