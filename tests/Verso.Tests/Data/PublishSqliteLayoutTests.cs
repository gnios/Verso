using System.Diagnostics;

namespace Verso.Tests.Data;

public class PublishSqliteLayoutTests
{
    [Theory]
    [InlineData("e_sqlite3.dll")]
    [InlineData("libe_sqlite3.so")]
    [InlineData("libe_sqlite3.dylib")]
    public async Task PublishLayout_KeepsSqliteNextToEachExecutable(string libraryName)
    {
        if (!OperatingSystem.IsWindows())
            return;

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Verso.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var layoutScript = Path.Combine(directory.FullName, "scripts", "layout-payload.ps1");

        var publish = Directory.CreateTempSubdirectory("verso-sqlite-layout-");
        try
        {
            var engine = publish.CreateSubdirectory("engine");
            publish.CreateSubdirectory("wwwroot");
            publish.CreateSubdirectory("runtimes");
            var appLibrary = Path.Combine(publish.FullName, libraryName);
            var workerLibrary = Path.Combine(engine.FullName, libraryName);
            await File.WriteAllTextAsync(appLibrary, "app");
            await File.WriteAllTextAsync(workerLibrary, "worker");

            var start = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass",
                "-File", layoutScript, "-PublishDir", publish.FullName })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the publish layout script.");
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(process.ExitCode == 0, await error);
            Assert.True(File.Exists(appLibrary), $"Missing {libraryName} beside Verso.App.");
            Assert.Equal("app", await File.ReadAllTextAsync(appLibrary));
            Assert.Equal("worker", await File.ReadAllTextAsync(workerLibrary));
        }
        finally
        {
            publish.Delete(recursive: true);
        }
    }
}
