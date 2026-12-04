using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace Verso.Core.Engine;

internal static class SileroVoiceActivityDetector
{
    internal const string EnableEnvironmentVariable = "VERSO_PARAKEET_SILERO_VAD";
    internal const string AcousticMode = "acoustic";
    private const int FrameSamples = 512;
    private const int ContextSamples = 64;
    private const int MinimumPauseFrames = 3;
    private const double TimestampLeadSeconds = 0.16;

    internal readonly record struct Pause(int StartSample, int ResumeSample)
    {
        public double AlignedResumeTime => ResumeSample / (double)AudioLoader.SampleRate - TimestampLeadSeconds;
    }

    public static IReadOnlyList<Pause> FindPauses(float[] samples, CancellationToken cancellationToken)
    {
        using var resource = typeof(SileroVoiceActivityDetector).Assembly.GetManifestResourceStream("SileroVad.onnx")
            ?? throw new InvalidOperationException("Modelo Silero VAD ausente.");
        using var modelBytes = new MemoryStream();
        resource.CopyTo(modelBytes);
        using var options = new SessionOptions { IntraOpNumThreads = 1, InterOpNumThreads = 1 };
        using var session = new InferenceSession(modelBytes.ToArray(), options);

        var input = new DenseTensor<float>(new[] { 1, FrameSamples + ContextSamples });
        var state = new DenseTensor<float>(new[] { 2, 1, 128 });
        var sampleRate = new DenseTensor<long>(new long[] { AudioLoader.SampleRate }, Array.Empty<int>());
        var pauses = new List<Pause>();
        var active = false;
        var lastSpeechOffset = -1;

        for (var offset = 0; offset < samples.Length; offset += FrameSamples)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var frame = input.Buffer.Span[ContextSamples..];
            var count = Math.Min(FrameSamples, samples.Length - offset);
            samples.AsSpan(offset, count).CopyTo(frame);
            frame[count..].Clear();

            using var output = session.Run(new[]
            {
                NamedOnnxValue.CreateFromTensor("input", input),
                NamedOnnxValue.CreateFromTensor("state", state),
                NamedOnnxValue.CreateFromTensor("sr", sampleRate)
            });
            var probability = output.First().AsTensor<float>().First();
            state = new DenseTensor<float>(output.Last().AsTensor<float>().ToArray(), new[] { 2, 1, 128 });
            input.Buffer.Span[^ContextSamples..].CopyTo(input.Buffer.Span[..ContextSamples]);

            active = probability >= (active ? 0.35f : 0.50f);
            if (!active)
            {
                continue;
            }

            if (lastSpeechOffset >= 0 && offset - lastSpeechOffset >= (MinimumPauseFrames + 1) * FrameSamples)
            {
                pauses.Add(new Pause(lastSpeechOffset + FrameSamples, offset));
            }

            lastSpeechOffset = offset;
        }

        return pauses;
    }
}
