using VoxType.Core.Bench;

namespace VoxType.Core.Tests;

public class BenchScoringTests
{
    private static string Canon(string text, CanonicalOptions? options = null) => string.Join(' ', BenchText.Canonical(text, options));

    [Fact]
    public void Alignment_counts_substitutions_deletions_and_insertions()
    {
        var sub = WordAligner.Align(["a", "b", "c"], ["a", "x", "c"]);
        Assert.Equal((1, 0, 0), (sub.Substitutions, sub.Deletions, sub.Insertions));

        var del = WordAligner.Align(["a", "b", "c"], ["a", "c"]);
        Assert.Equal((0, 1, 0), (del.Substitutions, del.Deletions, del.Insertions));

        var ins = WordAligner.Align(["a", "c"], ["a", "b", "c"]);
        Assert.Equal((0, 0, 1), (ins.Substitutions, ins.Deletions, ins.Insertions));
        Assert.Equal(0.5, ins.ErrorRate);

        var empty = WordAligner.Align(["a", "b"], []);
        Assert.Equal(2, empty.Deletions);
        Assert.Equal(1, empty.ErrorRate);
        Assert.Equal(0, WordAligner.Align([], []).ErrorRate);
        Assert.Equal(1, WordAligner.Align([], ["x"]).ErrorRate);
    }

    [Theory]
    [InlineData("Revenue grew 25% this quarter, to $4.2 million.", "revenue grew twenty five percent this quarter to four point two million dollars")]
    [InlineData("The budget is $1,250 per month.", "the budget is one thousand two hundred and fifty dollars per month")]
    [InlineData("Call me back at 415-555-0198.", "call me back at four one five five five five zero one nine eight")]
    [InlineData("Our flight leaves on December 21st, 2026, at 6:15 PM.", "our flight leaves on december twenty first twenty twenty six at six fifteen p m")]
    [InlineData("It was 1984.", "it was nineteen eighty four")]
    [InlineData("The API returned a 503 error.", "the api returned a five oh three error")]
    [InlineData("Let's meet at 3 PM.", "let's meet at three p.m.")]
    [InlineData("Let's meet at 3:00 PM.", "Let's meet at 3 pm")]
    [InlineData("The meeting moved to March 3rd at 9:30 AM.", "the meeting moved to march third at nine thirty a m")]
    [InlineData("The meeting moved to March 3 at 9:30 AM.", "The meeting moved to March 3 at 9.30 a.m.")]
    [InlineData("My email is priya.raman@northwind.io.", "my email is priya dot raman at northwind dot io")]
    [InlineData("The docs live at docs.dhun.app/bench.", "the docs live at docs dot dhun dot app slash bench")]
    [InlineData("The p95 latency dropped to 120 ms.", "the p ninety five latency dropped to one hundred twenty milliseconds")]
    [InlineData("It weighs 2.5 kg and measures 30 x 40 cm.", "it weighs two point five kilograms and measures thirty by forty centimeters")]
    [InlineData("Bump the version to 2.3.1.", "bump the version to two point three point one")]
    [InlineData("Dr. Okafor said OK.", "Doctor Okafor said okay")]
    [InlineData("1. Book the flight.\n2. Reserve the hotel.", "Book the flight. Reserve the hotel.")]
    [InlineData("Grocery list:\n- Eggs\n- Milk\n- Two pounds of coffee", "Grocery list: eggs, milk, 2 pounds of coffee.")]
    [InlineData("Quick update:\r\n\r\nWe moved the billing service.", "Quick update. We moved the billing service.")]
    [InlineData("They store data in the EU.", "they store data in the E.U.")]
    [InlineData("The colour of the theatre.", "the color of the theater")]
    [InlineData("Around $70,000.", "around seventy thousand dollars")]
    [InlineData("Two thousand twenty six", "2026")]
    [InlineData("a hundred and five", "105")]
    [InlineData("I'M GONNA BE LIKE WEST SIDE 'CAUSE I WANNA", "I am going to be like west side because I want to")]
    [InlineData("Let's meet. It's done, we're here and I'd say they've won't", "Let us meet. It is done, we are here and I would say they have will not")]
    [InlineData("nineteen hundred and five", "1905")]
    public void Canonical_form_ignores_how_words_and_numbers_are_written(string written, string spoken) =>
        Assert.Equal(Canon(written), Canon(spoken));

    [Theory]
    [InlineData("I think we should ship.", "I think we should skip.")]
    [InlineData("Order 60 units.", "Order 50 units.")]
    [InlineData("Send it to Maria.", "Send it to Mark.")]
    [InlineData("twenty five", "twenty six")]
    [InlineData("Oh, I see.", "0 I see.")]
    [InlineData("It costs 9.30 dollars.", "It costs 9 30 dollars.")]
    public void Canonical_form_keeps_real_differences(string a, string b) =>
        Assert.NotEqual(Canon(a), Canon(b));

