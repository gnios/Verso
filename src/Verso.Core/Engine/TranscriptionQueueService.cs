using System.Diagnostics;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.Core.Catalogs;
using Verso.Core.Data;
using Verso.Core.Data.Entities;
using Verso.Core.Engine.Diarization;
using Verso.Core.Engine.Worker;
using Verso.Core.Update;

namespace Verso.Core.Engine;

public sealed class TranscriptionQueueService : BackgroundService, IUpdateIdleSignal
{
    private readonly IDbContextFactory<VersoDbContext> _dbContextFactory;
    private readonly ITranscriptionEngine _engine;
    private readonly ILogger<TranscriptionQueueService> _logger;
    private readonly AudioLoader? _audioLoader;
    private readonly ILocalDiarizer? _diarizer;
    private readonly Channel<TranscriptionJobRequest> _channel;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _jobCancellationSources = new();
    private readonly ConcurrentDictionary<Guid, byte> _cancelledJobs = new();
    private readonly ConcurrentDictionary<Guid, TranscriptionProgressEventArgs> _latestProgress = new();
    private readonly TaskCompletionSource _startupCompleted = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task StartupCompleted => _startupCompleted.Task;

    private int _activeJobs;

    public bool HasActiveWork => Volatile.Read(ref _activeJobs) > 0;

