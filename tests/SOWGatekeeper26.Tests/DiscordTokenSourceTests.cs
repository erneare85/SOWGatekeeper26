using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

public class DiscordTokenSourceTests : IDisposable
{
    private readonly string tempDirectory;
    private readonly List<string> diagnostics;

    public DiscordTokenSourceTests()
    {
        tempDirectory = Path.Combine(Path.GetTempPath(), "sowgk26-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDirectory);
        diagnostics = new List<string>();
    }

    public void Dispose()
    {
        if (Directory.Exists(tempDirectory))
            Directory.Delete(tempDirectory, recursive: true);
    }

    /// <summary>
    /// Builds an isolated token source for a single test case.
    /// </summary>
    private DiscordTokenSource CreateSource(string tokenFileName, Func<string, string> environmentReader)
    {
        string tokenFilePath = Path.Combine(tempDirectory, tokenFileName);
        return new DiscordTokenSource(tokenFilePath, environmentReader, diagnostics.Add);
    }

    [Fact]
    public void Resolve_UsesEnvironmentVariable_AndDoesNotCreateTokenFile()
    {
        string tokenFilePath = Path.Combine(tempDirectory, "bot_token.txt");
        var source = CreateSource("bot_token.txt", _ => "env-token-value");

        string resolved = source.Resolve();

        Assert.Equal("env-token-value", resolved);
        Assert.False(File.Exists(tokenFilePath));
    }

    [Fact]
    public void Resolve_UsesFileFallback_WhenEnvironmentVariableIsAbsent()
    {
        string tokenFilePath = Path.Combine(tempDirectory, "bot_token.txt");
        File.WriteAllText(tokenFilePath, "file-token-value");
        var source = CreateSource("bot_token.txt", _ => null);

        string resolved = source.Resolve();

        Assert.Equal("file-token-value", resolved);
    }

    [Fact]
    public void Resolve_ReturnsNull_WhenNoSourceIsAvailable()
    {
        var source = CreateSource("missing_bot_token.txt", _ => null);

        string resolved = source.Resolve();

        Assert.Null(resolved);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public void Resolve_TrimsWhitespace_WithoutWritingOrExposingSecret()
    {
        string tokenFilePath = Path.Combine(tempDirectory, "bot_token.txt");
        var source = CreateSource("bot_token.txt", _ => "  trimmed-env-token  ");

        string resolved = source.Resolve();

        Assert.Equal("trimmed-env-token", resolved);
        Assert.False(File.Exists(tokenFilePath));
        Assert.DoesNotContain("trimmed-env-token", string.Join(Environment.NewLine, diagnostics));
    }

    [Fact]
    public void Resolve_LogsSafeDiagnostic_WhenTokenFileReadFails()
    {
        string tokenFilePath = Path.Combine(tempDirectory, "bot_token.txt");
        File.WriteAllText(tokenFilePath, "file-token");

        using (var lockStream = new FileStream(tokenFilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var source = new DiscordTokenSource(tokenFilePath, _ => null, diagnostics.Add);

            Assert.Throws<IOException>(() => source.Resolve());
        }

        Assert.Contains(diagnostics, message => message.Contains("Failed to read Discord bot token file"));
        Assert.DoesNotContain("file-token", string.Join(Environment.NewLine, diagnostics));
    }
}
