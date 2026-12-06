using System.Security.Cryptography;

namespace AgentDock.Service;

public sealed class LocalSecurity
{
    public string Token { get; }
    public string TokenPath { get; }

    public LocalSecurity(IHostEnvironment environment, IConfiguration configuration)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AgentDock");
        Directory.CreateDirectory(root);
        TokenPath = configuration["AgentDock:TokenPath"] ?? Path.Combine(root, "service-token");
        Directory.CreateDirectory(Path.GetDirectoryName(TokenPath)!);
        if (File.Exists(TokenPath))
        {
            Token = File.ReadAllText(TokenPath).Trim();
        }
        else
        {
            Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(TokenPath, Token);
        }

        if (string.IsNullOrWhiteSpace(Token))
        {
            Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            File.WriteAllText(TokenPath, Token);
        }
    }

    public bool IsAuthorized(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/health"))
        {
            return true;
        }

        if (context.Request.Headers.TryGetValue("X-AgentDock-Token", out var headerToken))
        {
            return FixedEquals(Token, headerToken.ToString());
        }

        var authorization = context.Request.Headers.Authorization.ToString();
        return authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            && FixedEquals(Token, authorization[7..]);
    }

    private static bool FixedEquals(string expected, string actual)
    {
        var expectedBytes = System.Text.Encoding.UTF8.GetBytes(expected);
        var actualBytes = System.Text.Encoding.UTF8.GetBytes(actual);
        return expectedBytes.Length == actualBytes.Length
            && CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}
