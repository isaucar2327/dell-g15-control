using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using G15Control.Core.Ipc;
using G15Control.Service.Services;
using Microsoft.Extensions.Logging;

namespace G15Control.Service.Ipc;

/// <summary>
/// Bounded UTF-8 line reader that enforces a hard byte cap BEFORE allocating unbounded memory.
/// Protects LocalSystem IPC server from OOM DoS via newline-less streams.
/// </summary>
public sealed class BoundedLineReader
{
    private readonly Stream _stream;
    private readonly int _maxBytes;
    private readonly byte[] _chunk = new byte[4096];
    private int _chunkOffset;
    private int _chunkCount;

    public BoundedLineReader(Stream stream, int maxBytes)
    {
        _stream = stream;
        _maxBytes = maxBytes;
    }

    public async Task<(string? Line, bool TooLarge)> ReadLineAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream(Math.Min(4096, _maxBytes));

        while (true)
        {
            if (_chunkOffset >= _chunkCount)
            {
                int read = await _stream.ReadAsync(_chunk.AsMemory(0, _chunk.Length), ct).ConfigureAwait(false);
                if (read == 0)
                {
                    if (ms.Length == 0)
                        return (null, false);

                    return (DecodeLine(ms), false);
                }

                _chunkOffset = 0;
                _chunkCount = read;
            }

            int nlIdx = Array.IndexOf(_chunk, (byte)'\n', _chunkOffset, _chunkCount - _chunkOffset);
            if (nlIdx >= 0)
            {
                int take = nlIdx - _chunkOffset;
                if (ms.Length + take > _maxBytes)
                    return (null, true);

                if (take > 0)
                    ms.Write(_chunk, _chunkOffset, take);

                _chunkOffset = nlIdx + 1;
                return (DecodeLine(ms), false);
            }

            int avail = _chunkCount - _chunkOffset;
            if (ms.Length + avail > _maxBytes)
                return (null, true);

            ms.Write(_chunk, _chunkOffset, avail);
            _chunkOffset = _chunkCount;
        }
    }

    private static string DecodeLine(MemoryStream ms)
    {
        int len = (int)ms.Length;
        byte[] buf = ms.GetBuffer();
        if (len > 0 && buf[len - 1] == (byte)'\r')
            len--;

        return Encoding.UTF8.GetString(buf, 0, len);
    }
}

public sealed class NamedPipeIpcServer : IDisposable
{
    public const int MaxConcurrentClients = 12;
    private static readonly TimeSpan ClientReadTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ClientWriteTimeout = TimeSpan.FromSeconds(10);

    private readonly ILogger<NamedPipeIpcServer> _logger;
    private readonly ControlEngine _engine;
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly string _pipeName;

    public NamedPipeIpcServer(ILogger<NamedPipeIpcServer> logger, ControlEngine engine)
        : this(logger, engine, IpcProtocol.PipeName)
    {
    }