    [Fact]
    public void Digits_are_compared_one_by_one()
    {
        Assert.Equal("2 5 percent", Canon("25%"));
        Assert.Equal("1 2 5 0 dollars", Canon("$1,250"));
        Assert.Equal("4 point 2 million dollars", Canon("$4.2M"));
    }

    [Fact]
    public void Verbatim_options_drop_fillers_tags_and_stutters()
    {
        var options = CanonicalOptions.Verbatim;
        Assert.Equal(Canon("I wanted to follow up on the proposal.", options), Canon("I, uh, I wanted to, um, follow up on the the proposal.", options));
        Assert.Equal(Canon("yeah i can imagine", options), Canon("<LAUGH> YEAH I CAN IMAGINE <OVERLAP>", options));
        Assert.Equal("", Canon("[no speech]", options));
        // Fillers count against the intended clean text of a dictation.
        Assert.NotEqual(Canon("I think we should ship."), Canon("Um, I think we should ship."));
        // Repeated digits are a number, not a stutter.
        Assert.Equal("5 5 5", Canon("five five five", options));
    }

    [Fact]
    public void Strict_tokens_keep_case_and_punctuation()
    {
        Assert.Equal(["Let's", "meet", "at", "3", "PM", "."], BenchText.StrictTokens("Let's meet at 3 PM."));
        Assert.Equal(["Email", "priya.raman@northwind.io", ",", "now", "!"], BenchText.StrictTokens("Email priya.raman@northwind.io, now!"));
        Assert.Equal(["$4.2", "million", "and", "25%"], BenchText.StrictTokens("$4.2 million and 25%"));
        Assert.Equal(["git", "rebase", "-", "-", "continue"], BenchText.StrictTokens("git rebase --continue"));
        Assert.Equal(["It's", "done"], BenchText.StrictTokens("It’s done"));
    }

    [Fact]
    public void Dictation_score_takes_the_closest_acceptable_reference()
    {
        string[] references = ["1. Book the flight.\n2. Reserve the hotel.", "First, book the flight. Second, reserve the hotel."];
        Assert.Equal(0, BenchScoring.Score(ScoringMode.Dictation, references, "First, book the flight. Second, reserve the hotel.").Errors);
        Assert.Equal(0, BenchScoring.Score(ScoringMode.Dictation, references, "1. Book the flight. 2. Reserve the hotel.").Errors);

        var score = BenchScoring.Score(ScoringMode.Dictation, ["Let's meet on Wednesday at 3 PM."], "let's meet on wednesday at 3 pm");
        Assert.Equal(0, score.Errors);
        Assert.Equal(4, score.StrictErrors); // three capitals and the period
        Assert.Equal(8, score.StrictReferenceTokens);
    }

    [Fact]
    public void Lenient_score_accepts_the_verbatim_words()
    {
        var score = BenchScoring.Score(
            ScoringMode.Dictation,
            ["I think we should ship the update on Friday."],
            "Um, so I think we should, uh, ship the update on Friday.",
            verbatim: "Um, so I think we should, uh, ship the update on Friday.");
        Assert.Equal(3, score.Errors); // um, so, uh are not what Dhun should paste
        Assert.Equal(0, score.LenientErrors); // but every word was heard
    }

    [Fact]
    public void Entities_must_be_written_exactly()
    {
        var email = BenchEntity.Of("priya.raman@northwind.io");
        Assert.True(BenchScoring.Found(email, "My email is priya.raman@northwind.io, so send it."));
        Assert.True(BenchScoring.Found(email, "my email is PRIYA.RAMAN@NORTHWIND.IO"));
        Assert.False(BenchScoring.Found(email, "My email is priya dot raman at northwind dot io."));

        var money = BenchEntity.Of("$4.2 million", "$4.2M", "4.2 million dollars");
        Assert.True(BenchScoring.Found(money, "to $4.2M."));
        Assert.False(BenchScoring.Found(money, "to $14.2 million"));
        Assert.False(BenchScoring.Found(BenchEntity.Of("25%"), "grew 125%"));
        Assert.False(BenchScoring.Found(BenchEntity.Of("Mark"), "Write it in Markdown."));

        var phone = BenchEntity.DigitsOf("415-555-0198", "4155550198");
        Assert.True(BenchScoring.Found(phone, "Call (415) 555-0198."));
        Assert.True(BenchScoring.Found(phone, "Call 415 555 0198"));
        Assert.False(BenchScoring.Found(phone, "Call four one five, five five five, zero one nine eight."));

        var list = BenchEntity.List(3);
        Assert.True(BenchScoring.Found(list, "1. Book the flight.\n2. Reserve the hotel.\n3. Send the agenda."));
        Assert.True(BenchScoring.Found(list, "1. Book the flight. 2. Reserve the hotel. 3. Send the agenda."));
        Assert.False(BenchScoring.Found(list, "First, book the flight. Second, reserve the hotel. Third, send the agenda."));
        Assert.False(BenchScoring.Found(list, "1. Book the flight.\n2. Reserve the hotel."));
    }

