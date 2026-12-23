namespace Homebase.SignupGuard.Chat;

/// <summary>What signing in as an app gives: who, and what to call their identity with. Never logged.</summary>
/// <param name="Token">The client access token, in base64 as it is sent</param>
public sealed record ChatCredentials(string Identity, string Token, byte[] SharedSecret)
{
    public override string ToString() => $"{nameof(ChatCredentials)} for {Identity}";
}

/// <param name="Members">Everyone in it, the identity posting included</param>
public sealed record ChatGroup(Guid Id, string Name, IReadOnlyList<string> Members);

/// <summary>Why the chat could not be used, in words for an admin</summary>
/// <param name="passing">Whether trying again shortly may work</param>
public sealed class ChatException(string message, bool passing = false, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The identity's server said it did not take it</summary>
    public bool NotTaken { get; init; }

    /// <summary>A try to send the message got no clear answer, so it may be there</summary>
    public bool MaybePosted { get; set; }

    public bool Passing => passing;
}

/// <summary>Where the alerts go, and how it went last</summary>
/// <param name="EndsAt">When the identity stops accepting the token</param>
/// <param name="LastError">What went wrong with the last message; null when nothing did</param>
/// <param name="CheckError">Why the last daily check says messages cannot be posted now; null when they can</param>
public sealed record ChatStatus(string Identity, string ConnectedBy, long ConnectedAt, long EndsAt, Guid? GroupId,
    string? GroupName, bool Enabled, long? LastSentAt, long? LastErrorAt, string? LastError, string? CheckError);

/// <summary>Encrypts what is stored to call the identity with</summary>
public interface IChatSecrets
{
    string Protect(string plain);

    /// <exception cref="System.Security.Cryptography.CryptographicException">It cannot be opened any more</exception>
    string Unprotect(string cipher);
}
