using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Verso.App.Services;
using Verso.App.ViewModels;
using Verso.Core.Data.Entities;
using Verso.Core.Services;

namespace Verso.Tests.Services;

public class EditorBridgeTests
{
    [Theory]
    [InlineData("editor.merge", false)]
    [InlineData("editor.split", false)]
    [InlineData("editor.merge", true)]
    public async Task EditOfSegmentRemovedByMerge_ReturnsSuccessfulNoOp(string method, bool concurrent)
    {
        var (databaseServices, directory) = await TestDbHelper.CreateIsolatedDatabaseAsync();
        try
        {
            var factory = TestDbHelper.GetFactory(databaseServices);
            var transcription = new Transcription { Title = "Entrevista" };
            var previous = new Segment { Text = "Primeiro trecho", EndSeconds = 2 };
            var removed = new Segment { Text = "Segundo trecho", StartSeconds = 2, EndSeconds = 4, SortOrder = 1 };
            transcription.Segments.Add(previous);
            transcription.Segments.Add(removed);
            await using (var context = await factory.CreateDbContextAsync())
            {
                context.Transcriptions.Add(transcription);
                await context.SaveChangesAsync();
            }

            using var services = new ServiceCollection()
                .AddSingleton(factory)
                .AddScoped<LibraryService>()
                .AddSingleton<SegmentEditingService>()
                .AddSingleton<BridgeConfirmationService>()
                .AddSingleton<IConfirmationService>(sp => sp.GetRequiredService<BridgeConfirmationService>())
                .AddSingleton<NavigationService>()
                .AddSingleton<BridgeHost>()
                .AddSingleton<PhotinoWindowAccessor>()
                .AddSingleton<IThemeApplicator, NativeThemeApplicator>()
                .AddSingleton<ThemeService>()
                .AddSingleton<FeedbackViewModel>()
                .AddSingleton<NewPageModalViewModel>()
                .AddSingleton<SidebarViewModel>()
                .BuildServiceProvider();
            var replies = Channel.CreateUnbounded<JsonElement>();
            var bridge = new NativeBridge(message =>
            {
                using var reply = JsonDocument.Parse(message);
                replies.Writer.TryWrite(reply.RootElement.Clone());
            }, NullLogger<NativeBridge>.Instance);
            using var versoBridge = new VersoBridge(services, bridge, NullLogger<VersoBridge>.Instance);
            versoBridge.Attach();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var args = new { transcriptionId = transcription.Id, segmentId = removed.Id, text = removed.Text, caretIndex = 7 };
            bridge.HandleMessage(JsonSerializer.Serialize(new { id = 1, method = "editor.merge", args }));
            if (concurrent)
            {
                bridge.HandleMessage(JsonSerializer.Serialize(new { id = 2, method, args }));
            }

            var merge = await replies.Reader.ReadAsync(timeout.Token);
            if (!concurrent)
            {
                bridge.HandleMessage(JsonSerializer.Serialize(new { id = 2, method, args }));
            }
            var staleEdit = await replies.Reader.ReadAsync(timeout.Token);

            // Concurrent requests can respond in either order.
            if (concurrent && merge.GetProperty("result").ValueKind == JsonValueKind.Null)
            {
                (merge, staleEdit) = (staleEdit, merge);
            }
            Assert.True(merge.GetProperty("ok").GetBoolean(), merge.ToString());
            Assert.Equal(removed.Id, merge.GetProperty("result").GetProperty("removedId").GetGuid());
            Assert.True(staleEdit.GetProperty("ok").GetBoolean(), staleEdit.ToString());
            Assert.Equal(JsonValueKind.Null, staleEdit.GetProperty("result").ValueKind);

            var detail = await new LibraryService(factory).GetTranscriptionDetailAsync(transcription.Id);
            Assert.NotNull(detail);
            var remaining = Assert.Single(detail.Segments);
            Assert.Equal(previous.Id, remaining.Id);
            Assert.Equal("Primeiro trecho Segundo trecho", remaining.Text);
            Assert.Equal(4, remaining.EndSeconds);
        }
        finally
        {
            await ((ServiceProvider)databaseServices).DisposeAsync();
            TestDbHelper.Cleanup(directory);
        }
    }
}
