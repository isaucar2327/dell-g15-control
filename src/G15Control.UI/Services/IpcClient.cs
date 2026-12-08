using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using G15Control.Core.Ipc;
using G15Control.Core.Models;

namespace G15Control.UI.Services;

public sealed class IpcClient
{
    private const int ConnectTimeoutMs = 1500;
    private static readonly TimeSpan DefaultIoTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DellServiceIoTimeout = TimeSpan.FromSeconds(45);

    public async Task<IpcResponse> SendAsync(IpcRequest request, TimeSpan? ioTimeout = null, CancellationToken ct = default)
    {
        TimeSpan effectiveTimeout = ioTimeout ?? DefaultIoTimeout;
        try
        {
            await using var client = new NamedPipeClientStream(
                serverName: ".",
                pipeName: IpcProtocol.PipeName,
                direction: PipeDirection.InOut,
                options: PipeOptions.Asynchronous,
                impersonationLevel: TokenImpersonationLevel.None);

            await client.ConnectAsync(ConnectTimeoutMs, ct).ConfigureAwait(false);

            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(effectiveTimeout);

            using var reader = new StreamReader(client, Encoding.UTF8, false, 4096, leaveOpen: true);
            await using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true
            };

            string json = IpcProtocol.Serialize(request);
            await writer.WriteLineAsync(json.AsMemory(), ioCts.Token).ConfigureAwait(false);

            string? reply = await reader.ReadLineAsync(ioCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(reply))
                return new IpcResponse(false, "Servisten boş yanıt döndü.");

            return IpcProtocol.Deserialize<IpcResponse>(reply)
                   ?? new IpcResponse(false, "Servis yanıtı ayrıştırılamadı.");
        }
        catch (TimeoutException)
        {
            return new IpcResponse(false, "G15ControlService çalışmıyor veya yanıt vermiyor.");
        }
        catch (UnauthorizedAccessException)
        {
            return new IpcResponse(false, "Named Pipe erişimi reddedildi.");
        }
        catch (IOException ex)
        {
            return new IpcResponse(false, $"IPC bağlantı hatası: {ex.Message}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new IpcResponse(false, $"Servis yanıt zaman aşımı ({(int)effectiveTimeout.TotalSeconds} sn).");
        }
        catch (OperationCanceledException)
        {
            return new IpcResponse(false, "İstek iptal edildi.");
        }
    }

    public Task<IpcResponse> GetTelemetryAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.GetTelemetry), DefaultIoTimeout, ct);

    public Task<IpcResponse> GetSettingsAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.GetSettings), DefaultIoTimeout, ct);

    public Task<IpcResponse> GetDiscoveryAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.GetDiscovery), DefaultIoTimeout, ct);

    public Task<IpcResponse> ApplyProfileAsync(ProfileId profileId, CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.ApplyProfile, ProfileId: profileId), DefaultIoTimeout, ct);

    public Task<IpcResponse> ToggleGModeAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.ToggleGMode), DefaultIoTimeout, ct);

    public Task<IpcResponse> UpdateCustomSettingsAsync(CustomProfileSettings settings, bool applyImmediately = true, CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.UpdateCustomSettings, ProfileId.Custom, settings, applyImmediately), DefaultIoTimeout, ct);

    public Task<IpcResponse> TriggerFailSafeAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.TriggerFailSafe), DefaultIoTimeout, ct);

    public Task<IpcResponse> GetDellServiceStatusAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.GetDellServiceStatus), DefaultIoTimeout, ct);

    public Task<IpcResponse> DisableConflictingDellServicesAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.DisableConflictingDellServices), DellServiceIoTimeout, ct);

    public Task<IpcResponse> RestoreDellServicesAsync(CancellationToken ct = default)
        => SendAsync(new IpcRequest(IpcCommand.RestoreDellServices), DellServiceIoTimeout, ct);
}
