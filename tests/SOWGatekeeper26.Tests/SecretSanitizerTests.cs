using Xunit;

public class SecretSanitizerTests
{
    [Fact]
    public void RedactKnownSecrets_ReplacesOnlyProvidedSecretLiterals()
    {
        const string password = "SuperSecretPassword123";
        string message = "Caller: admin, Params: player," + password;

        string sanitized = SecretSanitizer.RedactKnownSecrets(message, password);

        Assert.DoesNotContain(password, sanitized);
        Assert.Contains(SecretSanitizer.RedactedPlaceholder, sanitized);
        Assert.Contains("player", sanitized);
    }
}
