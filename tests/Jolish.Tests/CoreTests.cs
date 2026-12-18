using Jolish.Core;
using Jolish.Api;
using Jolish.Services;
using System.IO;

namespace Jolish.Tests;

public class LanguageDetectorTests
{
    [Theory]
    [InlineData("We need to discuss the ingress config.", false)]
    [InlineData("我们需要讨论一下配置。", true)]
    [InlineData("我们需要 discuss 一下 the ingress config", true)]
    [InlineData("部署 pipeline 失败了", true)]
    [InlineData("Please check the 部署 status of the cluster before Friday.", false)]
    public void Detect_UsesWordEquivalentRatio(string text, bool expectChinese) =>
        Assert.Equal(expectChinese ? TextLanguage.Chinese : TextLanguage.English, LanguageDetector.Detect(text));
}

public class WordDiffTests
{
    [Fact]
    public void Compute_MarksRemovedAndAddedWords()
    {
        var parts = WordDiff.Compute("We need to discuss about the config", "We need to discuss the config");

        Assert.Equal("We need to discuss about the config", string.Concat(parts.Where(p => p.Op != DiffOp.Insert).Select(p => p.Text)));
        Assert.Equal("We need to discuss the config", string.Concat(parts.Where(p => p.Op != DiffOp.Delete).Select(p => p.Text)));
        Assert.Contains(parts, p => p.Op == DiffOp.Delete && p.Text == "about ");
        Assert.DoesNotContain(parts, p => p.Op == DiffOp.Insert);
    }

    [Fact]
    public void Compute_IgnoresLineEndingAndWhitespaceOnlyDifferences()
    {
        // Selections copied from Windows editors use CRLF; the model replies with LF.
        var parts = WordDiff.Compute("- A hotkey.\r\n- The  selection.", "- A hotkey.\n- The selection.");

        var part = Assert.Single(parts);
        Assert.Equal(DiffOp.Equal, part.Op);
        Assert.Equal("- A hotkey.\n- The selection.", part.Text);
    }

    [Fact]
    public void CountChanges_CountsEachReplacementOnce()
    {
        var parts = WordDiff.Compute(
            "Can you help to check the PR? I have finished it and need to discuss about the result.",
            "Can you help review the PR? I finished it and need to discuss the result.");

        Assert.Equal(3, WordDiff.CountChanges(parts));
        Assert.Equal(0, WordDiff.CountChanges(WordDiff.Compute("Same text.\r\n", "Same text.\n")));
    }

    [Fact]
    public void Compute_KeepsPhraseReplacementAsOneBlock()
    {
        var parts = WordDiff.Compute("please help to check it", "please take a look at it");

        Assert.Equal(
            [new(DiffOp.Equal, "please "), new(DiffOp.Delete, "help to check "), new(DiffOp.Insert, "take a look at "), new(DiffOp.Equal, "it")],
            parts);
    }
}

