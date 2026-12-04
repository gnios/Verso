using Microsoft.ML.OnnxRuntime.Tensors;
using Verso.Core.Engine;

namespace Verso.Tests.Engine;

public class ParakeetVocabTests
{
    [Fact]
    public void Load_ParsesTokenIdsAndTreatsUnderscoreAsSpace()
    {
        var path = Path.Combine(Path.GetTempPath(), $"verso-vocab-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "a 0\n\u2581 1\nb 2\n<blk> 3\n");
        try
        {
            var vocab = ParakeetVocab.Load(path);
            Assert.Equal(4, vocab.Size);
            Assert.Equal(3, vocab.BlankIndex);
            Assert.Equal("a", vocab[0]);
            Assert.Equal(" ", vocab[1]);
            Assert.Equal("a b", vocab.Join([0, 1, 2]));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class ParakeetSegmentBuilderTests
{
    [Fact]
    public void Build_EmptyTokens_ReturnsEmptyList()
    {
        Assert.Empty(ParakeetSegmentBuilder.Build("", [], []));
    }

    [Fact]
    public void Build_SplitsWhenPauseIsAtLeastDefault()
    {
        var tokens = new[] { "olá ", "mundo", " depois" };
        var timestamps = new[] { 0.0, 0.16, 2.0 };
        var segments = ParakeetSegmentBuilder.Build("olá mundo depois", timestamps, tokens);

        Assert.Equal(2, segments.Count);
        Assert.Equal("olá mundo", segments[0].Text);
        Assert.Equal(0, segments[0].StartSeconds, precision: 2);
        Assert.Equal("depois", segments[1].Text);
        Assert.Equal(2.0, segments[1].StartSeconds, precision: 2);
        Assert.True(segments[1].EndSeconds > segments[1].StartSeconds);
    }

    [Fact]
    public void Build_DoesNotSplitOnTypicalTdtTokenDuration()
    {
        var tokens = new[] { "fala ", "contínua" };
        var timestamps = new[] { 0.0, 0.64 };
        var segments = ParakeetSegmentBuilder.Build("fala contínua", timestamps, tokens);

        Assert.Single(segments);
        Assert.Equal("fala contínua", segments[0].Text);
    }

    [Fact]
    public void Build_DoesNotSplitOnGapBelowPause()
    {
        var tokens = new[] { "ainda ", "junto" };
        var timestamps = new[] { 0.0, 1.2 };
        var segments = ParakeetSegmentBuilder.Build("ainda junto", timestamps, tokens);

        Assert.Single(segments);
        Assert.Equal("ainda junto", segments[0].Text);
    }

    [Fact]
    public void Build_DoesNotSplitWordOnPauseBetweenSubwordTokens()
    {
        string[] tokens = [" trans", "crição", " depois"];
        var segments = ParakeetSegmentBuilder.Build(string.Concat(tokens), [0.0, 2.0, 4.0], tokens);

        Assert.Equal(new[] { "transcrição", "depois" }, segments.Select(segment => segment.Text));
        var word = Assert.Single(segments[0].Words!);
        Assert.Equal("transcrição", word.Text.Trim());
        Assert.Equal(2.08, word.EndSeconds, precision: 2);
        Assert.Equal(4.0, segments[1].StartSeconds);
    }

    [Fact]
    public void Build_WaitsForWholeWordAfterDurationLimit()
    {
        string[] tokens = [" início", " trans", "cri", "ção", ".", " depois"];
        var segments = ParakeetSegmentBuilder.Build(
            string.Concat(tokens), [0.0, 29.8, 30.0, 30.2, 30.3, 30.5], tokens, pauseSeconds: 60);

        Assert.Equal(new[] { "início transcrição.", "depois" }, segments.Select(segment => segment.Text));
        Assert.Equal(30.5, segments[1].StartSeconds);
    }

    [Fact]
    public void Build_SplitsWhenSegmentExceedsMaxDuration()
    {
        var timestamps = Enumerable.Range(0, 32).Select(i => (double)i).ToArray();
        var tokens = timestamps.Select((_, i) => i == 31 ? "fim" : "x ").ToArray();
        var segments = ParakeetSegmentBuilder.Build(string.Concat(tokens), timestamps, tokens);

        Assert.Equal(2, segments.Count);
        Assert.Equal("fim", segments[1].Text);
        Assert.Equal(31.0, segments[1].StartSeconds, precision: 2);
        Assert.DoesNotContain("fim", segments[0].Text, StringComparison.Ordinal);
    }
}

public class ParakeetTdtGreedyTests
{
    [Fact]
    public void Decode_EmitsNonBlankTokensAndAdvancesDuration()
    {
        var frames = new[]
        {
            new float[] { 0 },
            new float[] { 1 },
            new float[] { 2 },
        };

        var (tokens, tokenFrames) = ParakeetTdtGreedy.Decode(
            frames,
            blankIndex: 0,
            vocabSize: 3,
            initialState: 0,
            decode: (prev, state, frame) =>
            {
                var t = (int)frame[0];
                if (t == 0)
                {
                    return ([10f, 1f, 0f], 1, state);
                }

                if (t == 1)
                {
                    return ([0f, 5f, 1f], 1, state + 1);
                }

                return ([8f, 0f, 0f], 1, state);
            });

        Assert.Equal([1], tokens);
        Assert.Equal([1], tokenFrames);
    }

    [Fact]
    public void ArgMax_ReturnsHighestIndexInRange()
    {
        Assert.Equal(2, ParakeetTdtGreedy.ArgMax([0.1f, 0.2f, 0.9f, 0.4f], 3));
    }
}

public class ParakeetEncoderFramesTests
{
    [Fact]
    public void Extract_ChannelsFirstShortAudio_ReturnsOneFramePerTimeStep()
    {
        var tensor = ChannelsFirstTensor(channels: 1024, time: 5);
        var frames = ParakeetEncoderFrames.Extract(tensor, encodedLength: 5);

        Assert.Equal(5, frames.Count);
        Assert.Equal(1024, frames[0].Length);
        Assert.Equal(3f, frames[3][0]);
        Assert.Equal(7f, frames[3][1]);
    }

    [Fact]
    public void Extract_ChannelsFirstWhenTimeExceedsChannels_DoesNotSwapAxes()
    {
        // O bug: T=2000 > C=1024 fazia a heurística dims[1] >= dims[2] falhar
        // e mandar 2000 "canais" para o decoder_joint (que espera 1024).
        var tensor = ChannelsFirstTensor(channels: 1024, time: 2000);
        var frames = ParakeetEncoderFrames.Extract(tensor, encodedLength: 2000);

        Assert.Equal(2000, frames.Count);
        Assert.All(frames, frame => Assert.Equal(1024, frame.Length));
        Assert.Equal(1999f, frames[1999][0]);
        Assert.Equal(7f, frames[3][1]);
    }

    private static DenseTensor<float> ChannelsFirstTensor(int channels, int time)
    {
        var data = new float[1 * channels * time];
        var tensor = new DenseTensor<float>(data, [1, channels, time]);
        for (var t = 0; t < time; t++)
        {
            tensor[0, 0, t] = t;
            tensor[0, 1, t] = 4 + t;
        }

        return tensor;
    }
}

public class ParakeetAudioChunkerTests
{
    [Fact]
    public void EmptyWindowRetry_StitchesRecoveredWordsAtAbsoluteTimes()
    {
        var sampleRate = AudioLoader.SampleRate;
        var audio = Enumerable.Repeat(0.1f, 20 * sampleRate).ToArray();
        var windows = new List<ParakeetAudioChunker.WindowTranscript>
        {
            new(0, 20, [17], ["antes "]),
        };
        var calls = 0;
        OnnxParakeetRecognizer.AppendWindowWithRetry(
            new ParakeetAudioChunker.Chunk(18 * sampleRate, audio),
            samples =>
            {
                calls++;
                if (calls == 1)
                {
                    Assert.Same(audio, samples);
                    return ([], []);
                }

                Assert.Equal(11 * sampleRate, samples.Length);
                return calls == 2
                    ? ([3, 9.8], ["primeira ", "emenda "])
                    : ([1.1, 5], ["emenda ", "segunda "]);
            },
            windows);
        windows.Add(new(36, 20, [2], ["depois "]));

        Assert.Equal(3, calls);
        Assert.Equal(new double[] { 0, 18, 27, 36 }, windows.Select(window => window.StartSeconds));
        var words = ParakeetAudioChunker.StitchWindowTokens(windows).SelectMany(segment => segment.Words!).ToArray();
        Assert.Equal(new[] { "antes ", "primeira ", "emenda ", "segunda ", "depois " }, words.Select(word => word.Text));
        Assert.Equal(new double[] { 17, 21, 27.8, 32, 38 }, words.Select(word => word.StartSeconds));
    }

    [Theory]
    [InlineData(0f, false, 1)]
    [InlineData(0.1f, true, 1)]
    [InlineData(0.1f, false, 3)]
    public void EmptyWindowRetry_PreservesOriginalWhenRetryIsUnneededOrEmpty(float sample, bool hasTokens, int expectedCalls)
    {
        var audio = Enumerable.Repeat(sample, 20 * AudioLoader.SampleRate).ToArray();
        var windows = new List<ParakeetAudioChunker.WindowTranscript>();
        var calls = 0;
        OnnxParakeetRecognizer.AppendWindowWithRetry(new(0, audio), _ =>
        {
            calls++;
            return hasTokens ? ([3], ["fala "]) : ([], []);
        }, windows);

        Assert.Equal(expectedCalls, calls);
        Assert.Equal(20, Assert.Single(windows).LengthSeconds);
    }

    [Fact]
    public void Split_ShortAudio_ReturnsSingleChunk()
    {
        var samples = new float[AudioLoader.SampleRate * 5];
        var chunks = ParakeetAudioChunker.Split(samples);

        Assert.Single(chunks);
        Assert.Equal(0, chunks[0].OffsetSamples);
        Assert.Same(samples, chunks[0].Samples);
    }

    [Fact]
    public void Split_LongAudio_UsesOverlapBetweenWindows()
    {
        var seconds = 50;
        var samples = new float[AudioLoader.SampleRate * seconds];
        var chunks = ParakeetAudioChunker.Split(samples);

        Assert.True(chunks.Count >= 3);
        Assert.Equal(0, chunks[0].OffsetSamples);
        Assert.Equal(
            (ParakeetAudioChunker.WindowSeconds - ParakeetAudioChunker.OverlapSeconds) * AudioLoader.SampleRate,
            chunks[1].OffsetSamples);
        Assert.Equal(ParakeetAudioChunker.WindowSamples(), chunks[0].Samples.Length);
        Assert.Equal(samples.Length, chunks[^1].OffsetSamples + chunks[^1].Samples.Length);
        Assert.Equal(chunks.Count, ParakeetAudioChunker.CountWindows(samples.Length));
    }

    [Fact]
    public void CountWindowsFromDuration_MatchesWindowsFromDuration()
    {
        Assert.Equal(1, ParakeetAudioChunker.CountWindowsFromDuration(5));
        Assert.Equal(1, ParakeetAudioChunker.CountWindowsFromDuration(20));
        Assert.Equal(2, ParakeetAudioChunker.CountWindowsFromDuration(20.1));
        Assert.Equal(3, ParakeetAudioChunker.CountWindowsFromDuration(50));
        Assert.Equal(3, ParakeetAudioChunker.WindowsFromDuration(50).Count);
        Assert.Equal(20, ParakeetAudioChunker.WindowsFromDuration(50)[0].LengthSeconds, precision: 5);
        Assert.Equal(14, ParakeetAudioChunker.WindowsFromDuration(50)[2].LengthSeconds, precision: 5);
    }

    [Fact]
    public void TrimOwnedRegion_LaterChunk_KeepsTokensFromOwnedHalfOfOverlap()
    {
        var timestamps = new[] { 0.2, 1.5 };
        var tokens = new[] { "drop ", "keep" };

        var trimmed = ParakeetAudioChunker.TrimOwnedRegion(
            timestamps,
            tokens,
            chunkStartSeconds: 18,
            isFirstChunk: false,
            isLastChunk: true,
            windowLengthSeconds: 20,
            overlapSeconds: 2);

        Assert.Single(trimmed);
        Assert.Equal("keep", trimmed[0].Text);
        Assert.Equal(19.5, trimmed[0].TimeSeconds, precision: 2);
    }

    [Fact]
    public void TrimOwnedRegion_LongUtteranceStartingInOverlap_KeepsOwnedTokens()
    {
        var timestamps = new[] { 0.2, 0.4, 1.5 };
        var tokens = new[] { "frase ", "perdida ", "continua" };

        var trimmed = ParakeetAudioChunker.TrimOwnedRegion(
            timestamps,
            tokens,
            chunkStartSeconds: 18,
            isFirstChunk: false,
            isLastChunk: true,
            windowLengthSeconds: 20,
            overlapSeconds: 2);

        Assert.Equal("continua", string.Concat(trimmed.Select(t => t.Text)));
        Assert.Equal(19.5, trimmed[0].TimeSeconds, precision: 2);
    }

    [Fact]
    public void TrimOwnedRegion_NonLastChunk_DropsTokensInLastHalfOfOverlap()
    {
        var timestamps = new[] { 18.5, 19.5 };
        var tokens = new[] { "keep ", "drop" };

        var trimmed = ParakeetAudioChunker.TrimOwnedRegion(
            timestamps,
            tokens,
            chunkStartSeconds: 0,
            isFirstChunk: true,
            isLastChunk: false,
            windowLengthSeconds: 20,
            overlapSeconds: 2);

        Assert.Single(trimmed);
        Assert.Equal("keep ", trimmed[0].Text);
        Assert.Equal(18.5, trimmed[0].TimeSeconds, precision: 2);
    }

    [Fact]
    public void StitchWindowTokens_UsesSpeechResumptionAtTheStartOfAWord()
    {
        var windows = new ParakeetAudioChunker.WindowTranscript[]
        {
            new(0, 4, [0.0, 0.16, 0.24, 0.32, 0.48, 0.48, 0.72, 0.80, 0.96],
                ["Tudo", " bem", "?", " Ah", "am", ".", " En", "tão", " vamos."])
        };

        var segments = ParakeetAudioChunker.StitchWindowTokens(windows, [0.36, 0.77, 2.0]);

        Assert.Equal(new[] { "Tudo bem?", "Aham.", "Então vamos." },
            segments.Select(segment => segment.Text));
        Assert.Equal(0.32, segments[1].StartSeconds);
        Assert.Equal(0.72, segments[2].StartSeconds);
    }

    [Fact]
    public void StitchWindowTokens_LongSentenceAcrossBoundary_DoesNotDropInteriorWords()
    {
        var windows = new[]
        {
            new ParakeetAudioChunker.WindowTranscript(
                0,
                20,
                [0.5, 18.5, 19.5],
                ["olá ", "mundo ", "perdido "]),
            new ParakeetAudioChunker.WindowTranscript(
                18,
                20,
                [0.5, 1.5, 5.0],
                ["mundo ", "perdido ", "depois"]),
        };

        var segments = ParakeetAudioChunker.StitchWindowTokens(windows);
        var text = string.Join(" ", segments.Select(s => s.Text.Trim()));

        Assert.Contains("olá", text, StringComparison.Ordinal);
        Assert.Contains("mundo", text, StringComparison.Ordinal);
        Assert.Contains("perdido", text, StringComparison.Ordinal);
        Assert.Contains("depois", text, StringComparison.Ordinal);
        Assert.Equal(1, CountWord(text, "mundo"));
        Assert.Equal(1, CountWord(text, "perdido"));
    }

    [Fact]
    public void StitchWindowTokens_OldSegmentTrim_WouldHaveDroppedTheTail()
    {
        var timestamps = new[] { 0.2, 0.4, 0.7, 1.1, 1.5 };
        var tokens = new[] { "frase ", "inteira ", "que ", "ainda ", "continua" };
        var asOneSegment = ParakeetSegmentBuilder.Build(string.Concat(tokens), timestamps, tokens);
        Assert.Single(asOneSegment);
        Assert.True(asOneSegment[0].StartSeconds < 1.0);
        Assert.Contains("continua", asOneSegment[0].Text, StringComparison.Ordinal);

        var windows = new[]
        {
            new ParakeetAudioChunker.WindowTranscript(0, 20, [17.0], ["antes "]),
            new ParakeetAudioChunker.WindowTranscript(18, 20, timestamps, tokens),
        };
        var stitched = ParakeetAudioChunker.StitchWindowTokens(windows);
        var text = string.Join(" ", stitched.Select(s => s.Text));

        Assert.Contains("continua", text, StringComparison.Ordinal);
        Assert.Contains("ainda", text, StringComparison.Ordinal);
        Assert.Contains("antes", text, StringComparison.Ordinal);
        Assert.DoesNotContain("frase", text, StringComparison.Ordinal);
    }

    [Fact]
    public void StitchWindowTokens_ContinuousSpeechAcrossWindows_StaysOneSegment()
    {
        var windows = new[]
        {
            new ParakeetAudioChunker.WindowTranscript(
                0,
                20,
                [17.5, 18.5],
                ["fala ", "continua "]),
            new ParakeetAudioChunker.WindowTranscript(
                18,
                20,
                [0.8, 1.2],
                ["continua ", "aqui"]),
        };

        var segments = ParakeetAudioChunker.StitchWindowTokens(windows);

        Assert.Single(segments);
        Assert.Equal("fala continua aqui", segments[0].Text);
        Assert.Equal(17.5, segments[0].StartSeconds, precision: 2);
    }

    [Fact]
    public void StitchWindowTokens_KeepsWholeWordFromOneWindowAtOverlap()
    {
        ParakeetAudioChunker.WindowTranscript[] windows =
        [
            new(0, 20, [18.4, 18.9, 19.1], [" uma", " trans", "crição"]),
            new(18, 20, [0.9, 1.1, 1.3], [" trans", "crições", " completa"]),
        ];

        var segment = Assert.Single(ParakeetAudioChunker.StitchWindowTokens(windows));

        Assert.Equal("uma transcrição completa", segment.Text);
    }

    [Theory]
    [InlineData(18.88, 1.12)]
    [InlineData(19.12, 0.88)]
    public void StitchWindowTokens_ReconcilesWordOnOppositeSidesOfCut(double leftTime, double rightTime)
    {
        ParakeetAudioChunker.WindowTranscript[] windows =
        [
            new(0, 20, [18.4, leftTime], [" uma", " palavra"]),
            new(18, 20, [rightTime, 1.5], [" Palavra,", " inteira"]),
        ];

        var segment = Assert.Single(ParakeetAudioChunker.StitchWindowTokens(windows));

        Assert.Equal("uma palavra inteira", segment.Text);
    }

    private static int CountWord(string text, string word)
    {
        var count = 0;
        var start = 0;
        while (true)
        {
            var i = text.IndexOf(word, start, StringComparison.Ordinal);
            if (i < 0)
            {
                return count;
            }

            count++;
            start = i + word.Length;
        }
    }
}

public class WordErrorRateTests
{
    [Fact]
    public void Compute_IdenticalTranscripts_IsZero()
    {
        Assert.Equal(0, WordErrorRate.Compute("olá mundo", "olá mundo"));
    }

    [Fact]
    public void Compute_OneSubstitutionInTwoWords_IsHalf()
    {
        Assert.Equal(0.5, WordErrorRate.Compute("olá mundo", "olá terra"), precision: 4);
    }

    [Fact]
    public void Compute_IgnoresPunctuationAndCasing()
    {
        Assert.Equal(0, WordErrorRate.Compute(
            "olá este é um teste",
            "Olá, este é um teste."));
    }
}
