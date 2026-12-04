using Verso.Core.Engine;
using Verso.Core.Engine.Diarization;

namespace Verso.Tests.Engine;

public class ParakeetAcousticPauseFilterTests
{
    [Fact]
    public void Filter_KeepsVoiceChangeAndLongPauseButSkipsShortPauseInSameVoice()
    {
        const int rate = AudioLoader.SampleRate;
        var samples = Enumerable.Repeat(-1f, rate * 3)
            .Concat(Enumerable.Repeat(1f, rate * 7)).ToArray();
        SileroVoiceActivityDetector.Pause[] pauses =
        [
            new(rate * 3, rate * 3 + 1600),
            new(rate * 6, rate * 6 + 1600),
            new(rate * 7, rate * 7 + 12800)
        ];

        var accepted = ParakeetAcousticPauseFilter.Filter(samples, pauses, new SampleEmbedder(), CancellationToken.None);

        Assert.Equal(new[] { pauses[0].AlignedResumeTime, pauses[2].AlignedResumeTime }, accepted);
    }

    private sealed class SampleEmbedder : ISpeakerEmbedder
    {
        public Task EnsureReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public float[] Embed(ReadOnlySpan<float> samples16kHz) =>
            samples16kHz[0] < 0 ? [1, 0] : [0, 1];
    }
}