public class ReviewStoreTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 20, 0, 0, TimeSpan.FromHours(-8));

    private static PolishIssue Issue(string type, string tag, string pattern, string original, string corrected) => new()
    {
        Type = type, Tag = tag, TagZh = null, Pattern = pattern, Original = original, Corrected = corrected,
        Explanation = "explanation", Translation = null,
    };

    [Fact]
    public void Merge_SamePatternDifferentWording_IncrementsCountAndKeepsTwoNewestExamples()
    {
        var entries = new List<ReviewEntry>();
        ReviewStore.Merge(entries, [Issue("grammar", "Transitive/intransitive verbs", "discuss about x → discuss x", "discuss about the config", "discuss the config")], T0);
        ReviewStore.Merge(entries, [Issue("Grammar", "Transitive/intransitive verbs", "Discuss about X -> discuss X.", "discuss about the plan", "discuss the plan")], T0.AddDays(1));
        var result = ReviewStore.Merge(entries, [Issue("grammar", "Transitive/intransitive verbs", "discuss about x → discuss x", "discuss about it", "discuss it")], T0.AddDays(2));

        Assert.Equal(new ReviewAddResult(0, 1, 0), result);
        var entry = Assert.Single(entries);
        Assert.Equal(3, entry.Count);
        Assert.Equal(T0, entry.FirstSeen);
        Assert.Equal(T0.AddDays(2), entry.LastSeen);
        Assert.Equal(["discuss about it", "discuss about the plan"], entry.Examples.Select(e => e.Original));
    }

    [Fact]
    public void Merge_DriftingPatternForSameFragment_MatchesExistingEntry()
    {
        // Real duplicates the model produced for the same mistake in one email.
        var entries = new List<ReviewEntry>();
        ReviewStore.Merge(entries,
        [
            Issue("grammar", "Tenses", "x will leave → x is leaving", "will leave to join", "is leaving to join"),
            Issue("grammar", "Spelling", "hand over (noun) → handover", "hand over", "handover"),
        ], T0);

        var result = ReviewStore.Merge(entries,
        [
            Issue("grammar", "Tenses", "will leave → is leaving", "will leave to join", "is leaving to join"),
            Issue("grammar", "Spelling", "hand over → handover", "Hand over", "handover"),
        ], T0.AddDays(1));

        Assert.Equal(new ReviewAddResult(0, 2, 0), result);
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.Equal(2, e.Count));
    }

    [Fact]
    public void Merge_CountsDistinctDaysNotRepolishes()
    {
        var entries = new List<ReviewEntry>();
        ReviewStore.Merge(entries, [Issue("grammar", "Articles", "the hr's x → hr's x", "the HR's email", "HR's email")], T0);

        // Re-polishing the same draft later that day; the model quotes a longer fragment this time.
        var sameDay = ReviewStore.Merge(entries, [Issue("grammar", "Articles", "the hr's x → hr's x", "reply to the HR's email", "reply to HR's email")], T0.AddHours(2));
        var nextDay = ReviewStore.Merge(entries, [Issue("grammar", "Articles", "the hr's x → hr's x", "the HR's email", "HR's email")], T0.AddDays(1));

        Assert.Equal(new ReviewAddResult(0, 0, 1), sameDay);
        Assert.Equal(new ReviewAddResult(0, 1, 0), nextDay);
        Assert.Equal(2, Assert.Single(entries).Count);
    }

    [Fact]
    public void Merge_UpdatesExplanationToMatchNewestExample()
    {
        var entries = new List<ReviewEntry>();
        var first = Issue("grammar", "Articles", "x → the x", "restart pod", "restart the pod");
        first.Explanation = "pod";
        var second = Issue("grammar", "Articles", "x → the x", "check cluster", "check the cluster");
        second.Explanation = "cluster";
        ReviewStore.Merge(entries, [first], T0);
        ReviewStore.Merge(entries, [second], T0.AddDays(1));

        var entry = Assert.Single(entries);
        Assert.Equal("check cluster", entry.Examples[0].Original);
        Assert.Equal("cluster", entry.Explanation);
    }

    [Fact]
    public void Merge_SameOriginalSentence_KeepsOneEntryWithNewestRewrite()
    {
        const string original = "So may I reply to the HR's email to confirm 2027-01-11 as my start date?";
        var entries = new List<ReviewEntry>();
        ReviewStore.Merge(entries, [Issue("sentence", "Asking for approval", "may i x → would it be okay if i x", original, "Would it be okay if I replied?")], T0);
        ReviewStore.Merge(entries, [Issue("sentence", "Asking for approval", "so may i x? → is it okay if i x?", original, "Is it okay if I reply?")], T0.AddHours(1));

        var entry = Assert.Single(entries);
        Assert.Equal(1, entry.Count);
        Assert.Equal("Is it okay if I reply?", entry.Examples[0].Corrected);
    }

    [Fact]
    public void Merge_SentenceQuotedWithinLongerPassage_MatchesExistingEntry()
    {
        var entries = new List<ReviewEntry>();
        ReviewStore.Merge(entries, [Issue("sentence", "Asking for help", "a", "Can you help to check the PR? I have finished it.", "Can you help check the PR? I finished it.")], T0);
        ReviewStore.Merge(entries, [Issue("sentence", "Asking for help", "b", "Can you help to check the PR?", "Could you take a look at the PR?")], T0.AddHours(1));

        Assert.Single(entries);
    }

    [Fact]
    public void Merge_MistakeOnANewDay_UnmarksMastered()
    {
        var entries = new List<ReviewEntry>();
        ReviewStore.Merge(entries, [Issue("grammar", "Articles", "x → the x", "restart pod", "restart the pod")], T0);
        entries[0].Mastered = true;

        ReviewStore.Merge(entries, [Issue("grammar", "Articles", "x → the x", "restart pod", "restart the pod")], T0.AddHours(1));
        Assert.True(entries[0].Mastered);

        ReviewStore.Merge(entries, [Issue("grammar", "Articles", "x → the x", "check cluster", "check the cluster")], T0.AddDays(1));
        Assert.False(entries[0].Mastered);
    }

    [Fact]
    public async Task EditDeleteAndMastered_PersistAndRaiseChanged()
    {
        var dir = Directory.CreateTempSubdirectory("jolish-test-").FullName;
        var changes = 0;
        void OnChanged() => changes++;
        ReviewStore.Changed += OnChanged;
        try
        {
            var store = new ReviewStore(dir);
            await store.AddAsync(
            [
                Issue("grammar", "Articles", "x → the x", "restart pod", "restart the pod"),
                Issue("expression", "Asking for help", "a → b", "help to check", "take a look at"),
            ], T0);
            var (grammar, expression) = (store.Load()[0], store.Load()[1]);

            await store.SetMasteredAsync(grammar.Id, true);
            await store.EditAsync(grammar.Id, "tenses", "ignored", " new explanation ", null);
            await store.EditAsync(expression.Id, "Requesting review", "请求 review", "x", null);
            await store.DeleteAsync(expression.Id);

            var entry = Assert.Single(store.Load());
            Assert.True(entry.Mastered);
            Assert.Equal("Tenses", entry.Tag);
            Assert.Null(entry.TagZh);
            Assert.Equal("new explanation", entry.Explanation);
            Assert.Contains($"## {ReviewLabels.Mastered}", await File.ReadAllTextAsync(store.MarkdownFile));
            Assert.Equal(5, changes);
        }
        finally
        {
            ReviewStore.Changed -= OnChanged;
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Merge_NormalizesTypeAndTagsAndSkipsNoOps()
    {
        var entries = new List<ReviewEntry>();
        var result = ReviewStore.Merge(entries,
        [
            Issue("grammar", "articles", "x → the x", "restart pod", "restart the pod"),
            Issue("grammar", "Gerunds", "to x → x-ing", "avoid to do", "avoid doing"),
            Issue("weird", "", "", "help to check", "take a look at"),
            Issue("expression", "asking for help", "can you x → could you x", "can you", "could you"),
            Issue("expression", "Asking for help", "x → x", "same", "same"),
        ], T0);

        Assert.Equal(new ReviewAddResult(4, 0, 0), result);
        Assert.Equal("Articles", entries[0].Tag);
        Assert.Equal("Other", entries[1].Tag);
        Assert.Equal(IssueTypes.Expression, entries[2].Type);
        Assert.Equal("General", entries[2].Tag);
        Assert.Equal("help to check → take a look at", entries[2].Pattern);
        Assert.Equal("Asking for help", entries[3].Tag);
    }

    [Fact]
    public async Task AddAsync_RefusesToOverwriteMalformedData()
    {
        var dir = Directory.CreateTempSubdirectory("jolish-test-").FullName;
        try
        {
            var store = new ReviewStore(dir);
            await File.WriteAllTextAsync(store.DataFile, "{not json\n");

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.AddAsync([Issue("grammar", "Articles", "x → the x", "a", "the a")], T0));
            Assert.Equal("{not json\n", await File.ReadAllTextAsync(store.DataFile));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task AddAsync_PersistsAndRendersGroupedMarkdown()
    {
        var dir = Directory.CreateTempSubdirectory("jolish-test-").FullName;
        try
        {
            var store = new ReviewStore(dir);
            await store.AddAsync(
            [
                Issue("grammar", "Articles", "x → the x", "restart pod", "restart the pod"),
                Issue("expression", "Asking for help", "can you help to x → could you take a look at x", "Can you help to check", "Could you take a look at"),
            ], T0);
            await store.AddAsync([Issue("grammar", "Articles", "x → the x", "check cluster", "check the cluster")], T0.AddDays(1));

            Assert.Equal(2, store.Load().Count);
            var md = await File.ReadAllTextAsync(store.MarkdownFile);
            Assert.DoesNotContain("Today's review", md);
            Assert.Contains($"# {ReviewLabels.Title}", md);
            Assert.Contains($"## {ReviewLabels.Grammar}", md);
            Assert.Contains("### Articles · 冠词 (2×)", md);
            Assert.Contains("❌ check cluster → ✅ check **the** cluster (×2)", md);
            Assert.Contains("### Asking for help (1×)", md);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class DesktopHotkeyTests
{
    [Theory]
    [InlineData("Ctrl+Alt+Q", "Ctrl+Alt+Q")]
    [InlineData("alt + shift + d1", "Alt+Shift+1")]
    [InlineData("ctrl+alt+f12", "Ctrl+Alt+F12")]
    public void TryParse_ReadsTheSettingsFormat(string input, string expected)
    {
        Assert.True(Jolish.Desktop.Hotkey.TryParse(input, out var hotkey));
        Assert.Equal(expected, hotkey.ToString());
    }

    [Theory]
    [InlineData("Q")]
    [InlineData("Shift+Q")]
    [InlineData("Ctrl+Alt")]
    [InlineData("Ctrl+Q+W")]
    [InlineData("Ctrl+Space")]
    public void TryParse_RejectsUnsafeOrUnsupported(string input) =>
        Assert.False(Jolish.Desktop.Hotkey.TryParse(input, out _));
}

public class UsageMeterTests
{
    [Fact]
    public void Add_SumsNanoAiuAsCreditsAndTracksMissingReports()
    {
        var meter = new UsageMeter();
        var changes = 0;
        meter.Changed += () => changes++;

        meter.Add(4_300_000, complete: true);
        meter.Add(86_000_000, complete: true);
        Assert.Equal(0.0903, meter.Credits, 6);
        Assert.False(meter.Incomplete);

        meter.Add(null, complete: false);
        Assert.True(meter.Incomplete);
        Assert.Equal(3, meter.Calls);
        Assert.Equal(3, changes);
    }

    [Theory]
    [InlineData(0, false, "0 credits")]
    [InlineData(0.0004, false, "<0.001 credits")]
    [InlineData(0.0043, false, "0.0043 credits")]
    [InlineData(0.0903, true, "0.09+ credits")]
    [InlineData(1.234, false, "1.23 credits")]
    public void Format_UsesTwoSignificantDigitsBelowOne(double credits, bool incomplete, string expected) =>
        Assert.Equal(expected, UsageMeter.Format(credits, incomplete));
}

public class PolishCheckTests
{
    private static PolishIssue Issue(string type, string original, string corrected) => new()
    {
        Type = type, Tag = "t", TagZh = null, Pattern = "p", Original = original, Corrected = corrected, Explanation = "e", Translation = null,
    };

    [Theory]
    [InlineData("I do have quite a few things to hand over, but personally, I hope we can finish soon.", "x", false)]
    [InlineData("I do have quite a few things to hand over, but personally, I hope we can finish soon.", "", false)]
    [InlineData("I do have quite a few things to hand over, but personally, I hope we can finish soon.", "I have a lot to hand over, but I hope we finish soon.", true)]
    [InlineData("pls chk", "Please check.", true)]
    public void IsPlausible_RejectsEmptyOrTruncatedRewrites(string original, string polished, bool expected) =>
        Assert.Equal(expected, PolishCheck.IsPlausible(original, polished));

    [Fact]
    public void MeaningfulIssues_DropsNoOpChangesButKeepsSentences()
    {
        var kept = PolishCheck.MeaningfulIssues(
        [
            Issue("grammar", "extended the timeline", "extended the timeline."),
            Issue("expression", "Hand over", "hand over"),
            Issue("grammar", "restart pod", "restart the pod"),
            Issue("sentence", "Same sentence.", "Same sentence."),
        ]);

        Assert.Equal(["restart pod", "Same sentence."], kept.Select(i => i.Original));
    }
}

public class AppPathsTests
{
    [Fact]
    public void ReviewDir_PrefersSiblingDataRepoThenCheckoutDataFolder()
    {
        var root = Path.Combine("C:", "repos", "jolish");
        var dataRepo = Path.Combine("C:", "repos", AppPaths.DataRepoName);

        Assert.Equal(dataRepo, AppPaths.ResolveReviewDir(root, d => d == dataRepo));
        Assert.Equal(Path.Combine(root, "data"), AppPaths.ResolveReviewDir(root, _ => false));
        Assert.Equal(Path.Combine(AppPaths.LocalDir, "data"), AppPaths.ResolveReviewDir(null, _ => true));
    }
}

public class ReviewSyncTests
{
    private static string Git(string dir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {p.StandardError.ReadToEnd()}");
        return output.Trim();
    }

    [Fact]
    public void Flush_CommitsAndPushesReviewFilesOnly()
    {
        var root = Directory.CreateTempSubdirectory("jolish-sync-").FullName;
        try
        {
            var remote = Path.Combine(root, "remote.git");
            var local = Path.Combine(root, "local");
            Directory.CreateDirectory(remote);
            Git(remote, "init", "--bare", "-b", "main");
            Git(root, "clone", remote, local);
            Git(local, "config", "user.name", "Test");
            Git(local, "config", "user.email", "test@example.com");
            File.WriteAllText(Path.Combine(local, ReviewStore.DataFileName), "{}\n");
            File.WriteAllText(Path.Combine(local, ReviewStore.MarkdownFileName), "# x\n");
            File.WriteAllText(Path.Combine(local, "notes.txt"), "not part of the review book");

            string? error = null;
            using var sync = new ReviewSync(e => error = e);
            sync.Schedule(local);
            sync.Flush(TimeSpan.FromSeconds(30));

            Assert.Null(error);
            // safe.bareRepository=explicit may be set globally, so address the bare remote with --git-dir.
            Assert.StartsWith("chore(review): sync", Git(root, "--git-dir", remote, "log", "-1", "--format=%s", "main"));
            var pushed = Git(root, "--git-dir", remote, "ls-tree", "--name-only", "main").Split('\n');
            Assert.Equal([ReviewStore.DataFileName, ReviewStore.MarkdownFileName], pushed.Order(StringComparer.Ordinal));
        }
        finally
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal); // git marks objects read-only
            }

            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Schedule_IgnoresFoldersThatAreNotGitRepos()
    {
        var dir = Directory.CreateTempSubdirectory("jolish-sync-").FullName;
        try
        {
            using var sync = new ReviewSync(_ => { });
            sync.Schedule(dir);
            sync.Flush(TimeSpan.FromSeconds(5));
            Assert.False(Directory.Exists(Path.Combine(dir, ".git")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}

public class ReviewBookTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    private static ReviewEntry Entry(string type, string tag, string original, string corrected, bool mastered = false) => new()
    {
        Type = type, Tag = tag, Pattern = original, Examples = [new ReviewExample(original, corrected)],
        Explanation = "e", Mastered = mastered, FirstSeen = T0, LastSeen = T0,
    };

    [Fact]
    public void Filter_CombinesTypeTagSearchAndMastered()
    {
        var entries = new List<ReviewEntry>
        {
            Entry("grammar", "Articles", "restart pod", "restart the pod"),
            Entry("grammar", "Articles", "check cluster", "check the cluster", mastered: true),
            Entry("grammar", "Tenses", "I have done it yesterday", "I did it yesterday"),
            Entry("expression", "Asking for help", "Can you help to check", "Could you take a look"),
        };

        Assert.Equal(3, ReviewBook.Filter(entries, ReviewTypeFilter.All, null, null, includeMastered: false).Count());
        Assert.Equal(2, ReviewBook.Filter(entries, ReviewTypeFilter.Grammar, "Articles", null, includeMastered: true).Count());
        Assert.Equal("restart pod", Assert.Single(ReviewBook.Filter(entries, ReviewTypeFilter.Grammar, "Articles", null, includeMastered: false)).Pattern);
        Assert.Equal("Can you help to check", Assert.Single(ReviewBook.Filter(entries, ReviewTypeFilter.All, null, "TAKE A LOOK", includeMastered: false)).Pattern);
    }

    [Fact]
    public void Deck_AgainRequeuesAndCompleteRemoves()
    {
        var deck = new ReviewDeck([Entry("grammar", "Articles", "a", "the a"), Entry("grammar", "Tenses", "b", "c")], new Random(1));
        var first = deck.Current;

        deck.Again();
        Assert.NotSame(first, deck.Current);
        deck.Complete();
        Assert.Same(first, deck.Current);
        deck.Complete();

        Assert.True(deck.IsFinished);
        Assert.Equal(2, deck.Done);
        Assert.Equal(2, deck.Total);
    }

    [Fact]
    public void Markdown_PutsMasteredEntriesInTheirOwnSectionAtTheEnd()
    {
        var md = ReviewMarkdown.Render(
        [
            Entry("grammar", "Articles", "restart pod", "restart the pod"),
            Entry("grammar", "Tenses", "I have done it yesterday", "I did it yesterday", mastered: true),
        ], T0);

        var mastered = md.IndexOf($"## {ReviewLabels.Mastered}", StringComparison.Ordinal);
        Assert.True(mastered > md.IndexOf("### Articles", StringComparison.Ordinal));
        Assert.DoesNotContain("### Tenses", md);
        Assert.Contains("`Tenses · 时态` ❌ I have done it yesterday", md[mastered..]);
        Assert.Contains("2 items · 1 mastered", md);
    }
}

public class ReviewMarkdownTests
{
    [Fact]
    public void EveryGrammarTagHasAChineseName() =>
        Assert.All(Prompts.GrammarTags, t => Assert.True(ReviewLabels.GrammarTagsZh.ContainsKey(t), t));

    [Fact]
    public void ScenarioHeading_KeepsTheFirstChineseName()
    {
        var t0 = new DateTimeOffset(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);
        PolishIssue Help(string original, string zh) => new()
        {
            Type = "expression", Tag = "Asking for help", TagZh = zh, Pattern = original + " → x",
            Original = original, Corrected = "Could you take a look", Explanation = "e", Translation = null,
        };
        var entries = new List<ReviewEntry>();
        ReviewStore.Merge(entries, [Help("Can you help to check", "请求帮助")], t0);
        ReviewStore.Merge(entries, [Help("Please help me review", "求助")], t0.AddDays(1));

        var md = ReviewMarkdown.Render(entries, t0.AddDays(1));

        Assert.Contains($"## {ReviewLabels.Expressions}", md);
        Assert.Contains("### Asking for help · 请求帮助 (2×)", md);
    }

    [Fact]
    public void HighlightChanges_BoldsInsertedPhrasesWithSpacesOutsideMarkers() =>
        Assert.Equal("**Could** you **take a look at** it",
            ReviewMarkdown.HighlightChanges("Can you help to check it", "Could you take a look at it"));

    [Fact]
    public void Escape_NeutralizesMarkdownInUserText() =>
        Assert.Equal(@"use \`kubectl\` \*now\* \~\~", ReviewMarkdown.Escape("use `kubectl` *now* ~~"));
}

public class ApiServerTests
{
    [Fact]
    public void ParseRequest_UsesSystemMessagesAndTheSingleUserMessage()
    {
        var prompt = OpenAiFormat.ParseRequest("""
            {"model":"x","stream":true,"messages":[
              {"role":"system","content":"Translate to Chinese."},
              {"role":"user","content":[{"type":"text","text":"Hello "},{"type":"text","text":"world"}]}]}
            """);

        Assert.Equal(new ChatPrompt("Translate to Chinese.", "Hello world", Stream: true), prompt);
    }

    [Fact]
    public void ParseRequest_FlattensAConversation()
    {
        var prompt = OpenAiFormat.ParseRequest("""
            {"messages":[{"role":"user","content":"Hi"},{"role":"assistant","content":"Hello"},{"role":"user","content":"Translate: cat"}]}
            """);

        Assert.Equal(OpenAiFormat.DefaultSystem, prompt.System);
        Assert.Equal("User: Hi\n\nAssistant: Hello\n\nUser: Translate: cat", prompt.Prompt);
        Assert.False(prompt.Stream);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"messages":[]}""")]
    [InlineData("""{"messages":[{"role":"system","content":"only system"}]}""")]
    public void ParseRequest_RejectsInvalidRequests(string json) =>
        Assert.Throws<FormatException>(() => OpenAiFormat.ParseRequest(json));

    private static int FreePort()
    {
        var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        probe.Start();
        var port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private static (ApiServer Server, HttpClient Client) Start(List<ChatPrompt> calls)
    {
        var server = new ApiServer(FreePort(), "secret", ApiServerDefaults.Concurrency, () => "test-model", (prompt, onDelta, _) =>
        {
            lock (calls) { calls.Add(prompt); }
            onDelta?.Invoke("Hel");
            onDelta?.Invoke("lo");
            return Task.FromResult("Hello");
        });
        server.Start();
        return (server, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") });
    }

    [Fact]
    public async Task Server_RunsAtMostTheConfiguredNumberOfCompletionsAtOnce()
    {
        var running = 0;
        var peak = 0;
        var release = new TaskCompletionSource();
        using var server = new ApiServer(FreePort(), "secret", 2, () => "test-model", async (_, _, _) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await release.Task;
            Interlocked.Decrement(ref running);
            return "ok";
        });
        server.Start();
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };

        var requests = Enumerable.Range(0, 5).Select(_ => client.SendAsync(Chat(stream: false))).ToList();
        for (var i = 0; i < 100 && Volatile.Read(ref running) < 2; i++)
        {
            await Task.Delay(20);
        }

        await Task.Delay(200); // give a third request the chance to (wrongly) start
        Assert.Equal(2, Volatile.Read(ref running));
        release.SetResult();
        Assert.All(await Task.WhenAll(requests), r => Assert.Equal(System.Net.HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(2, peak);

        static void InterlockedMax(ref int target, int value)
        {
            int current;
            while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
            {
            }
        }
    }

    private static HttpRequestMessage Chat(bool stream, string? key = "secret")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "v1/chat/completions")
        {
            Content = new StringContent($$"""{"stream":{{(stream ? "true" : "false")}},"messages":[{"role":"user","content":"Hi"}]}""", System.Text.Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        }

        return request;
    }

    [Fact]
    public async Task Server_RequiresTheKeyButAnswersCorsPreflight()
    {
        var calls = new List<ChatPrompt>();
        var (server, client) = Start(calls);
        using (server)
        using (client)
        {
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.SendAsync(Chat(stream: false, key: null))).StatusCode);
            Assert.Equal(System.Net.HttpStatusCode.Unauthorized, (await client.SendAsync(Chat(stream: false, key: "wrong"))).StatusCode);

            var preflight = await client.SendAsync(new HttpRequestMessage(HttpMethod.Options, "v1/chat/completions"));
            Assert.Equal(System.Net.HttpStatusCode.NoContent, preflight.StatusCode);
            Assert.Equal("*", preflight.Headers.GetValues("Access-Control-Allow-Origin").Single());
            Assert.Empty(calls);
        }
    }

    [Fact]
    public async Task Server_ReturnsACompletion()
    {
        var calls = new List<ChatPrompt>();
        var (server, client) = Start(calls);
        using (server)
        using (client)
        {
            var response = await client.SendAsync(Chat(stream: false));
            var json = System.Text.Json.Nodes.JsonNode.Parse(await response.Content.ReadAsStringAsync())!;

            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Hello", (string?)json["choices"]![0]!["message"]!["content"]);
            Assert.Equal("test-model", (string?)json["model"]);
            Assert.Equal("Hi", Assert.Single(calls).Prompt);
        }
    }

    [Fact]
    public async Task Server_StreamsServerSentEvents()
    {
        var calls = new List<ChatPrompt>();
        var (server, client) = Start(calls);
        using (server)
        using (client)
        {
            var response = await client.SendAsync(Chat(stream: true));
            var events = (await response.Content.ReadAsStringAsync())
                .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
                .Select(e => e["data: ".Length..])
                .ToList();

            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("[DONE]", events[^1]);
            var text = string.Concat(events.SkipLast(1)
                .Select(e => (string?)System.Text.Json.Nodes.JsonNode.Parse(e)!["choices"]![0]!["delta"]!["content"]));
            Assert.Equal("Hello", text);
            Assert.Equal("stop", (string?)System.Text.Json.Nodes.JsonNode.Parse(events[^2])!["choices"]![0]!["finish_reason"]);
        }
    }
}