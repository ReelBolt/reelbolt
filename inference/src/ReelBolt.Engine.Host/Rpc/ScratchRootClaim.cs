using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReelBolt.Engine.Host.Rpc;

internal abstract class ScratchRootClaim : IDisposable
{
    public const string MarkerName = ".reelbolt-engine-scratch";
    public const string WorkName = "work";
    public const int MarkerLayout = 1;

    public abstract string Root { get; }

    public abstract string EngineId { get; }

    public abstract bool BridgeClearsWork { get; }

    public string WorkDirectory => Path.Combine(Root, WorkName);

    public static ScratchRootClaim Acquire(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            if (!SupportsWindows(RuntimeInformation.OSArchitecture, RuntimeInformation.ProcessArchitecture))
            {
                throw ScratchErrors.Refuse(EngineErrorNames.PlatformNotSupported, "the engine supports Windows on x64 only");
            }

            return WindowsScratchRootClaim.AcquireAt(root);
        }

        if (OperatingSystem.IsLinux())
        {
            return FdScratchRootClaim.AcquireAt(root);
        }

        AncestorTrust.Check(root);
        return PathScratchRootClaim.AcquireAt(root);
    }

    public static bool SupportsWindows(Architecture operatingSystem, Architecture process) =>
        operatingSystem == Architecture.X64 && process == Architecture.X64;

    public abstract void EnsureIntact();

    public abstract string PrepareWorkDirectory();

    public abstract void Dispose();

    protected static byte[] NewMarker(string engineId) =>
        JsonSerializer.SerializeToUtf8Bytes(new JsonObject
        {
            ["layout"] = MarkerLayout,
            ["engineId"] = engineId,
            ["created"] = DateTimeOffset.UtcNow.ToString("O"),
        });

    protected static string ParseMarker(byte[] bytes)
    {
        try
        {
            var node = JsonNode.Parse(bytes) as JsonObject;
            if (node?["layout"] is JsonValue layout && layout.TryGetValue<int>(out var number) && number == MarkerLayout
                && node["engineId"] is JsonValue id && id.TryGetValue<string>(out var engineId) && Guid.TryParseExact(engineId, "N", out _))
            {
                return engineId;
            }
        }
        catch (JsonException)
        {
        }

        throw ScratchErrors.Refuse(EngineErrorNames.ScratchMarkerInvalid, "the engine marker in the scratch root has a layout this engine does not know");
    }
}

internal static class ScratchErrors
{
    public static RpcException Refuse(string code, string message) =>
        new(RpcErrorCodes.EngineError, message, code, new JsonObject { ["field"] = "scratchRoot" });
}

internal static class AncestorTrust
{
    public static void Check(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            WindowsAncestors.CheckParents(root);
            return;
        }

        var parents = new List<string>();
        for (var current = Path.GetDirectoryName(root); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
        {
            parents.Insert(0, current);
        }

        foreach (var folder in parents)
        {
            var info = new DirectoryInfo(folder);
            if (!info.Exists)
            {
                throw Refuse(folder, "does not exist, and the engine does not create parent folders");
            }

            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                throw Refuse(folder, "is a symbolic link");
            }

            var owner = HostPathRules.OwnerOf(folder);
            if (owner is null || (owner != 0 && owner != HostPathRules.Geteuid()))
            {
                throw Refuse(folder, "is owned by neither root nor the user running the engine");
            }

            var mode = File.GetUnixFileMode(folder);
            if ((mode & (UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) != 0 && (mode & UnixFileMode.StickyBit) == 0)
            {
                throw Refuse(folder, "can be written to by group or others and is not sticky");
            }
        }
    }

    private static RpcException Refuse(string folder, string reason) =>
        new(
            RpcErrorCodes.EngineError,
            $"'{folder}' above the scratch root {reason}",
            EngineErrorNames.ScratchParentUntrusted,
            new JsonObject { ["field"] = "scratchRoot", ["folder"] = folder, ["reason"] = reason });
}
