using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Octokit;

namespace OriathHub.Catalog.DataProcessor;

/// <summary>
///     Picks the GitHub client that reads a repository owner's repos. An installation token of the
///     OriathHub Plugin Access App covers only the account that installed it, so one token cannot read
///     another developer's private repository: with the App's credentials, every owner that installed
///     the App gets a token for its own installation. Other owners use the default client, which reads
///     public repositories only.
/// </summary>
internal sealed class GitHubClients
{
    private static readonly ProductHeaderValue UserAgent = new("OriathHub-Catalog-DataProcessor");

    private readonly GitHubClient fallback;
    private readonly string? appClientId;
    private readonly string? appPrivateKeyPem;
    private readonly Dictionary<string, GitHubClient> byOwner = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, long>? installations;
    private GitHubClient? appClient;

    /// <param name="token">Default token (gh_token / GITHUB_TOKEN), or null for anonymous access.</param>
    /// <param name="appClientId">The App's Client ID, or null when App credentials are not configured.</param>
    /// <param name="appPrivateKeyPem">The App's private key (PEM, PKCS#1 or PKCS#8).</param>
    public GitHubClients(string? token, string? appClientId, string? appPrivateKeyPem)
    {
        this.fallback = new GitHubClient(UserAgent);
        if (!string.IsNullOrWhiteSpace(token))
        {
            this.fallback.Credentials = new Credentials(token);
        }

        if (!string.IsNullOrWhiteSpace(appClientId) && !string.IsNullOrWhiteSpace(appPrivateKeyPem))
        {
            this.appClientId = appClientId;
            this.appPrivateKeyPem = appPrivateKeyPem;
        }
    }

    /// <summary>The client for <paramref name="owner"/>'s repositories.</summary>
    public async Task<GitHubClient> ForOwner(string owner)
    {
        if (this.byOwner.TryGetValue(owner, out var cached))
        {
            return cached;
        }

        var client = this.fallback;
        if (this.appClientId != null)
        {
            this.installations ??= await this.ListInstallations();
            if (this.installations.TryGetValue(owner, out var installationId))
            {
                var token = await this.AppClient().GitHubApps.CreateInstallationToken(installationId);
                client = new GitHubClient(UserAgent) { Credentials = new Credentials(token.Token) };
                Console.Error.WriteLine($"Using the OriathHub Plugin Access installation of {owner}.");
            }
        }

        this.byOwner[owner] = client;
        return client;
    }

    private async Task<Dictionary<string, long>> ListInstallations()
    {
        var all = await this.AppClient().GitHubApps.GetAllInstallationsForCurrent();
        Console.Error.WriteLine($"OriathHub Plugin Access is installed on {all.Count} account(s).");
        return all
            .Where(installation => installation.Account?.Login != null)
            .ToDictionary(installation => installation.Account.Login, installation => installation.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>A client authenticated as the App itself (JWT), for listing installations and minting their tokens.</summary>
    private GitHubClient AppClient()
    {
        if (this.appClient == null)
        {
            this.appClient = new GitHubClient(UserAgent)
            {
                Credentials = new Credentials(CreateAppJwt(this.appClientId!, this.appPrivateKeyPem!), AuthenticationType.Bearer),
            };
        }

        return this.appClient;
    }

    /// <summary>RS256 App JWT. GitHub accepts at most 10 minutes; iat is backdated 60 s for clock drift.</summary>
    private static string CreateAppJwt(string clientId, string privateKeyPem)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["alg"] = "RS256", ["typ"] = "JWT" }));
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object> { ["iat"] = now - 60, ["exp"] = now + 540, ["iss"] = clientId }));
        var signingInput = $"{header}.{payload}";

        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        var signature = rsa.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{signingInput}.{Base64Url(signature)}";
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
