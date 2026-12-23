using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Homebase.SignupGuard.Chat;

/// <summary>
/// Reads an identity's chat groups and posts to them, as the Homebase chat app does
/// </summary>
/// <remarks>
/// The formats are chat-kmp's (ChatMessageSenderService, ConversationAppDataJson, ChatProtocol) and odin-core's V2 drive
/// API. A chat message is a file on the Chat drive, whose own server delivers it to the group's members. This works while
/// that drive is a Server Share drive: once it is Private (odin-core docs/zero-knowledge-drives.md, "Work for Chat"), a
/// message's key has to be sealed for each member, and this has to change with it.
/// </remarks>
internal sealed class ChatClient(HttpClient http, ChatCredentials credentials)
{
    /// <summary>The Chat app, whose name and icon a push notification shows</summary>
    public const string ChatAppId = "2d781401-3804-4b57-b4aa-d8e4e2ef39f4";
    public const string ChatDriveAlias = "9ff813aff2d61e2f9b9db189e72d1a11";
    public const string ChatDriveType = "66ea8355ae4155c39b5a719166b510e3";

    public const int MessageFileType = 7878;
    public const int GroupFileType = 8888;

    /// <summary>The most an encrypted message may take, in base64</summary>
    public const int MostContentBytes = 7000;

    // ChatDeliveryStatus.Sent
    private const int Sent = 20;

    // The text is markdown; without a version it is read as an older rich text
    private const int MessageVersion = 1;

    private const int PageSize = 100;
    private const int MostPages = 50;

    private static readonly Guid GroupTag = Guid.Parse("b4e3c2d1-7f6a-4e8b-9c5d-1a2b3c4d5e6f");
    private static readonly Guid LeftTag = Guid.Parse("f3a7c2e1-9b4d-4e8f-a1c5-7d2e3f4b5c6d");

    private static readonly string Files = $"/api/v2/drives/{Guid.Parse(ChatDriveAlias)}/files";

    /// <summary>The groups the identity is in, by name. One-to-one chats, and groups it left, are not among them.</summary>
    public async Task<List<ChatGroup>> GroupsAsync(CancellationToken cancellationToken)
    {
        var groups = new List<ChatGroup>();
        string? cursor = null;
        for (var page = 0; page < MostPages; page++)
        {
            var batch = await QueryAsync(null, cursor, cancellationToken);
            groups.AddRange(ReadGroups(batch));
            var next = (string?)batch["cursorState"];
            if (batch["hasMoreRows"]?.GetValue<bool>() != true || next == null || next == cursor)
            {
                break;
            }
            cursor = next;
        }
        return groups.OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// The group as it is now. A query and not a read by id: the server takes in what waits in the identity's inbox
    /// first, so a change to the members is seen with no phone running.
    /// </summary>
    public async Task<ChatGroup> GroupAsync(Guid id, CancellationToken cancellationToken) =>
        ReadGroups(await QueryAsync(id, null, cancellationToken)).FirstOrDefault(g => g.Id == id) ??
        throw new ChatException($"{credentials.Identity} is not in the chat group any more.");

    /// <summary>
    /// Posts to everyone in the group, and returns those the identity's server cannot deliver to
    /// </summary>
    /// <exception cref="ChatException">It was not posted, or nobody can get it</exception>
    public async Task<string[]> SendAsync(ChatGroup group, string text, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var messageId = Guid.NewGuid();
        var recipients = group.Members.Where(m => m != credentials.Identity).ToArray();
        if (recipients.Length == 0)
        {
            throw new ChatException($"Nobody else is in the chat group {group.Name}.");
        }

        var content = JsonSerializer.Serialize(new
        {
            message = text,
            deliveryStatus = Sent,
            isEdited = false,
            version = MessageVersion,
        }, JsonSerializerOptions.Web);
        var (fileIv, fileKey, transferIv) = (ChatCrypto.RandomKey(), ChatCrypto.RandomKey(), ChatCrypto.RandomKey());
        var encrypted = Convert.ToBase64String(ChatCrypto.Encrypt(Encoding.UTF8.GetBytes(content), fileKey, fileIv));
        if (encrypted.Length > MostContentBytes)
        {
            throw new ChatException("The message is too long for one chat message.");
        }

        var instructions = JsonSerializer.SerializeToUtf8Bytes(new
        {
            transferIv,
            manifest = new { },
            transitOptions = new
            {
                recipients,
                sendContents = "all",
                useAppNotification = true,
                appNotificationOptions = new
                {
                    appId = ChatAppId,
                    typeId = group.Id,
                    tagId = messageId,
                    silent = false,
                    // Not encrypted: as the app's own, it says only that there is a message
                    unEncryptedMessage = $"You have a new message in {group.Name}",
                },
            },
        }, JsonSerializerOptions.Web);
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            encryptedKeyHeader = new
            {
                encryptionVersion = 1,
                type = "aes",
                iv = transferIv,
                encryptedAesKey = ChatCrypto.LockKeyHeader(fileIv, fileKey, credentials.SharedSecret, transferIv),
            },
            fileMetadata = new
            {
                allowDistribution = true,
                isEncrypted = true,
                appData = new
                {
                    uniqueId = messageId,
                    groupId = group.Id,
                    fileType = MessageFileType,
                    dataType = 0,
                    userDate = now.ToUnixTimeMilliseconds(),
                    content = encrypted,
                },
            },
        }, JsonSerializerOptions.Web);

        using var form = new MultipartFormDataContent
        {
            { Part(instructions, "application/json"), "instructions" },
            { Part(ChatCrypto.Encrypt(metadata, credentials.SharedSecret, transferIv), "application/octet-stream"), "metadata" },
        };
        var refused = Refused(await PostAsync(Files, form, cancellationToken));
        return refused.Length < recipients.Length
            ? refused
            : throw new ChatException($"{credentials.Identity} cannot reach anyone in {group.Name}. Is it connected to them?");