    public TranscriptionQueueService(
        IDbContextFactory<VersoDbContext> dbContextFactory,
        ITranscriptionEngine engine,
        ILogger<TranscriptionQueueService>? logger = null,
        AudioLoader? audioLoader = null,
        ILocalDiarizer? diarizer = null)
    {
        _dbContextFactory = dbContextFactory;
        _engine = engine;
        _logger = logger ?? NullLogger<TranscriptionQueueService>.Instance;
        _audioLoader = audioLoader;
        _diarizer = diarizer;
        _channel = Channel.CreateUnbounded<TranscriptionJobRequest>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
        });
    }

    public event EventHandler<TranscriptionStatusChangedEventArgs>? StatusChanged;
    public event EventHandler<TranscriptionProgressEventArgs>? ProgressChanged;

    /// <summary>
    /// Último progresso conhecido de um job ainda em andamento — sobrevive à recriação
    /// dos ViewModels ao navegar, para a UI não voltar à barra indeterminada.
    /// </summary>
    public bool TryGetLatestProgress(Guid transcriptionId, out TranscriptionProgressEventArgs progress) =>
        _latestProgress.TryGetValue(transcriptionId, out progress!);

    public Guid Enqueue(TranscriptionJobRequest request)
    {
        _cancelledJobs.TryRemove(request.TranscriptionId, out _);
        Interlocked.Increment(ref _activeJobs);

        if (!_channel.Writer.TryWrite(request))
        {
            Interlocked.Decrement(ref _activeJobs);
            throw new InvalidOperationException("Não foi possível enfileirar a transcrição.");
        }

        RaiseStatusChanged(request.TranscriptionId, TranscriptionStatusChanged.Queued);
        return request.TranscriptionId;
    }

    public void Cancel(Guid transcriptionId)
    {
        _cancelledJobs[transcriptionId] = 0;
        if (_jobCancellationSources.TryGetValue(transcriptionId, out var cts))
            cts.Cancel();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Escapa do SynchronizationContext do host (Photino/Blazor STA): sem isso,
        // continuations da fila podem rodar na UI thread e travar o front em 100%
        // enquanto PersistSuccessAsync grava no SQLite.
        await Task.Yield();

        try
        {
            await RecoverOrphanedJobsAsync(stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            _startupCompleted.TrySetResult();
        }

        await foreach (var request in _channel.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            await ProcessJobAsync(request, stoppingToken).ConfigureAwait(false);
    }

    private async Task RecoverOrphanedJobsAsync(CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var orphaned = await context.Transcriptions
            .Where(t => t.Status == TranscriptionStatus.InProgress)
            .ToListAsync(cancellationToken);

        if (orphaned.Count == 0)
            return;

        _logger.LogInformation(
            "Recuperando {Count} transcrição(ões) órfã(s) — status redefinido para Error",
            orphaned.Count);

        foreach (var transcription in orphaned)
        {
            transcription.Status = TranscriptionStatus.Error;
            transcription.ErrorMessage = "Interrompida";
            RaiseStatusChanged(transcription.Id, TranscriptionStatusChanged.Error, "Interrompida");
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    private async Task ProcessJobAsync(TranscriptionJobRequest request, CancellationToken stoppingToken)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        _jobCancellationSources[request.TranscriptionId] = linkedCts;

        try
        {
            if (_cancelledJobs.TryRemove(request.TranscriptionId, out _) || linkedCts.IsCancellationRequested)
            {
                await MarkCancelledAsync(request.TranscriptionId, stoppingToken).ConfigureAwait(false);
                return;
            }

            if (!File.Exists(request.MediaFilePath))
            {
                const string error = "Arquivo de mídia não encontrado. Restaure o arquivo ou importe a mídia novamente.";
                _logger.LogWarning("Mídia indisponível para a transcrição {TranscriptionId}", request.TranscriptionId);
                await UpdateStatusAsync(request.TranscriptionId, TranscriptionStatus.Error, error, stoppingToken)
                    .ConfigureAwait(false);
                RaiseStatusChanged(request.TranscriptionId, TranscriptionStatusChanged.Error, error);
                return;
            }

            await UpdateStatusAsync(request.TranscriptionId, TranscriptionStatus.InProgress, null, stoppingToken)
                .ConfigureAwait(false);
            RaiseStatusChanged(request.TranscriptionId, TranscriptionStatusChanged.InProgress);
            // Progress síncrono (sem capturar SyncContext): System.Progress<T> postaria
            // no contexto da UI e poderia serializar/bloquear atualizações de status.
            var progress = new SynchronousProgress<EngineProgress>(e =>
                RaiseProgressChanged(request.TranscriptionId, e.Stage, e.PartIndex, e.TotalParts));
            var stopwatch = Stopwatch.StartNew();
            _logger.LogInformation(
                "Transcrevendo {TranscriptionId}: engine={Engine}, dispositivo={Device}, modelo={Quality}, parakeet={ParakeetModel}",
                request.TranscriptionId,
                request.Engine,
                request.Device,
                request.Quality,
                request.ParakeetModel);
            var result = await _engine.TranscribeAsync(request, progress, linkedCts.Token)
                .ConfigureAwait(false);
            stopwatch.Stop();
            _logger.LogInformation(
                "Transcrição {TranscriptionId} concluída em {Seconds:F1}s — persistindo resultados…",
                request.TranscriptionId,
                stopwatch.Elapsed.TotalSeconds);
            if (_diarizer is not null
                && await GetSpeakerModeAsync(request.TranscriptionId, linkedCts.Token).ConfigureAwait(false)
                    == SpeakerMode.Automatic)
            {
                RaiseProgressChanged(request.TranscriptionId, "diarizing", null, null);
                result = new TranscriptionResult(
                    await DiarizeOrFallbackAsync(request, result.Segments, linkedCts.Token)
                        .ConfigureAwait(false));
            }

            // Whisper terminou; ainda falta gravar segmentos — UI não deve parecer “pronta”.
            RaiseProgressChanged(request.TranscriptionId, "saving", null, null);
            await PersistSuccessAsync(request, result, stopwatch.Elapsed.TotalSeconds, stoppingToken)
                .ConfigureAwait(false);

            RaiseStatusChanged(request.TranscriptionId, TranscriptionStatusChanged.Done);
        }
        catch (OperationCanceledException) when (linkedCts.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
        {
            await MarkCancelledAsync(request.TranscriptionId, stoppingToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Erro ao transcrever {TranscriptionId}: {ErrorMessage}",
                request.TranscriptionId,
                ex.Message);
            await UpdateStatusAsync(request.TranscriptionId, TranscriptionStatus.Error, ex.Message, stoppingToken);
            RaiseStatusChanged(request.TranscriptionId, TranscriptionStatusChanged.Error, ex.Message);
        }
        finally
        {
            _jobCancellationSources.TryRemove(request.TranscriptionId, out _);
            _cancelledJobs.TryRemove(request.TranscriptionId, out _);
            Interlocked.Decrement(ref _activeJobs);
        }
    }

    private async Task MarkCancelledAsync(Guid transcriptionId, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Transcrição {TranscriptionId} cancelada pelo usuário", transcriptionId);
        await UpdateStatusAsync(transcriptionId, TranscriptionStatus.Error, "Cancelada", cancellationToken)
            .ConfigureAwait(false);
        RaiseStatusChanged(transcriptionId, TranscriptionStatusChanged.Error, "Cancelada");
    }

    private async Task PersistSuccessAsync(
        TranscriptionJobRequest request,
        TranscriptionResult result,
        double processingSeconds,
        CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var transcription = await context.Transcriptions
            .SingleOrDefaultAsync(t => t.Id == request.TranscriptionId, cancellationToken);

        if (transcription is null)
        {
            throw new InvalidOperationException($"Transcrição {request.TranscriptionId} não encontrada.");
        }

        await context.Segments
            .Where(s => s.TranscriptionId == request.TranscriptionId)
            .ExecuteDeleteAsync(cancellationToken);

        await context.Speakers
            .Where(s => s.TranscriptionId == request.TranscriptionId)
            .ExecuteDeleteAsync(cancellationToken);

        var speakersByName = new Dictionary<string, Speaker>(StringComparer.Ordinal);
        var sortOrder = 0;
        foreach (var segment in result.Segments)
        {
            Speaker? speaker = null;
            if (!string.IsNullOrEmpty(segment.SpeakerName))
            {
                if (!speakersByName.TryGetValue(segment.SpeakerName, out speaker))
                {
                    speaker = new Speaker
                    {
                        Id = Guid.NewGuid(),
                        TranscriptionId = request.TranscriptionId,
                        Name = segment.SpeakerName,
                        ColorHex = SpeakerColorCatalog.ColorAtIndex(speakersByName.Count),
                    };
                    speakersByName[segment.SpeakerName] = speaker;
                    context.Speakers.Add(speaker);
                }
            }

            context.Segments.Add(new Segment
            {
                Id = Guid.NewGuid(),
                TranscriptionId = request.TranscriptionId,
                StartSeconds = segment.StartSeconds,
                EndSeconds = segment.EndSeconds,
                Text = segment.Text,
                SortOrder = sortOrder++,
                SpeakerId = speaker?.Id,
            });
        }

        var duration = result.Segments.Count > 0 ? result.Segments.Max(s => s.EndSeconds) : 0d;
        transcription.Status = TranscriptionStatus.Done;
        transcription.ErrorMessage = null;
        transcription.DurationSeconds = duration;
        transcription.ProcessingDurationSeconds = processingSeconds;

        await context.SaveChangesAsync(cancellationToken);
        _latestProgress.TryRemove(request.TranscriptionId, out _);
        await transaction.CommitAsync(cancellationToken);

        // Atualiza o cache de RTF para refinar estimativas futuras deste modelo+dispositivo
        if (duration > 0 && processingSeconds > 0)
        {
            var actualRtf = processingSeconds / duration;
            TranscriptionEstimator.RecordRtf(request.Quality, request.Device, actualRtf);
        }
    }

    private async Task<SpeakerMode> GetSpeakerModeAsync(Guid transcriptionId, CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Transcriptions
            .Where(t => t.Id == transcriptionId)
            .Select(t => t.SpeakerMode)
            .SingleAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<TranscriptionSegmentResult>> DiarizeOrFallbackAsync(
        TranscriptionJobRequest request,
        IReadOnlyList<TranscriptionSegmentResult> segments,
        CancellationToken cancellationToken)
    {
        try
        {
            if (_audioLoader is null || _diarizer is null)
            {
                return FallbackSingleSpeaker(segments);
            }

            await _diarizer.EnsureReadyAsync(cancellationToken).ConfigureAwait(false);
            var samples = _audioLoader.LoadDiarizationSamples16kHz(request.MediaFilePath);
            return _diarizer.Diarize(samples, segments, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Diarização falhou para {TranscriptionId}; usando Locutor 1",
                request.TranscriptionId);
            return FallbackSingleSpeaker(segments);
        }
    }

    private static IReadOnlyList<TranscriptionSegmentResult> FallbackSingleSpeaker(
        IReadOnlyList<TranscriptionSegmentResult> segments) =>
        segments
            .Select(s => s with { SpeakerName = SpeakerTurnAssembler.SpeakerOne })
            .ToList();

    private async Task UpdateStatusAsync(
        Guid transcriptionId,
        TranscriptionStatus status,
        string? errorMessage,
        CancellationToken cancellationToken)
    {
        await using var context = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var updated = await context.Transcriptions
            .Where(t => t.Id == transcriptionId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(t => t.Status, status)
                    .SetProperty(t => t.ErrorMessage, errorMessage),
                cancellationToken);

        if (updated == 0)
        {
            _logger.LogWarning(
                "Transcrição {TranscriptionId} não encontrada ao atualizar status — pode ter sido excluída.",
                transcriptionId);
        }
    }

    private void RaiseStatusChanged(
        Guid transcriptionId,
        TranscriptionStatusChanged status,
        string? errorMessage = null)
    {
        if (status is TranscriptionStatusChanged.Queued
            or TranscriptionStatusChanged.Done
            or TranscriptionStatusChanged.Error)
        {
            _latestProgress.TryRemove(transcriptionId, out _);
        }

        StatusChanged?.Invoke(this, new TranscriptionStatusChangedEventArgs(transcriptionId, status)
        {
            ErrorMessage = errorMessage,
        });
    }

    private void RaiseProgressChanged(
        Guid transcriptionId,
        string stage,
        int? partIndex,
        int? totalParts)
    {
        var args = new TranscriptionProgressEventArgs(transcriptionId, stage, partIndex, totalParts);
        _latestProgress[transcriptionId] = args;
        ProgressChanged?.Invoke(this, args);
    }

    /// <summary>
    /// <see cref="IProgress{T}"/> síncrono — não captura <see cref="SynchronizationContext"/>,
    /// ao contrário de <see cref="Progress{T}"/>.
    /// </summary>
    private sealed class SynchronousProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value) => callback(value);
    }
}

public static class EngineServiceCollectionExtensions
{
    /// <summary>
    /// Registra as dependências do motor Whisper (fábrica/processador/gestão de modelo), sem a
    /// fila de transcrição nem o registro de <see cref="ITranscriptionEngine"/>. Usado tanto pelo
    /// host in-process (<see cref="AddVersoEngine"/>) quanto pelo processo worker isolado
    /// (<c>Verso.Worker</c>), que resolve <see cref="WhisperTranscriptionEngine"/> diretamente.
    /// </summary>
    public static IServiceCollection AddWhisperEngine(this IServiceCollection services)
    {
        services.AddSingleton<FfmpegLocator>();
        services.AddSingleton<AudioLoader>();
        services.AddSingleton<ModelManager>();
        services.AddSingleton<IWhisperFactoryCache, WhisperFactoryCache>();
        services.AddSingleton<IWhisperProcessorFactory, WhisperProcessorFactory>();
        services.AddSingleton<WhisperTranscriptionEngine>();
        return services;
    }

    public static IServiceCollection AddParakeetEngine(this IServiceCollection services)
    {
        services.AddSingleton<ParakeetModelManager>();
        services.AddSingleton<IParakeetRecognizerFactory, OnnxParakeetRecognizerFactory>();
        services.AddSingleton<ParakeetTranscriptionEngine>();
        return services;
    }

    public static IServiceCollection AddVersoEngine(this IServiceCollection services, bool enableDiarization = true)
    {
        services.AddWhisperEngine();
        services.AddParakeetEngine();
        services.AddSingleton<IWorkerExecutableLocator, WorkerExecutableLocator>();
        services.AddSingleton<IWorkerProcessFactory, WorkerProcessFactory>();
        services.AddSingleton<ITranscriptionEngine, WorkerProcessTranscriptionEngine>();
        if (enableDiarization)
        {
            services.AddSingleton<SherpaSpeakerModels>();
            services.AddSingleton<ILocalDiarizer, SherpaDiarizer>();
        }
        services.AddSingleton<FfmpegLocator>();
        services.AddSingleton<AudioLoader>();
        services.AddSingleton<TranscriptionQueueService>();
        services.AddSingleton<IUpdateIdleSignal>(sp => sp.GetRequiredService<TranscriptionQueueService>());
        services.AddHostedService(sp => sp.GetRequiredService<TranscriptionQueueService>());
        return services;
    }
}
