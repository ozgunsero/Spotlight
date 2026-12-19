using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Spotlight.Services.Indexing;

public static class IndexIpcProtocol
{
    public const string PipeName = "Spotlight.IndexService.Pipe";

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };
}

public sealed record IndexIpcRequest(
    string Op,
    string? Query = null,
    int Limit = 40,
    bool SmartRanking = true,
    string[]? ExcludedPaths = null,
    bool EnableFuzzy = true);

public sealed record VolumeStatDto(
    char Drive,
    int FileCount,
    long ApproximateBytes,
    bool JournalWarning);

public sealed record IndexIpcResponse(
    bool Ok,
    bool Ready,
    string StatusText,
    int TotalFiles,
    long ApproximateBytes,
    VolumeStatDto[]? Volumes = null,
    FileRecord[]? Hits = null);

/// <summary>
/// Arka plan Windows indeksleme hizmetiyle adlandirilmis kanal (Named Pipe) uzerinden konusur.
/// Hizmet kurulu degilse veya yanit vermezse kisa zaman asimi sonunda hizlica false doner.
/// </summary>
public static class IndexServiceClient
{
    public static bool TryGetStatus(out IndexIpcResponse? response, int timeoutMs = 150)
    {
        if (TrySend(new IndexIpcRequest("status"), timeoutMs, out IndexIpcResponse? resp) &&
            resp is { Ok: true })
        {
            response = resp;
            return true;
        }

        response = null;
        return false;
    }

    public static bool TrySearch(
        string query,
        int limit,
        bool smartRanking,
        IReadOnlyList<string>? excludedPaths,
        bool enableFuzzy,
        out List<FileRecord>? hits,
        int timeoutMs = 300)
    {
        string[]? excluded = excludedPaths is { Count: > 0 } ? excludedPaths.ToArray() : null;
        var request = new IndexIpcRequest(
            "search",
            Query: query,
            Limit: limit,
            SmartRanking: smartRanking,
            ExcludedPaths: excluded,
            EnableFuzzy: enableFuzzy);

        if (TrySend(request, timeoutMs, out IndexIpcResponse? resp) &&
            resp is { Ok: true, Ready: true })
        {
            hits = resp.Hits is not null ? new List<FileRecord>(resp.Hits) : [];
            return true;
        }

        hits = null;
        return false;
    }

    public static bool TryRebuild(int timeoutMs = 300)
    {
        return TrySend(new IndexIpcRequest("rebuild"), timeoutMs, out IndexIpcResponse? resp) &&
               resp is { Ok: true };
    }

    private static bool TrySend(IndexIpcRequest request, int timeoutMs, out IndexIpcResponse? response)
    {
        response = null;
        int effectiveTimeout = Math.Max(1, timeoutMs);

        try
        {
            using var client = new NamedPipeClientStream(".", IndexIpcProtocol.PipeName, PipeDirection.InOut);
            client.Connect(effectiveTimeout);

            using var writer = new StreamWriter(client, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), leaveOpen: true)
            {
                AutoFlush = true
            };
            using var reader = new StreamReader(client, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            string json = JsonSerializer.Serialize(request, IndexIpcProtocol.JsonOptions);
            writer.WriteLine(json);

            string? replyLine = reader.ReadLine();
            if (string.IsNullOrWhiteSpace(replyLine))
                return false;

            response = JsonSerializer.Deserialize<IndexIpcResponse>(replyLine, IndexIpcProtocol.JsonOptions);
            return response is not null;
        }
        catch
        {
            response = null;
            return false;
        }
    }
}