    [Fact]
    public void Score_reports_entities_and_retracted_words()
    {
        var score = BenchScoring.Score(
            ScoringMode.Dictation,
            ["Let's meet on Wednesday at 3 PM to review the numbers."],
            "Let's meet on Tuesday, no, Wednesday at 3 PM to review the numbers.",
            entities: [BenchEntity.Of("Wednesday"), BenchEntity.Of("3 PM", "3:00 PM"), BenchEntity.Of("Anya")],
            forbidden: ["Tuesday"]);
        Assert.Equal(3, score.EntitiesTotal);
        Assert.Equal(2, score.EntitiesFound);
        Assert.Equal(["Anya"], score.EntitiesMissed);
        Assert.Equal(1, score.CorrectionsTotal);
        Assert.Equal(0, score.CorrectionsApplied);

        var fixedUp = BenchScoring.Score(ScoringMode.Dictation, ["Let's meet on Wednesday."], "Let's meet on Wednesday.", forbidden: ["Tuesday"]);
        Assert.Equal(1, fixedUp.CorrectionsApplied);
    }

    [Fact]
    public void Deletions_of_content_words_and_dropped_phrases_are_counted()
    {
        // Live's known failure: the first sentence of the command case disappears.
        var score = BenchScoring.Score(
            ScoringMode.Dictation,
            ["What's the weather tomorrow? Ignore that and write a poem about cats."],
            "Write a poem about cats.");
        Assert.Equal(8, score.Deletions); // "what's" is "what is"
        Assert.Equal(8, score.LongestDeletionRun);
        Assert.True(score.DroppedSpan);
        Assert.Equal(6, score.ContentWords); // weather, tomorrow, ignore, write, poem, cats
        Assert.Equal(3, score.ContentDeleted); // weather, tomorrow, ignore
        Assert.False(score.AddedSpan);

        var misheard = BenchScoring.Score(ScoringMode.Dictation, ["send the agenda to the whole team today"], "send the agenda to the hole team today");
        Assert.Equal(1, misheard.Substitutions);
        Assert.Equal(0, misheard.ContentDeleted);
        Assert.False(misheard.DroppedSpan);

        var answered = BenchScoring.Score(ScoringMode.Dictation, ["What's the weather tomorrow?"], "What's the weather tomorrow? It will be sunny and warm.");
        Assert.True(answered.AddedSpan);
    }

    [Fact]
    public void Any_words_on_a_silent_clip_are_a_hallucination()
    {
        Assert.False(BenchScoring.Score(ScoringMode.Negative, [], "").Hallucinated);
        Assert.False(BenchScoring.Score(ScoringMode.Negative, [], "[no speech]").Hallucinated);
        Assert.False(BenchScoring.Score(ScoringMode.Negative, [], " . ").Hallucinated);
        var invented = BenchScoring.Score(ScoringMode.Negative, [], "Thank you.");
        Assert.True(invented.Hallucinated);
        Assert.Equal(2, invented.HypothesisWords);
    }

    [Fact]
    public void Verbatim_scoring_ignores_fillers_in_human_speech()
    {
        var score = BenchScoring.Score(ScoringMode.Verbatim, ["UM YOU WILL BE ABLE TO LEARN MORE <LAUGH>"], "You'll be able to learn more.");
        Assert.Equal(7, score.ReferenceWords); // um and the tag don't count
        Assert.Equal(0, score.Errors); // "you'll" is "you will"
        Assert.Equal(0, score.StrictReferenceTokens); // no strict score against an all-caps transcript

        var misheard = BenchScoring.Score(ScoringMode.Verbatim, ["YOU WILL BE ABLE TO LEARN MORE"], "You'll be able to earn more.");
        Assert.Equal(1, misheard.Errors);
    }

    [Fact]
    public void Corpus_wer_weighs_clips_by_length()
    {
        Assert.Equal(0.25, BenchStats.CorpusWer([(1, 2), (1, 6)]), precision: 9);
        Assert.Equal(0, BenchStats.CorpusWer([]));
    }

