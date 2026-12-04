namespace Verso.Core.Engine;

/// <summary>
/// Agrupa tokens timestampados em trechos para o editor.
/// O decoder TDT avanÃ§a atÃ© ~8 frames (0,64 s) entre tokens mesmo em fala contÃ­nua;
/// um limiar de 0,6 s cortava no meio da frase. Usa um limiar menor apÃ³s
/// pontuaÃ§Ã£o de fim de frase e espera o fim da frase para aplicar o limite de duraÃ§Ã£o.
/// </summary>
public static class ParakeetSegmentBuilder
{
    public const double DefaultPauseSeconds = 1.5;
    public const double MaxSegmentSeconds = 30;
    public const double TokenEndPaddingSeconds = 0.08;
    private const double MaxSpeechAlignmentSeconds = 0.32;
    private const double TimestampTolerance = 1e-9;

    public static IReadOnlyList<TranscriptionSegmentResult> Build(
        string fullText,
        IReadOnlyList<double> tokenTimestamps,
        IReadOnlyList<string> tokens,
        double pauseSeconds = DefaultPauseSeconds,
        IReadOnlyList<double>? speechResumeTimes = null)
    {
        if (tokens.Count == 0 || string.IsNullOrWhiteSpace(fullText))
        {
            return [];
        }

        if (tokenTimestamps.Count != tokens.Count)
        {
            var end = tokenTimestamps.Count > 0
                ? tokenTimestamps[^1] + TokenEndPaddingSeconds
                : 0;
            return [new TranscriptionSegmentResult(0, Math.Max(end, TokenEndPaddingSeconds), fullText)];
        }

        var segments = new List<TranscriptionSegmentResult>();
        var speechCuts = speechResumeTimes is null
            ? null
            : AlignSpeechResumptions(speechResumeTimes, tokenTimestamps, tokens);
        var start = 0;
        for (var i = 1; i <= tokens.Count; i++)
        {
            var isLast = i == tokens.Count;
            var gap = !isLast && tokenTimestamps[i] - tokenTimestamps[i - 1] >= pauseSeconds;
            var tooLong = !isLast
                && tokenTimestamps[i - 1] - tokenTimestamps[start] >= MaxSegmentSeconds;
            var split = speechCuts?.Contains(i) ?? (gap || tooLong);
            if (!isLast && (!split || !ParakeetVocab.IsWordBoundary(tokens[i - 1], tokens[i])))
            {
                continue;
            }

            var piece = string.Concat(tokens.Skip(start).Take(i - start)).Trim();
            if (piece.Length > 0)
            {
                var segStart = tokenTimestamps[start];
                var segEnd = tokenTimestamps[i - 1] + TokenEndPaddingSeconds;
                if (segEnd <= segStart)
                {
                    segEnd = segStart + TokenEndPaddingSeconds;
                }

                segments.Add(new TranscriptionSegmentResult(segStart, segEnd, piece)
                {
                    Words = BuildWords(tokens, tokenTimestamps, start, i),
                });
            }

            start = i;
        }

        return segments;
    }

    private static List<TranscriptionWordTiming> BuildWords(
        IReadOnlyList<string> tokens, IReadOnlyList<double> timestamps, int start, int end)
    {
        var words = new List<TranscriptionWordTiming>();
        var wordStart = start;
        for (var i = start + 1; i <= end; i++)
        {
            if (i < end && !ParakeetVocab.IsWordBoundary(tokens[i - 1], tokens[i]))
            {
                continue;
            }

            var text = string.Concat(tokens.Skip(wordStart).Take(i - wordStart));
            if (!string.IsNullOrWhiteSpace(text))
            {
                var wordEnd = timestamps[i - 1] + TokenEndPaddingSeconds;
                if (i < end)
                {
                    wordEnd = Math.Min(wordEnd, timestamps[i]);
                }

                words.Add(new TranscriptionWordTiming(text, timestamps[wordStart],
                    Math.Max(timestamps[wordStart], wordEnd)));
            }

            wordStart = i;
        }

        return words;
    }

    private static HashSet<int> AlignSpeechResumptions(
        IReadOnlyList<double> resumeTimes,
        IReadOnlyList<double> timestamps,
        IReadOnlyList<string> tokens)
    {
        var cuts = new HashSet<int>();
        var wordStarts = Enumerable.Range(1, tokens.Count - 1)
            .Where(i => tokens[i].Length > 0 && char.IsWhiteSpace(tokens[i][0])
                && tokens[i].AsSpan().TrimStart() is [var first, ..] && char.IsLetterOrDigit(first))
            .DistinctBy(i => timestamps[i])
            .ToArray();
        if (wordStarts.Length == 0)
        {
            return cuts;
        }

        var word = 0;
        foreach (var time in resumeTimes)
        {
            while (word + 1 < wordStarts.Length
                && Math.Abs(timestamps[wordStarts[word + 1]] - time) < Math.Abs(timestamps[wordStarts[word]] - time))
            {
                word++;
            }

            var distance = Math.Abs(timestamps[wordStarts[word]] - time);
            var tiedWithPrevious = word > 0
                && Math.Abs(Math.Abs(timestamps[wordStarts[word - 1]] - time) - distance) < TimestampTolerance;
            var tiedWithNext = word + 1 < wordStarts.Length
                && Math.Abs(Math.Abs(timestamps[wordStarts[word + 1]] - time) - distance) < TimestampTolerance;
            if (distance <= MaxSpeechAlignmentSeconds && !tiedWithPrevious && !tiedWithNext)
            {
                cuts.Add(wordStarts[word]);
            }
        }

        return cuts;
    }
}
