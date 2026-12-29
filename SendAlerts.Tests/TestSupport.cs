using System.Net;
using System.Text.Json;
using SendAlerts.Core.Interfaces;
using SendAlerts.Services;

namespace SendAlerts.Tests;

/// <summary>
/// Tests that touch process-wide state (ServiceLocator, CredentialProtector, Serilog's Log.Logger,
/// the current UI language) belong to this collection. It never runs in parallel with other tests.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class GlobalStateCollection
{
    public const string Name = "GlobalState";
}

/// <summary>
/// A temporary directory that is deleted with the test
/// </summary>
public sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("SendAlertsTests_").FullName;

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
            // Leftovers in the temp folder must not fail a test
        }
    }
}

/// <summary>
/// Records requests and answers them without network access
/// </summary>
public sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage>? respond = null) : HttpMessageHandler
{
    public List<(Uri? Uri, string Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add((request.RequestUri, body));
        }

        return respond?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true}") };
    }
}

/// <summary>
/// In-memory settings service. Load() and Save() copy, like the file-based one, so a change that
/// was never saved is not visible to the next Load().
/// </summary>
public sealed class FakeSettingsService(AppSettings? settings = null) : ISettingsService
{
    private AppSettings _stored = Copy(settings ?? new AppSettings());

    public int SaveCount { get; private set; }
    public Exception? SaveException { get; set; }

    public AppSettings Load() => Copy(_stored);

    public void Save(AppSettings settings)
    {
        if (SaveException != null) throw SaveException;
        _stored = Copy(settings);
        SaveCount++;
    }

    public string GetSettingsFilePath() => "settings.json";

    private static AppSettings Copy(AppSettings settings)
        => JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!;
}