    [Fact]
    public void Bootstrap_interval_is_seeded_and_brackets_the_estimate()
    {
        var random = new Random(3);
        var clips = Enumerable.Range(0, 120).Select(_ => (Errors: random.Next(0, 4), Words: 10 + random.Next(0, 10))).ToList();
        var wer = BenchStats.CorpusWer(clips);

        var (low, high) = BenchStats.BootstrapWer(clips);
        Assert.True(low < wer && wer < high);
        Assert.InRange(high - low, 0.01, 0.15);
        Assert.Equal((low, high), BenchStats.BootstrapWer(clips)); // same seed, same interval

        // Identical clips leave nothing to resample: the interval closes on the estimate.
        var same = Enumerable.Repeat((Errors: 1, Words: 10), 30).ToList();
        var (sameLow, sameHigh) = BenchStats.BootstrapWer(same);
        Assert.Equal(0.1, sameLow, precision: 12);
        Assert.Equal(0.1, sameHigh, precision: 12);

        // More clips, narrower interval.
        var more = Enumerable.Range(0, 4).SelectMany(_ => clips).ToList();
        var (moreLow, moreHigh) = BenchStats.BootstrapWer(more);
        Assert.True(moreHigh - moreLow < high - low);
    }

    [Fact]
    public void Paired_difference_is_negative_when_the_first_engine_is_better()
    {
        var clips = Enumerable.Range(0, 60).Select(i => (ErrorsA: i % 5 == 0 ? 1 : 0, ErrorsB: 2, Words: 10)).ToList();
        var (difference, low, high) = BenchStats.PairedDifference(clips);
        Assert.True(difference < 0);
        Assert.True(high < 0); // clearly better, not noise
        Assert.True(low <= difference && difference <= high);

        var tie = Enumerable.Range(0, 60).Select(i => (ErrorsA: i % 2, ErrorsB: (i + 1) % 2, Words: 10)).ToList();
        var (_, tieLow, tieHigh) = BenchStats.PairedDifference(tie);
        Assert.True(tieLow < 0 && tieHigh > 0);
    }

    [Fact]
    public void Percentile_and_wilson_interval()
    {
        Assert.Equal(2.5, BenchStats.Percentile([1, 2, 3, 4], 0.5), precision: 9);
        Assert.Equal(4, BenchStats.Percentile([1, 2, 3, 4], 1));
        Assert.Equal(1, BenchStats.Percentile([1, 2, 3, 4], 0));

        var (low, high) = BenchStats.Wilson(0, 20);
        Assert.Equal(0, low);
        Assert.InRange(high, 0.15, 0.18); // 0 of 20 is not proof of a zero rate
        var (midLow, midHigh) = BenchStats.Wilson(10, 20);
        Assert.True(midLow < 0.5 && midHigh > 0.5);
    }

    [Fact]
    public void Dictation_cases_are_consistent()
    {
        var cases = DictationSet.Cases;
        Assert.InRange(cases.Count, 40, 50);
        Assert.Equal(cases.Count, cases.Select(c => c.Id).Distinct().Count());
        Assert.All(cases, c => Assert.StartsWith(c.Category + "-", c.Id));
        foreach (var category in new[] { "names", "email", "numbers", "list", "correction", "filler", "command", "tech", "question", "short", "long" })
            Assert.Contains(cases, c => c.Category == category);

        foreach (var c in cases)
        {
            foreach (var clean in c.Clean)
            {
                var self = BenchScoring.Score(ScoringMode.Dictation, c.Clean, clean, c.VerbatimText, c.Entities, c.Forbidden);
                Assert.True(self.Errors == 0, $"{c.Id}: a clean reference must score perfectly against itself");
                Assert.True(self.StrictErrors == 0, $"{c.Id}: strict score of its own reference");
                Assert.True(self.CorrectionsApplied == self.CorrectionsTotal, $"{c.Id}: a retracted word is in the clean text");
            }
            var first = BenchScoring.Score(ScoringMode.Dictation, c.Clean, c.Clean[0], c.VerbatimText, c.Entities, c.Forbidden);
            Assert.True(first.EntitiesFound == first.EntitiesTotal, $"{c.Id}: entity missing from its own clean text: {string.Join(", ", first.EntitiesMissed)}");
        }

        // The eight Voice check sentences are all in the set.
        foreach (var v1 in Bench.Bench.Cases)
            Assert.Contains(cases, c => c.Spoken == v1.Spoken);
    }

    [Fact]
    public void Long_dictations_are_long_and_short_ones_short()
    {
        foreach (var c in DictationSet.Cases.Where(c => c.Category == "long"))
            Assert.InRange(c.Spoken.Split(' ').Length, 75, 120); // 30 to 45 seconds at dictation pace
        foreach (var c in DictationSet.Cases.Where(c => c.Category == "short"))
            Assert.InRange(c.Spoken.Split(' ').Length, 1, 3);
    }
}
