using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Homebase.SignupGuard.Tests;

/// <summary>
/// An identity's Chat drive over odin-core's V2 API, in memory. It opens and seals everything itself, by odin-core's
/// formats, so what the sender gets wrong it cannot read.
/// </summary>
public sealed class FakeChatIdentity : HttpMessageHandler
{
    public sealed record Message(Guid Id, Guid Group, string Text, string[] Recipients, JsonNode Instructions, JsonNode Metadata);

    private const string Files = "/api/v2/drives/9ff813af-f2d6-1e2f-9b9d-b189e72d1a11/files";
    private const string GroupTag = "b4e3c2d1-7f6a-4e8b-9c5d-1a2b3c4d5e6f";
    private const string LeftTag = "f3a7c2e1-9b4d-4e8f-a1c5-7d2e3f4b5c6d";

    private readonly List<JsonObject> _conversations = [];
    private readonly List<Message> _messages = [];
    private string _token = Convert.ToBase64String(new byte[33]);
    private byte[] _sharedSecret = RandomNumberGenerator.GetBytes(16);

    public string Token => _token;
    public byte[] SharedSecret => _sharedSecret;

    /// <summary>Answers every call with this instead</summary>
    public HttpStatusCode? Refuse { get; set; }

    /// <summary>Answers every message with this instead, but not questions</summary>
    public HttpStatusCode? RefuseMessages { get; set; }

    /// <summary>Takes the next message, and then does not say so</summary>
    public bool LoseNextAnswer { get; set; }
    public bool LoseEveryAnswer { get; set; }

    /// <summary>Members the identity's server cannot send to</summary>
    public string[] Unreachable { get; set; } = [];

    public int PageSize { get; set; } = 100;
    public int Calls { get; private set; }

    public List<Message> Messages
    {
        get
        {
            lock (_messages)
            {
                return [.. _messages];
            }
        }
    }

    public void Accept(byte[] token, byte[] sharedSecret) => (_token, _sharedSecret) = (Convert.ToBase64String(token), sharedSecret);

    public Guid AddGroup(string? title, params string[] members) => Add(title, members, [GroupTag], []);

    public Guid Add(string? title, string[] members, string[] tags, string[] localTags)
    {
        var id = Guid.NewGuid();
        var content = JsonSerializer.Serialize(new { title, version = 1, recipients = members });
        var (iv, key, headerIv) = (RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(16), RandomNumberGenerator.GetBytes(16));
        _conversations.Add(JsonSerializer.SerializeToNode(new
        {
            fileState = "active",
            sharedSecretEncryptedKeyHeader = new
            {
                encryptionVersion = 1, type = "aes", iv = headerIv, encryptedAesKey = Seal([.. iv, .. key], _sharedSecret, headerIv),
            },
            fileMetadata = new
            {
                isEncrypted = true,
                appData = new { uniqueId = id, fileType = 8888, tags, content = Convert.ToBase64String(Seal(Encoding.UTF8.GetBytes(content), key, iv)) },
                localAppData = new { tags = localTags },
            },
        })!.AsObject());
        return id;
    }

    public void AddLeftGroup(string title, params string[] members) => Add(title, members, [GroupTag], [LeftTag]);

    public void Damage(Guid id) => Find(id)["fileMetadata"]!["appData"]!["content"] = "bm90IGVuY3J5cHRlZA==";

    public void MakePrivate(Guid id) => Find(id)["sharedSecretEncryptedKeyHeader"]!["type"] = "driveKeyLocked";

    public void Remove(Guid id) => _conversations.Remove(Find(id));

    private JsonObject Find(Guid id) => _conversations.Single(c => IdOf(c) == id);

    private static Guid IdOf(JsonObject conversation) => (Guid)conversation["fileMetadata"]!["appData"]!["uniqueId"]!;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        if (Refuse is { } refuse)
        {
            return new HttpResponseMessage(refuse);
        }
        if (request.Headers.Authorization?.ToString() != $"Bearer {_token}")
        {
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        }
        return request.RequestUri!.AbsolutePath switch
        {
            $"{Files}/query-batch" => Query(JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!),
            Files when RefuseMessages is { } refused => new HttpResponseMessage(refused),
            Files => await TakeAsync((MultipartFormDataContent)request.Content!, cancellationToken),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        };
    }

    private HttpResponseMessage Query(JsonNode envelope)
    {
        var query = JsonNode.Parse(Open(envelope["data"]!, _sharedSecret, envelope["iv"]!))!;
        var ids = query["queryParams"]!["clientUniqueIdAtLeastOne"]?.AsArray().Select(i => (Guid)i!).ToArray();
        var from = int.Parse((string?)query["resultOptionsRequest"]!["cursorState"] ?? "0");
        var found = _conversations.Where(c => ids == null || ids.Contains(IdOf(c))).ToArray();
        var page = found.Skip(from).Take(PageSize).ToArray();
        var iv = RandomNumberGenerator.GetBytes(16);
        var answer = JsonSerializer.SerializeToUtf8Bytes(new
        {
            cursorState = $"{from + page.Length}", hasMoreRows = from + page.Length < found.Length, searchResults = page,
        });
        return Json(HttpStatusCode.OK, new { iv, data = Seal(answer, _sharedSecret, iv) });
    }

    private async Task<HttpResponseMessage> TakeAsync(MultipartFormDataContent form, CancellationToken cancellationToken)
    {
        var parts = form.ToDictionary(p => p.Headers.ContentDisposition!.Name!.Trim('"'));
        var instructions = JsonNode.Parse(await parts["instructions"].ReadAsStringAsync(cancellationToken))!;
        var metadata = JsonNode.Parse(Open(await parts["metadata"].ReadAsByteArrayAsync(cancellationToken), _sharedSecret,
            instructions["transferIv"]!.GetValue<string>()))!;
        var header = metadata["encryptedKeyHeader"]!;
        var ivAndKey = Open(header["encryptedAesKey"]!, _sharedSecret, header["iv"]!);
        var appData = metadata["fileMetadata"]!["appData"]!;
        var content = JsonNode.Parse(Open(appData["content"]!, ivAndKey[16..], Convert.ToBase64String(ivAndKey[..16])))!;
        var message = new Message((Guid)appData["uniqueId"]!, (Guid)appData["groupId"]!, (string)content["message"]!,
            instructions["transitOptions"]!["recipients"]!.AsArray().Select(r => (string)r!).ToArray(), instructions, metadata);
        lock (_messages)
        {
            if (_messages.Any(m => m.Id == message.Id))
            {
                return Json(HttpStatusCode.BadRequest, new { status = 400, errorCode = "existingFileWithUniqueId" });
            }
            _messages.Add(message);
        }
        if (LoseNextAnswer || LoseEveryAnswer)
        {
            LoseNextAnswer = false;
            throw new HttpRequestException("The connection was closed");
        }
        return Json(HttpStatusCode.OK, new { recipientStatus = message.Recipients.ToDictionary(r => r, r => Unreachable.Contains(r) ? "enqueuedFailed" : "enqueued") });
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    private static byte[] Seal(byte[] plain, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(plain, iv);
    }

    private static byte[] Open(JsonNode cipher, byte[] key, JsonNode iv) =>
        Open(Convert.FromBase64String((string)cipher!), key, (string)iv!);

    private static byte[] Open(JsonNode cipher, byte[] key, string iv) => Open(Convert.FromBase64String((string)cipher!), key, iv);

    private static byte[] Open(byte[] cipher, byte[] key, string iv)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(cipher, Convert.FromBase64String(iv));
    }
}
