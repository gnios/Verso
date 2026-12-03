using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Playwright;
using Verso.App.Services;
using Verso.E2E.Support;

namespace Verso.E2E;

public sealed class EditorBridgeErrorE2ETests
{
    [Theory]
    [InlineData("Enter", 1, 4, "editor.split")]
    [InlineData("Backspace", 1, 0, "editor.merge")]
    [InlineData("Delete", 0, 8, "editor.merge")]
    [InlineData("Backspace", 1, 0, "editor.saveText")]
    public async Task RejectedSegmentEdit_ShowsErrorAndKeepsText(
        string key, int segmentIndex, int caret, string rejectedMethod)
    {
        const string error = "Segmento não encontrado.";
        var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        await using var server = new LocalAppServer(NullLogger<LocalAppServer>.Instance, wwwroot);
        server.Start();
        await PlaywrightHelper.EnsureBrowsersInstalledAsync();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        var rejection = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.PageError += (_, message) =>
        {
            if (message.Contains(error, StringComparison.Ordinal))
            {
                rejection.TrySetResult(message);
            }
        };

        await page.AddInitScriptAsync($$"""
            const send = (message) => window.external.receiveMessage(JSON.stringify(message));
            window.external.sendMessage = (raw) => {
              const { id, method } = JSON.parse(raw);
              queueMicrotask(() => {
                if (method === '{{rejectedMethod}}') {
                  send({ id, ok: false, error: '{{error}}' });
                } else if (method === 'editor.load') {
                  send({ id, ok: true, result: {
                    id: 'transcription', title: 'Entrevista', icon: '', status: 'Done', isDone: true,
                    meta: { durationSeconds: 4 }, tags: [], folders: [], folder: { id: null },
                    speakers: [], icons: [], hasSegments: true,
                    segments: [
                      { id: 'first', start: 0, end: 2, text: 'Primeiro', sortOrder: 0 },
                      { id: 'last', start: 2, end: 4, text: 'Segundo trecho', sortOrder: 1 }
                    ]
                  } });
                } else if (method === 'sidebar.load') {
                  send({ id, ok: true, result: { folders: [], tags: [] } });
                } else if (method === 'dashboard.load') {
                  send({ id, ok: true, result: { cards: [] } });
                } else {
                  send({ id, ok: true, result: null });
                }
                if (method === 'app.info') window.editorTestReady = true;
              });
            };
            """);
        await page.GotoAsync(server.BaseUrl);
        await page.WaitForFunctionAsync("() => window.editorTestReady === true", options: new() { Timeout = 5000 });
        await page.EvaluateAsync("""
            () => window.external.receiveMessage(JSON.stringify({
              event: 'navigation.changed',
              payload: { screen: 'Editor', parameter: { transcriptionId: 'transcription' } }
            }))
            """);

        var segments = page.Locator("textarea.seg-text");
        var target = segments.Nth(segmentIndex);
        await target.EvaluateAsync("(element, caret) => { element.focus(); element.setSelectionRange(caret, caret); }",
            caret, new() { Timeout = 5000 });
        await target.PressAsync(key);

        var visibleError = page.GetByText(error, new() { Exact = true });
        var displayed = Assertions.Expect(visibleError).ToBeVisibleAsync();
        await Task.WhenAny(displayed, rejection.Task);
        Assert.False(rejection.Task.IsCompleted, rejection.Task.IsCompleted ? await rejection.Task : null);
        await displayed;
        Assert.False(rejection.Task.IsCompleted);
        await Assertions.Expect(segments).ToHaveCountAsync(2);
        await Assertions.Expect(segments.Nth(0)).ToHaveValueAsync("Primeiro");
        await Assertions.Expect(segments.Nth(1)).ToHaveValueAsync("Segundo trecho");
    }
}
