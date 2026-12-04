using Verso.Core.Engine.Diarization;

namespace Verso.Core.Engine;

internal static class ParakeetAcousticPauseFilter
{
    private const int LongPauseSamples = AudioLoader.SampleRate * 8 / 10;
    private const int WindowSamples = AudioLoader.SampleRate * 14 / 10;
    private const double MinimumContrast = 0.10;

    public static IReadOnlyList<double> Filter(
        float[] samples,
        IReadOnlyList<SileroVoiceActivityDetector.Pause> pauses,
        ISpeakerEmbedder embedder,
        CancellationToken cancellationToken)
    {
        var resumptions = new List<double>();
        foreach (var pause in pauses)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pause.ResumeSample - pause.StartSample >= LongPauseSamples
                || HasAcousticContrast(samples, pause, embedder))
            {
                resumptions.Add(pause.AlignedResumeTime);
            }
        }

        return resumptions;
    }

    private static bool HasAcousticContrast(
        float[] samples,
        SileroVoiceActivityDetector.Pause pause,
        ISpeakerEmbedder embedder)
    {
        var leftNear = EmbedWindow(samples, pause.StartSample - WindowSamples, embedder);
        var leftFar = EmbedWindow(samples, pause.StartSample - 2 * WindowSamples, embedder);
        var rightNear = EmbedWindow(samples, pause.ResumeSample, embedder);
        var rightFar = EmbedWindow(samples, pause.ResumeSample + WindowSamples, embedder);

        var within = (SpeakerTurnAssembler.Cosine(leftNear, leftFar)
            + SpeakerTurnAssembler.Cosine(rightNear, rightFar)) / 2.0;
        var across = (SpeakerTurnAssembler.Cosine(leftNear, rightNear)
            + SpeakerTurnAssembler.Cosine(leftNear, rightFar)
            + SpeakerTurnAssembler.Cosine(leftFar, rightNear)
            + SpeakerTurnAssembler.Cosine(leftFar, rightFar)) / 4.0;
        return within - across >= MinimumContrast;
    }

    private static float[] EmbedWindow(float[] samples, int startSample, ISpeakerEmbedder embedder)
    {
        var start = Math.Clamp(startSample, 0, samples.Length);
        var end = Math.Clamp(startSample + WindowSamples, 0, samples.Length);
        return embedder.Embed(samples.AsSpan(start, end - start));
    }
}
