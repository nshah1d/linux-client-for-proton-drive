namespace DriveLinux.Service.Sessions;

/// <summary>What one exchange of the stored refresh token proves about the stored session.</summary>
public enum StoredSessionProof
{
    /// <summary>Proton issued new tokens, which the store now holds.</summary>
    Alive,

    /// <summary>Proton refused the refresh token, or no session is stored.</summary>
    Ended,

    /// <summary>The exchange failed for another reason, or its new tokens could not be stored, so nothing is proved.</summary>
    Unproved,
}

/// <summary>
/// Proves the stored session one way or the other by exchanging its refresh token once. The running service's session
/// can end on Proton's refusal of a refresh while the stored session still works; only an exchange of the stored refresh
/// token tells the two apart, since a request that does not refresh can pass on an access token Proton still accepts.
/// </summary>
public static class StoredSessionCheck
{
    public static async Task<StoredSessionProof> RunAsync(IAccountService service, SessionSecrets secrets, CancellationToken cancellationToken)
    {
        if (!secrets.HasSession)
        {
            return StoredSessionProof.Ended;
        }

        var stored = secrets.Content.RefreshToken;
        var session = service.ResumeSession(secrets.Content, secrets.AccountCache());
        var ended = false;
        SessionDurability? durability = null;

        // The SDK reports the tokens it already held when an exchange fails for any reason but a refusal, so only a
        // refresh token other than the stored one shows that Proton issued new tokens.
        session.TokensRefreshed += (access, refresh) =>
        {
            if (refresh != stored)
            {
                durability = secrets.Rotate(access, refresh);
            }
        };
        session.Ended += () => ended = true;
        try
        {
            await session.RefreshTokensAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The outcome is read from the events the exchange raised, which say more than the exception does.
        }

        return ended ? StoredSessionProof.Ended
            : durability == SessionDurability.Durable ? StoredSessionProof.Alive
            : StoredSessionProof.Unproved;
    }
}
