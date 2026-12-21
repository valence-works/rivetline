using System.Text.Json;
using Azure;
using Azure.Security.KeyVault.Secrets;

namespace ValenceWorks.Rivetline.Studio.Cloud;

internal sealed class VaultFeedSecrets(Guid workspace, SecretClient vault, string purpose = "feed") : IFeedSecrets
{
    public FeedCredentials Read(Guid id)
    {
        try
        {
            var secret = vault.GetSecret(Key(id)).Value;
            if (secret.Properties.Enabled == false)
                throw Unavailable();
            return JsonSerializer.Deserialize<FeedCredentials>(secret.Value) ?? throw Unavailable();
        }
        catch (RequestFailedException error) when (error.Status is StatusCodes.Status404NotFound or StatusCodes.Status403Forbidden)
        {
            throw Unavailable();
        }
    }

    public void Save(Guid id, FeedCredentials credentials) =>
        vault.SetSecret(Key(id), JsonSerializer.Serialize(credentials));

    public void Remove(Guid id)
    {
        // Disable the current version so a retry can write the same logical secret name.
        var properties = vault.GetSecret(Key(id)).Value.Properties;
        properties.Enabled = false;
        vault.UpdateSecretProperties(properties);
    }

    public bool Exists(Guid id)
    {
        try
        {
            return vault.GetSecret(Key(id)).Value.Properties.Enabled != false;
        }
        catch (RequestFailedException error) when (error.Status is StatusCodes.Status404NotFound or StatusCodes.Status403Forbidden)
        {
            return false;
        }
    }

    private string Key(Guid id) => $"{purpose}-{workspace:N}-{id:N}";

    private FeedConnectionException Unavailable() =>
        new($"Saved {purpose} credentials are unavailable. Reconnect or update the credentials.");
}
