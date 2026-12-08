using System.Text.Json;
using System.Text.Json.Serialization;
using G15Control.Core.Models;

namespace G15Control.Core.Ipc;

public enum IpcCommand
{
    Ping = 0,
    GetTelemetry = 1,
    GetDiscovery = 2,
    ApplyProfile = 3,
    UpdateCustomSettings = 4,
    GetSettings = 5,
    TriggerFailSafe = 6,
    GetDellServiceStatus = 7,
    DisableConflictingDellServices = 8,
    RestoreDellServices = 9,
    ToggleGMode = 10
}

public sealed record IpcRequest(
    IpcCommand Command,
    ProfileId? ProfileId = null,
    CustomProfileSettings? CustomSettings = null,
    bool ApplyImmediately = true);

public sealed record IpcResponse(
    bool Success,
    string? Error = null,
    TelemetrySnapshot? Telemetry = null,
    HardwareDiscovery? Discovery = null,
    ProfileId? ActiveProfile = null,
    CustomProfileSettings? CustomSettings = null,
    DellServicesSnapshot? DellServices = null,
    ProfileId? LastNonGModeProfile = null);

public static class IpcProtocol
{
    public const string PipeName = "G15ControlIPC";
    public const int MaxMessageBytes = 256 * 1024;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        WriteIndented = false
    };

    public static string Serialize<T>(T payload) => JsonSerializer.Serialize(payload, JsonOptions);

    public static T? Deserialize<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions);
}