    public NamedPipeIpcServer(ILogger<NamedPipeIpcServer> logger, ControlEngine engine, string pipeName)
    {
        _logger = logger;
        _engine = engine;
        _pipeName = pipeName;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        _logger.LogInformation("Named Pipe IPC sunucusu başlatılıyor: \\\\.\\pipe\\{Pipe}", _pipeName);
        bool isFirstInstance = true;

        while (!ct.IsCancellationRequested)
        {
            bool slotAcquired = false;
            NamedPipeServerStream? server = null;
            try
            {
                await _clientSlots.WaitAsync(ct).ConfigureAwait(false);
                slotAcquired = true;

                PipeOptions options = isFirstInstance
                    ? PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance
                    : PipeOptions.Asynchronous;

                server = NamedPipeServerStreamAcl.Create(
                    pipeName: _pipeName,
                    direction: PipeDirection.InOut,
                    maxNumberOfServerInstances: MaxConcurrentClients,
                    transmissionMode: PipeTransmissionMode.Byte,
                    options: options,
                    inBufferSize: 8192,
                    outBufferSize: 8192,
                    pipeSecurity: CreateStrictPipeSecurity());

                isFirstInstance = false;

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var connectedPipe = server;
                server = null;
                slotAcquired = false; // ownership transferred to HandleClientAsync
                _ = Task.Run(() => HandleClientAsync(connectedPipe, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                server?.Dispose();
                if (slotAcquired) _clientSlots.Release();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                if (slotAcquired) _clientSlots.Release();
                _logger.LogError(ex, "Named Pipe kabul döngüsünde hata.");
                try { await Task.Delay(500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>
    /// Strict DACL: LocalSystem + Builtin Administrators (FullControl) + Interactive logged-in user (ReadWrite, no CreateNewInstance).
    /// </summary>
    public static PipeSecurity CreateStrictPipeSecurity()
    {
        var security = new PipeSecurity();

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return security;
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        try
        {
            await using (pipe)
            {
                var reader = new BoundedLineReader(pipe, IpcProtocol.MaxMessageBytes);
                var utf8NoBom = new UTF8Encoding(false);

                while (pipe.IsConnected && !ct.IsCancellationRequested)
                {
                    string? line;
                    bool tooLarge;
                    using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        readCts.CancelAfter(ClientReadTimeout);
                        (line, tooLarge) = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
                    }

                    if (tooLarge)
                    {
                        await WriteLineWithTimeoutAsync(
                            pipe,
                            utf8NoBom,
                            IpcProtocol.Serialize(new IpcResponse(false, "Mesaj boyutu sınırı aşıldı.")),
                            ct).ConfigureAwait(false);
                        break;
                    }

                    if (line is null)
                        break;

                    IpcResponse response = Dispatch(line);
                    await WriteLineWithTimeoutAsync(
                        pipe,
                        utf8NoBom,
                        IpcProtocol.Serialize(response),
                        ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { /* shutdown or client idle timeout */ }
        catch (IOException) { /* client disconnected */ }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "IPC istemci işleme hatası.");
        }
        finally
        {
            _clientSlots.Release();
        }
    }

    private static async Task WriteLineWithTimeoutAsync(Stream pipe, Encoding encoding, string payload, CancellationToken ct)
    {
        byte[] bytes = encoding.GetBytes(payload + "\n");
        using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        writeCts.CancelAfter(ClientWriteTimeout);
        await pipe.WriteAsync(bytes, writeCts.Token).ConfigureAwait(false);
        await pipe.FlushAsync(writeCts.Token).ConfigureAwait(false);
    }

    private IpcResponse Dispatch(string json)
    {
        try
        {
            var req = IpcProtocol.Deserialize<IpcRequest>(json);
            if (req is null)
                return new IpcResponse(false, "Geçersiz IPC isteği.");

            switch (req.Command)
            {
                case IpcCommand.Ping:
                {
                    var s = _engine.GetSettings();
                    return new IpcResponse(true, ActiveProfile: s.ActiveProfile, LastNonGModeProfile: s.LastNonGModeProfile);
                }

                case IpcCommand.GetTelemetry:
                {
                    var s = _engine.GetSettings();
                    return new IpcResponse(
                        Success: true,
                        Telemetry: _engine.GetLatestTelemetry(),
                        ActiveProfile: s.ActiveProfile,
                        LastNonGModeProfile: s.LastNonGModeProfile);
                }

                case IpcCommand.GetDiscovery:
                    return new IpcResponse(true, Discovery: _engine.GetDiscovery());

                case IpcCommand.GetSettings:
                {
                    var s = _engine.GetSettings();
                    return new IpcResponse(true, ActiveProfile: s.ActiveProfile, CustomSettings: s.CustomSettings, LastNonGModeProfile: s.LastNonGModeProfile);
                }

                case IpcCommand.ApplyProfile:
                {
                    if (!req.ProfileId.HasValue)
                        return new IpcResponse(false, "ProfileId eksik.");
                    var (ok, err) = _engine.ApplyProfile(req.ProfileId.Value, persist: true);
                    var s = _engine.GetSettings();
                    return new IpcResponse(ok, err, Telemetry: _engine.GetLatestTelemetry(), ActiveProfile: s.ActiveProfile, LastNonGModeProfile: s.LastNonGModeProfile);
                }

                case IpcCommand.ToggleGMode:
                {
                    var (ok, err) = _engine.ToggleGMode();
                    var s = _engine.GetSettings();
                    return new IpcResponse(ok, err, Telemetry: _engine.GetLatestTelemetry(), ActiveProfile: s.ActiveProfile, LastNonGModeProfile: s.LastNonGModeProfile);
                }

                case IpcCommand.UpdateCustomSettings:
                {
                    if (req.CustomSettings is null)
                        return new IpcResponse(false, "CustomSettings eksik.");
                    var (cok, cerr) = _engine.UpdateCustomSettings(req.CustomSettings, req.ApplyImmediately);
                    var updated = _engine.GetSettings();
                    return new IpcResponse(cok, cerr, Telemetry: _engine.GetLatestTelemetry(), ActiveProfile: updated.ActiveProfile, CustomSettings: updated.CustomSettings, LastNonGModeProfile: updated.LastNonGModeProfile);
                }

                case IpcCommand.TriggerFailSafe:
                {
                    _engine.TriggerManualFailSafe();
                    var s = _engine.GetSettings();
                    return new IpcResponse(true, Telemetry: _engine.GetLatestTelemetry(), ActiveProfile: s.ActiveProfile, LastNonGModeProfile: s.LastNonGModeProfile);
                }

                case IpcCommand.GetDellServiceStatus:
                    return new IpcResponse(true, DellServices: _engine.GetDellServicesStatus());

                case IpcCommand.DisableConflictingDellServices:
                {
                    var (dok, derr, dsnap) = _engine.DisableConflictingDellServices();
                    return new IpcResponse(dok, derr, Telemetry: _engine.GetLatestTelemetry(), DellServices: dsnap);
                }

                case IpcCommand.RestoreDellServices:
                {
                    var (rok, rerr, rsnap) = _engine.RestoreDellServices();
                    return new IpcResponse(rok, rerr, Telemetry: _engine.GetLatestTelemetry(), DellServices: rsnap);
                }

                default:
                    return new IpcResponse(false, $"Desteklenmeyen komut: {req.Command}");
            }
        }
        catch (Exception ex)
        {
            return new IpcResponse(false, ex.Message);
        }
    }

    public void Dispose()
    {
        _clientSlots.Dispose();
    }
}