        static ByteArrayContent Part(byte[] bytes, string type) =>
            new(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };
    }

    //

    // The members whose copy could not even be queued, by the answer's recipientStatus (odin-core TransferStatus)
    private static string[] Refused(string answer)
    {
        try
        {
            return (JsonNode.Parse(answer)?["recipientStatus"]?.AsObject() ?? [])
                .Where(r => (string?)r.Value != "enqueued").Select(r => r.Key).ToArray();
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            // It was posted all the same
            return [];
        }
    }

    private async Task<JsonNode> QueryAsync(Guid? id, string? cursor, CancellationToken cancellationToken)
    {
        var query = JsonSerializer.SerializeToUtf8Bytes(new
        {
            queryParams = new { fileType = new[] { GroupFileType }, clientUniqueIdAtLeastOne = id is { } one ? new[] { one } : null },
            resultOptionsRequest = new { cursorState = cursor, maxRecords = PageSize, includeMetadataHeader = true },
        }, JsonSerializerOptions.Web);
        var iv = ChatCrypto.RandomKey();
        using var body = new StringContent(JsonSerializer.Serialize(new
        {
            iv,
            data = ChatCrypto.Encrypt(query, credentials.SharedSecret, iv),
        }), Encoding.UTF8, "application/json");
        var answer = await PostAsync($"{Files}/query-batch", body, cancellationToken);
        try
        {
            var envelope = JsonNode.Parse(answer)!;
            return JsonNode.Parse(ChatCrypto.Decrypt(Bytes(envelope["data"]), credentials.SharedSecret, Bytes(envelope["iv"])))!;
        }
        catch (Exception e) when (IsUnreadable(e))
        {
            throw new ChatException($"{credentials.Identity}'s answer could not be read.", inner: e);
        }
    }

    private IEnumerable<ChatGroup> ReadGroups(JsonNode batch)
    {
        foreach (var file in batch["searchResults"]?.AsArray() ?? [])
        {
            ChatGroup? group;
            try
            {
                group = ReadGroup(file!);
            }
            catch (Exception e) when (IsUnreadable(e))
            {
                // One damaged conversation does not hide the others
                continue;
            }
            if (group != null)
            {
                yield return group;
            }
        }
    }

    // The group in a conversation file; null for any other conversation, or one the identity is no longer in
    private ChatGroup? ReadGroup(JsonNode file)
    {
        if ((string?)file["fileState"] != "active")
        {
            return null;
        }

        var metadata = file["fileMetadata"]!;
        var appData = metadata["appData"]!;
        var content = (string?)appData["content"];
        if (string.IsNullOrEmpty(content) || Tags(metadata["localAppData"]).Contains(LeftTag))
        {
            return null;
        }

        if (metadata["isEncrypted"]!.GetValue<bool>())
        {
            var header = file["sharedSecretEncryptedKeyHeader"]!;
            if (!string.Equals((string?)header["type"], "aes", StringComparison.OrdinalIgnoreCase))
            {
                throw new ChatException($"{credentials.Identity}'s chat is on a private drive, which alerts cannot be posted to yet.");
            }
            var (fileIv, fileKey) = ChatCrypto.OpenKeyHeader(Bytes(header["encryptedAesKey"]), credentials.SharedSecret, Bytes(header["iv"]));
            content = Encoding.UTF8.GetString(ChatCrypto.Decrypt(Convert.FromBase64String(content), fileKey, fileIv));
        }

        var conversation = JsonNode.Parse(content)!;
        var members = (conversation["recipients"]?.AsArray() ?? [])
            .Select(m => ((string?)m)?.Trim().ToLowerInvariant())
            .OfType<string>().Where(m => m != "").Distinct().ToArray();
        // Groups from before the tag are told by their size
        if ((!Tags(appData).Contains(GroupTag) && members.Length <= 2) || !members.Contains(credentials.Identity))
        {
            return null;
        }
        var title = ((string?)conversation["title"])?.Trim();
        return new ChatGroup(Guid.Parse((string)appData["uniqueId"]!),
            string.IsNullOrEmpty(title) ? string.Join(", ", members.Where(m => m != credentials.Identity)) : title, members);
    }

    private static IEnumerable<Guid> Tags(JsonNode? of) =>
        (of?["tags"]?.AsArray() ?? []).Select(t => Guid.Parse((string)t!));

    private static byte[] Bytes(JsonNode? base64) => Convert.FromBase64String((string)base64!);

    private static bool IsUnreadable(Exception e) =>
        e is JsonException or FormatException or CryptographicException or InvalidOperationException
            or ArgumentException or NullReferenceException;

    private async Task<string> PostAsync(string path, HttpContent body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"https://{credentials.Identity}{path}") { Content = body };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credentials.Token);
        HttpStatusCode status;
        string answer;
        try
        {
            using var response = await http.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            answer = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception e) when (e is HttpRequestException or IOException ||
                                  (e is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            throw new ChatException($"{credentials.Identity} did not answer.", passing: true, e);
        }

        if ((int)status is >= 200 and < 300)
        {
            return answer;
        }
        throw status switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                new ChatException($"{credentials.Identity} does not accept the connection any more. Connect it again."),
            HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError =>
                new ChatException($"{credentials.Identity} answered {(int)status}.", passing: true)
                {
                    NotTaken = status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable,
                },
            _ => new ChatException($"{credentials.Identity} refused it ({(int)status}{(ErrorCode(answer) is { } code ? $", {code}" : "")})."),
        };
    }

    private static string? ErrorCode(string problem)
    {
        try
        {
            return JsonNode.Parse(problem)?["errorCode"]?.ToString();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
